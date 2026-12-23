//! Valid files of either expected schema: the prototype must agree with `apache-avro`, record by
//! record and field by field, and with what was written.

use apache_avro::Schema;
use avro_decoder_spike::{
    Codec, ContainerReader, DOCUMENTED_CANONICAL, DecodeError, Limits, OBSERVED_CANONICAL,
    SchemaForm,
};

use crate::support::{
    CODECS, FORMS, Gen, GenRecord, MapStyle, OwnedRecord, RecordParts, TestCodec,
    append_empty_block, assert_records_equal, block, capture_like, capture_schema_json,
    check_against_library, decode_avro, decode_ours, expected, file_with_records, header,
    two_entry_blocks, write_capture,
};

/// Writes `records` in every form and codec, and checks each file.
fn check_all(records: &[GenRecord], per_block: Option<usize>, what: &str) {
    for form in FORMS {
        for codec in CODECS {
            let file = write_capture(form, codec, records, per_block);
            let written: Vec<OwnedRecord> = records.iter().map(|r| expected(r, form)).collect();
            let label = format!("{what} ({form:?}, {})", codec.name());
            let count = check_against_library(&file, Some(&written), &label);
            assert_eq!(count, records.len(), "{label}");
        }
    }
}

#[test]
fn canonical_forms_match_the_library() {
    for (form, constant) in [
        (SchemaForm::Documented, DOCUMENTED_CANONICAL),
        (SchemaForm::Observed, OBSERVED_CANONICAL),
    ] {
        let schema = Schema::parse_str(&capture_schema_json(form)).unwrap();
        assert_eq!(schema.canonical_form(), constant, "{form:?}");
    }
}

#[test]
fn each_form_is_recognised() {
    for form in FORMS {
        for codec in CODECS {
            let file = write_capture(form, codec, &[capture_like(1)], None);
            let reader = ContainerReader::open(&file, Limits::default()).unwrap();
            assert_eq!(reader.form(), form);
            let expected_codec = match codec {
                TestCodec::Null => Codec::Null,
                TestCodec::Deflate => Codec::Deflate,
            };
            assert_eq!(reader.codec(), expected_codec);
        }
    }
}

#[test]
fn schema_text_that_differs_only_outside_canonical_form_takes_the_specialised_path() {
    // Whitespace, attribute order, a doc string, aliases and the namespace folded into the name.
    let schema = r#"{"fields":[
        {"type":"long","name":"SequenceNumber","doc":"sequence"},
        {"name":"Offset","type":"string"},
        {"name":"EnqueuedTimeUtc","type":"string","aliases":["Enqueued"]},
        {"name":"SystemProperties","type":{"values":["long","double","string","bytes"],"type":"map"}},
        {"name":"Properties","type":{"type":"map","values":["long","double","string","bytes","null"]}},
        {"name":"Body","type":["null","bytes"]}],
      "type":"record","name":"Microsoft.ServiceBus.Messaging.EventData","doc":"Capture"}"#;
    let mut file = crate::support::header_with(&[(b"avro.schema", schema.as_bytes())]);
    let record = capture_like(7);
    let encoded = RecordParts::new(&record, SchemaForm::Observed, MapStyle::OneBlock).encode();
    file.extend(block(1, &encoded));
    let reader = ContainerReader::open(&file, Limits::default()).unwrap();
    assert_eq!(reader.form(), SchemaForm::Observed);
    let written = [expected(&record, SchemaForm::Observed)];
    check_against_library(&file, Some(&written), "reordered schema text");
}

#[test]
fn typical_records() {
    let records: Vec<GenRecord> = (1..=5).map(capture_like).collect();
    check_all(&records, None, "typical");
}

#[test]
fn empty_window_file_is_a_header_and_one_block_of_zero_records() {
    for form in FORMS {
        for codec in CODECS {
            let mut file = write_capture(form, codec, &[], None);
            append_empty_block(&mut file, codec);
            let label = format!("empty window ({form:?}, {})", codec.name());
            assert_eq!(check_against_library(&file, Some(&[]), &label), 0);
            let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
            let block = reader.next_block().unwrap().expect("one block");
            assert_eq!(block.count(), 0, "{label}");
            assert_eq!(block.records().count(), 0, "{label}");
            assert!(reader.next_block().unwrap().is_none(), "{label}");
        }
    }
}

/// `apache-avro` writes such a file when it is given no records, and reads it as empty. Avro's
/// specification asks for one block or more, and a file cut after its header looks the same.
#[test]
fn header_with_no_blocks_is_refused() {
    for form in FORMS {
        for codec in CODECS {
            let file = write_capture(form, codec, &[], None);
            let label = format!("no blocks ({form:?}, {})", codec.name());
            assert_eq!(decode_avro(&file), [], "{label}");
            let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
            let error = reader.next_block().expect_err(&label);
            assert!(
                matches!(error, DecodeError::Truncated { .. }),
                "{label}: {error}"
            );
        }
    }
}

#[test]
fn many_blocks() {
    let records: Vec<GenRecord> = (0..500).map(capture_like).collect();
    check_all(&records, Some(7), "many blocks");
    let file = write_capture(SchemaForm::Observed, TestCodec::Deflate, &records, Some(7));
    let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
    let mut blocks = 0;
    while reader.next_block().unwrap().is_some() {
        blocks += 1;
    }
    assert_eq!(blocks, 72, "500 records in blocks of 7");
}

#[test]
fn empty_body_differs_from_null_body() {
    let mut empty = capture_like(1);
    empty.body = Some(Vec::new());
    let mut null = capture_like(2);
    null.body = None;
    check_all(&[empty, null], None, "bodies");
}

#[test]
fn large_body_is_stored_whole() {
    let mut record = capture_like(1);
    record.body = Some((0..200_000u32).map(|i| (i % 251) as u8).collect());
    check_all(&[record], None, "200,000-byte body");
}

#[test]
fn an_all_zero_body_is_read_under_the_default_limits() {
    // Deflate compresses 200,000 zero bytes by about a thousand times. The file is valid, so the
    // default ratio cap must not refuse it; a cap of 256 does.
    let mut record = capture_like(1);
    record.body = Some(vec![0; 200_000]);
    check_all(&[record], None, "200,000 zero bytes");
}

#[test]
fn every_property_kind() {
    let mut record = capture_like(1);
    record.properties = vec![
        ("long".to_owned(), Gen::Long(-42)),
        ("double".to_owned(), Gen::Double(1.5)),
        ("string".to_owned(), Gen::Str("text".to_owned())),
        ("bytes".to_owned(), Gen::Bytes(vec![0, 1, 2, 255])),
        ("empty string".to_owned(), Gen::Str(String::new())),
        ("empty bytes".to_owned(), Gen::Bytes(Vec::new())),
    ];
    check_all(&[record.clone()], None, "every kind");
    // `null` is a branch of the observed form only.
    record.properties.push(("null".to_owned(), Gen::Null));
    for codec in CODECS {
        let file = write_capture(SchemaForm::Observed, codec, &[record.clone()], None);
        let written = [expected(&record, SchemaForm::Observed)];
        check_against_library(&file, Some(&written), "null property");
    }
}

#[test]
fn special_doubles() {
    let mut record = capture_like(1);
    record.properties = [
        ("nan", f64::NAN),
        ("negative nan", -f64::NAN),
        ("nan payload", f64::from_bits(0x7ff8_0000_dead_beef)),
        ("negative zero", -0.0),
        ("zero", 0.0),
        ("infinity", f64::INFINITY),
        ("negative infinity", f64::NEG_INFINITY),
        ("smallest subnormal", f64::from_bits(1)),
        ("max", f64::MAX),
    ]
    .into_iter()
    .map(|(k, v)| (k.to_owned(), Gen::Double(v)))
    .collect();
    record.system_properties = record.properties.clone();
    check_all(&[record], None, "special doubles");
}

#[test]
fn extreme_longs_and_text() {
    let mut records = Vec::new();
    for (i, sequence_number) in [i64::MIN, -1, 0, 1, i64::MAX].into_iter().enumerate() {
        let mut record = capture_like(0);
        record.sequence_number = sequence_number;
        record.offset = String::new();
        record.enqueued_time_utc = format!("é😀 {i}");
        record.properties = vec![("v".to_owned(), Gen::Long(sequence_number))];
        record.system_properties = Vec::new();
        records.push(record);
    }
    check_all(&records, None, "extreme values");
}

#[test]
fn duplicate_property_keys() {
    // Avro does not forbid a repeated map key. The prototype returns every entry in the order
    // stored; `apache-avro` returns a `HashMap`, which keeps one of them.
    let mut record = capture_like(1);
    record.properties = vec![
        ("k".to_owned(), Gen::Long(1)),
        ("k".to_owned(), Gen::Long(2)),
    ];
    let encoded = RecordParts::new(&record, SchemaForm::Documented, MapStyle::OneBlock).encode();
    let mut file = header(SchemaForm::Documented, TestCodec::Null);
    file.extend(block(1, &encoded));

    let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
    let block = reader.next_block().unwrap().unwrap();
    let decoded = block.records().next().unwrap().unwrap();
    let entries: Vec<_> = decoded.properties.iter().map(Result::unwrap).collect();
    assert_eq!(
        entries,
        [
            ("k", avro_decoder_spike::PropertyValue::Long(1)),
            ("k", avro_decoder_spike::PropertyValue::Long(2)),
        ]
    );

    let theirs = crate::support::decode_avro(&file);
    assert_eq!(
        theirs[0].properties,
        [("k".to_owned(), 0, crate::support::Owned::Long(2))],
        "the library keeps the last"
    );
}

#[test]
fn maps_in_sized_blocks() {
    // `apache-avro` writes each map as one block. Avro also allows blocks with a negative count
    // and a byte size, which a writer may use; these are put together by hand and checked against
    // the library's reading of them.
    let mut record = capture_like(3);
    record.properties = (0..7).map(|i| (format!("key {i}"), Gen::Long(i))).collect();
    for form in FORMS {
        let encoded = RecordParts::new(&record, form, MapStyle::SizedBlocks(3)).encode();
        let mut file = header(form, TestCodec::Null);
        file.extend(block(1, &encoded));
        let written = [expected(&record, form)];
        check_against_library(&file, Some(&written), "sized map blocks");
    }
}

#[test]
fn a_map_in_blocks_is_read_up_to_the_entry_limit() {
    // The lower side of guard map-too-large, which counts a map's entries across its blocks:
    // `SystemProperties` has four entries in two blocks of two, and the limit is four.
    let file = file_with_records(&[two_entry_blocks().encode()]);
    let limits = Limits {
        max_map_entries: 4,
        ..Limits::default()
    };
    let written = [expected(&capture_like(1), SchemaForm::Documented)];
    let ours = decode_ours(&file, limits).unwrap();
    assert_records_equal(
        &ours,
        &written,
        "four entries in two blocks, at a limit of four",
    );
    assert_records_equal(&decode_avro(&file), &written, "the library's reading");
}
