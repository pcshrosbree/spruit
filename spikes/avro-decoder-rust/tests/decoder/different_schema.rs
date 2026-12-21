//! Valid files with a writer schema the specialised reader does not handle. Such a file is not an
//! error: `read_file` reads it with the generic reader, which frames and bounds its blocks itself
//! and has `apache-avro` decode each record (decision 0012). Malformed files of other schemas are
//! in `malformed::generic`.

use apache_avro::types::Value;
use avro_decoder_spike::{ContainerReader, DecodeError, FileReader, Limits, read_file};

use crate::support::{
    CODECS, DEFAULT_RECORD_LIMIT, FORMS, RECORD_LIMIT, TestCodec, bytes, capture_like,
    generic_file, long, other_datum, other_file, other_value, read_generic, write_capture,
    write_values, zero_byte_schemas,
};

const FIELDS_HEAD: &str = r#"
    {"name": "SequenceNumber", "type": "long"},
    {"name": "Offset", "type": "string"},
    {"name": "EnqueuedTimeUtc", "type": "string"},"#;

fn record_schema(name: &str, fields: &str) -> String {
    format!(r#"{{"type":"record","name":"{name}","fields":[{fields}]}}"#)
}

fn capture_fields(system_union: &str, properties_union: &str, body: &str) -> String {
    format!(
        r#"{FIELDS_HEAD}
    {{"name": "SystemProperties", "type": {{"type": "map", "values": {system_union}}}}},
    {{"name": "Properties", "type": {{"type": "map", "values": {properties_union}}}}},
    {{"name": "Body", "type": {body}}}"#
    )
}

const FOUR: &str = r#"["long","double","string","bytes"]"#;
const FIVE: &str = r#"["long","double","string","bytes","null"]"#;
const NAME: &str = "Microsoft.ServiceBus.Messaging.EventData";

fn base_fields(body: Value) -> Vec<(String, Value)> {
    let map = |v: Value| Value::Map([("k".to_owned(), v)].into_iter().collect());
    vec![
        ("SequenceNumber".to_owned(), Value::Long(5)),
        ("Offset".to_owned(), Value::String("5000".to_owned())),
        (
            "EnqueuedTimeUtc".to_owned(),
            Value::String("12/17/2026 10:21:14 PM".to_owned()),
        ),
        (
            "SystemProperties".to_owned(),
            map(Value::Union(0, Box::new(Value::Long(1)))),
        ),
        (
            "Properties".to_owned(),
            map(Value::Union(2, Box::new(Value::String("v".to_owned())))),
        ),
        ("Body".to_owned(), body),
    ]
}

fn nullable_body() -> Value {
    Value::Union(1, Box::new(Value::Bytes(b"body".to_vec())))
}

/// (what, schema, one record in it)
fn cases() -> Vec<(&'static str, String, Value)> {
    let null_in_both = record_schema(NAME, &capture_fields(FIVE, FIVE, r#"["null","bytes"]"#));
    let null_in_system_only =
        record_schema(NAME, &capture_fields(FIVE, FOUR, r#"["null","bytes"]"#));
    let other_name = record_schema(
        "EventData",
        &capture_fields(FOUR, FIVE, r#"["null","bytes"]"#),
    );
    let plain_body = record_schema(NAME, &capture_fields(FOUR, FIVE, r#""bytes""#));
    let mut extra = capture_fields(FOUR, FIVE, r#"["null","bytes"]"#);
    extra.push_str(r#", {"name": "Extra", "type": "int"}"#);
    let extra_field = record_schema(NAME, &extra);
    let mut with_extra = base_fields(nullable_body());
    with_extra.push(("Extra".to_owned(), Value::Int(9)));
    let unrelated = record_schema(
        "Other",
        r#"{"name":"a","type":"int"},{"name":"b","type":"string"}"#,
    );
    vec![
        (
            "null in both unions",
            null_in_both,
            Value::Record(base_fields(nullable_body())),
        ),
        (
            "null in SystemProperties only",
            null_in_system_only,
            Value::Record(base_fields(nullable_body())),
        ),
        (
            "record without namespace",
            other_name,
            Value::Record(base_fields(nullable_body())),
        ),
        (
            "Body not a union",
            plain_body,
            Value::Record(base_fields(Value::Bytes(b"body".to_vec()))),
        ),
        ("extra field", extra_field, Value::Record(with_extra)),
        (
            "unrelated record",
            unrelated,
            Value::Record(vec![
                ("a".to_owned(), Value::Int(1)),
                ("b".to_owned(), Value::String("x".to_owned())),
            ]),
        ),
    ]
}

#[test]
fn other_schemas_fall_back_to_the_generic_reader() {
    for (what, schema, value) in cases() {
        for codec in CODECS {
            let values = vec![value.clone(), value.clone()];
            let file = write_values(&schema, codec, &values, Some(1));
            let label = format!("{what} ({})", codec.name());

            let specialised = ContainerReader::open(&file, Limits::default());
            assert!(
                matches!(specialised, Err(DecodeError::UnexpectedSchema)),
                "{label}: {specialised:?}"
            );

            let Ok(FileReader::Generic(reader)) = read_file(&file, Limits::default()) else {
                panic!("{label}: expected the generic reader");
            };
            let decoded: Vec<Value> = reader.map(Result::unwrap).collect();
            assert_eq!(decoded, values, "{label}");
        }
    }
}

#[test]
fn expected_schemas_do_not_fall_back() {
    for form in FORMS {
        for codec in CODECS {
            let file = write_capture(form, codec, &[capture_like(1)], None);
            let opened = read_file(&file, Limits::default());
            assert!(
                matches!(&opened, Ok(FileReader::Capture(reader)) if reader.form() == form),
                "{form:?} ({}): {opened:?}",
                codec.name()
            );
        }
    }
}

// ---- Hand-built files -----------------------------------------------------------------------
//
// The starting points for the generic cases in `malformed::generic`, which change one field of
// such a file, and files the library cannot write.

/// Reads `file` with the generic reader and with `apache-avro`, checks that they agree, and
/// returns the values.
fn read_alike(file: &[u8], limits: Limits, what: &str) -> Vec<Value> {
    let ours: Vec<Value> = read_generic(file, limits)
        .into_iter()
        .map(|item| item.unwrap_or_else(|error| panic!("{what}: {error}")))
        .collect();
    let theirs: Vec<Value> = apache_avro::Reader::new(file)
        .unwrap()
        .map(Result::unwrap)
        .collect();
    assert_eq!(theirs, ours, "{what}");
    ours
}

#[test]
fn the_hand_made_files_of_another_schema_are_valid() {
    // The control for `malformed::generic`: two blocks, read alike by the generic reader and by
    // `apache-avro`, with either codec.
    for codec in CODECS {
        let two = [other_datum(), other_datum()].concat();
        let file = other_file(codec, &[(2, two), (1, other_datum())]);
        let values = read_alike(&file, Limits::default(), codec.name());
        assert_eq!(values, vec![other_value(); 3], "{}", codec.name());
    }
}

#[test]
fn a_block_of_no_records_and_no_data_is_skipped() {
    // The lower side of guard empty-block-data: no records and no decoded data is a valid block,
    // and the reader goes on to the next. Not compared with `apache-avro`, whose reader (0.23)
    // ends the file at a block of no records.
    for codec in CODECS {
        let file = other_file(codec, &[(0, Vec::new()), (1, other_datum())]);
        let values: Vec<Value> = read_generic(&file, Limits::default())
            .into_iter()
            .map(Result::unwrap)
            .collect();
        assert_eq!(values, vec![other_value()], "{}", codec.name());
    }
}

#[test]
fn zero_byte_records_up_to_the_record_limit_are_read() {
    // The lower side of guard block-records-limit: a block of exactly the limit's count of
    // datums that take no bytes, so its data is empty and no count check against it applies.
    let limits = Limits {
        max_block_records: RECORD_LIMIT,
        ..Limits::default()
    };
    let count = i64::try_from(RECORD_LIMIT).unwrap();
    let expected = usize::try_from(RECORD_LIMIT).unwrap();
    for (schema, value) in zero_byte_schemas() {
        for codec in CODECS {
            let file = generic_file(schema, codec, &[(count, Vec::new())]);
            let what = format!("{schema} ({})", codec.name());
            let values = read_alike(&file, limits, &what);
            assert_eq!(values, vec![value.clone(); expected], "{what}");
        }
    }
}

#[test]
fn zero_byte_records_up_to_the_default_record_limit_are_read() {
    // The lower side of guard block-records-limit at its default, through `read_file` with
    // `Limits::default()`: one block of 1,048,576 `null`s, whose data is empty.
    let count = i64::try_from(DEFAULT_RECORD_LIMIT).unwrap();
    let file = generic_file(r#""null""#, TestCodec::Null, &[(count, Vec::new())]);
    let mut read: u64 = 0;
    for item in read_generic(&file, Limits::default()) {
        assert_eq!(item.unwrap(), Value::Null);
        read += 1;
    }
    assert_eq!(read, DEFAULT_RECORD_LIMIT);
}

#[test]
fn generic_records_of_different_sizes() {
    // The generic reader moves through a block record by record: three records of 3, 8 and 4
    // bytes in one block, then a block of one more, read whole and alike with `apache-avro`.
    let datum = |a: i32, b: &str| [long(i64::from(a)), bytes(b.as_bytes())].concat();
    let value = |a: i32, b: &str| {
        Value::Record(vec![
            ("a".to_owned(), Value::Int(a)),
            ("b".to_owned(), Value::String(b.to_owned())),
        ])
    };
    let first = [datum(1, "x"), datum(300, "hello"), datum(-70_000, "")];
    assert_eq!(first.each_ref().map(Vec::len), [3, 8, 4]);
    for codec in CODECS {
        let file = other_file(
            codec,
            &[(3, first.concat()), (1, datum(7, "a longer string"))],
        );
        let values = read_alike(&file, Limits::default(), codec.name());
        let expected = vec![
            value(1, "x"),
            value(300, "hello"),
            value(-70_000, ""),
            value(7, "a longer string"),
        ];
        assert_eq!(values, expected, "{}", codec.name());
    }
}
