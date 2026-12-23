//! The shared cases in `testdata/capture/`, which the .NET decoder is to read as well. Their format
//! is in that folder's README. The test reports every case whose result differs, not only the first.

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};

use apache_avro::types::Value as Generic;
use avro_decoder_spike::{
    Batch, BatchReader, CaptureRecord, Codec, ContainerReader, DecodeError, Event, FileReader,
    Limits, PropertyMap, PropertyValue, SchemaForm, read_file,
};
use serde_json::{Value, json};

/// The number of cases. Change it with the cases, so that a lost one is noticed.
const CASES: usize = 130;

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

fn properties<'b>(entries: impl Iterator<Item = (&'b str, PropertyValue<'b>)>) -> Value {
    entries
        .map(|(key, value)| {
            let value = match value {
                PropertyValue::Long(value) => json!({ "long": value }),
                PropertyValue::Double(value) => {
                    json!({ "double": format!("{:016x}", value.to_bits()) })
                }
                PropertyValue::String(value) => json!({ "string": value }),
                PropertyValue::Bytes(value) => json!({ "bytes": hex(value) }),
                PropertyValue::Null => json!({ "null": null }),
            };
            json!([key, value])
        })
        .collect()
}

fn checked<'b>(map: &PropertyMap<'b>) -> impl Iterator<Item = (&'b str, PropertyValue<'b>)> {
    map.iter().map(Result::unwrap)
}

fn event(record: &CaptureRecord<'_>) -> Value {
    json!({
        "seq": record.sequence_number,
        "offset": record.offset,
        "enqueued_time_utc": record.enqueued_time_utc,
        "system_properties": properties(checked(&record.system_properties)),
        "properties": properties(checked(&record.properties)),
        "body": record.body.map(hex),
    })
}

fn batch_event(event: Event<'_>) -> Value {
    json!({
        "seq": event.sequence_number(),
        "offset": event.offset(),
        "enqueued_time_utc": event.enqueued_time_utc(),
        "system_properties": properties(event.system_properties()),
        "properties": properties(event.properties()),
        "body": event.body().map(hex),
    })
}

/// The shared name of a refusal.
fn error_name(error: &DecodeError) -> &'static str {
    match error.root() {
        DecodeError::BadMagic => "bad-magic",
        DecodeError::Truncated { .. } => "truncated",
        DecodeError::VarintOverflow { .. } => "varint-overflow",
        DecodeError::NegativeLength { .. } => "negative-length",
        DecodeError::LengthExceedsInput { .. } => "length-exceeds-input",
        DecodeError::InvalidUtf8 { .. } => "invalid-utf8",
        DecodeError::DuplicateMetadataKey { .. } => "duplicate-metadata-key",
        DecodeError::MissingSchema => "missing-schema",
        DecodeError::UnsupportedCodec { .. } => "unsupported-codec",
        DecodeError::InvalidSchema { .. } => "invalid-schema",
        DecodeError::UnexpectedSchema => "unexpected-schema",
        DecodeError::NegativeBlockCount { .. } => "negative-block-count",
        DecodeError::BlockCountExceedsData { .. } => "block-count-exceeds-data",
        DecodeError::BadSyncMarker { .. } => "bad-sync-marker",
        DecodeError::DeflateCorrupt { .. } | DecodeError::DeflateTruncated { .. } => {
            "deflate-corrupt"
        }
        DecodeError::DeflateTrailingData { .. } => "deflate-trailing-data",
        DecodeError::MapCountOverflow { .. } => "map-count-overflow",
        DecodeError::MapCountExceedsData { .. } => "map-count-exceeds-data",
        DecodeError::MapBlockSizeMismatch { .. } => "map-block-size-mismatch",
        DecodeError::UnionIndexOutOfRange { .. } => "union-index-out-of-range",
        DecodeError::BlockTrailingBytes { .. } => "block-trailing-bytes",
        other => panic!("no shared name for {other:?}"),
    }
}

/// Everything that the prototype's record reader gives.
struct Read {
    events: Vec<Value>,
    /// How many of the events are in blocks before the faulty one.
    sound: usize,
    error: Option<DecodeError>,
}

fn read_blocks(reader: &mut ContainerReader<'_>) -> Read {
    let mut read = Read {
        events: Vec::new(),
        sound: 0,
        error: None,
    };
    read.error = (|| {
        while let Some(block) = reader.next_block()? {
            for record in block.records() {
                read.events.push(event(&record?));
            }
            read.sound = read.events.len();
        }
        Ok(())
    })()
    .err();
    read
}

/// What the prototype makes of a file, in the form of a case's expected result. The prototype hands on a block's events
/// as it decodes them. The specification (CAP-3) wants none of a faulty block, so those are left out here.
fn decode(file: &[u8]) -> Value {
    let mut reader = match ContainerReader::open(file, Limits::default()) {
        Ok(reader) => reader,
        Err(error) => {
            return json!({ "schema": null, "codec": null, "events": [], "error": error_name(&error) });
        }
    };
    let read = read_blocks(&mut reader);
    result(
        reader.form(),
        reader.codec(),
        &read.events[..read.sound],
        read.error.as_ref(),
    )
}

fn result(form: SchemaForm, codec: Codec, events: &[Value], error: Option<&DecodeError>) -> Value {
    let schema = match form {
        SchemaForm::Documented => "documented",
        SchemaForm::Observed => "observed",
    };
    let codec = match codec {
        Codec::Null => "null",
        Codec::Deflate => "deflate",
    };
    json!({ "schema": schema, "codec": codec, "events": events, "error": error.map(error_name) })
}

/// As [`decode`], through batches of at most `size` events, all read into `batch`.
fn decode_batches(file: &[u8], size: usize, batch: &mut Batch) -> Value {
    let mut reader = match BatchReader::open(file, Limits::default(), size) {
        Ok(reader) => reader,
        Err(error) => {
            return json!({ "schema": null, "codec": null, "events": [], "error": error_name(&error) });
        }
    };
    let mut events = Vec::new();
    let error = loop {
        match reader.next_batch(batch) {
            Ok(true) => {
                assert!((1..=size).contains(&batch.len()), "{} events", batch.len());
                events.extend(batch.events().map(batch_event));
            }
            Ok(false) => break None,
            Err(error) => break Some(error),
        }
    };
    // Nothing may be left out before the two readers were compared whole.
    let records = read_blocks(&mut ContainerReader::open(file, Limits::default()).unwrap());
    assert_eq!(events, records.events, "batches of {size}");
    events.truncate(records.sound);
    result(reader.form(), reader.codec(), &events, error.as_ref())
}

/// The cases' paths, without their extension. Each must have both its files.
fn case_files() -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../testdata/capture");
    let files: Vec<PathBuf> = ["valid", "malformed", "departures"]
        .iter()
        .flat_map(|folder| fs::read_dir(root.join(folder)).unwrap())
        .map(|entry| entry.unwrap().path())
        .collect();
    let with = |extension: &str| -> BTreeSet<PathBuf> {
        files
            .iter()
            .filter(|path| path.extension().is_some_and(|found| found == extension))
            .map(|path| path.with_extension(""))
            .collect()
    };
    let cases = with("avro");
    assert_eq!(
        cases,
        with("json"),
        "each case has an .avro and a .json file"
    );
    cases.into_iter().collect()
}

/// Batches of at most 1, 2 and 1,000 events. One batch is filled again for every file.
#[test]
fn batches_of_any_size_give_every_expected_result() {
    let mut batch = Batch::new();
    for size in [1, 2, 1000] {
        check_cases(&format!("batches of {size}"), |file| {
            decode_batches(file, size, &mut batch)
        });
    }
}

#[test]
fn every_shared_case_gives_its_expected_result() {
    check_cases("records", decode);
}

fn check_cases(reader: &str, mut decode: impl FnMut(&[u8]) -> Value) {
    let files = case_files();
    assert_eq!(files.len(), CASES);
    let mut differences = Vec::new();
    for path in files {
        let mut expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        let fields = expected.as_object_mut().unwrap();
        fields.remove("about");
        fields.remove("open");
        let actual = decode(&fs::read(path.with_extension("avro")).unwrap());
        if actual != expected {
            differences.push(format!(
                "{}\n  expected {expected}\n  actual   {actual}",
                path.display()
            ));
        }
    }
    assert!(
        differences.is_empty(),
        "{reader}\n{}",
        differences.join("\n")
    );
}

/// The one record of a case with an unexpected schema, as the generic reader gives it.
fn generic_record(case: &str) -> Generic {
    const MILLISECONDS: i64 = 1_797_546_074_123;
    let text = |value: &str| Generic::String(value.to_owned());
    let map = |key: &str, branch, value| {
        Generic::Map([(key.to_owned(), Generic::Union(branch, Box::new(value)))].into())
    };
    let mut fields = vec![
        ("SequenceNumber", Generic::Long(1)),
        ("Offset", text("100")),
        ("EnqueuedTimeUtc", text("12/17/2026 10:21:14 PM")),
        (
            "SystemProperties",
            map("x-opt-enqueued-time", 0, Generic::Long(MILLISECONDS)),
        ),
        ("Properties", map("kind", 2, text("sample"))),
        (
            "Body",
            Generic::Union(1, Box::new(Generic::Bytes(b"hello".to_vec()))),
        ),
    ];
    match case {
        "schema-record-renamed" | "schema-null-system-property" => {}
        "schema-logical-type" => fields[0].1 = Generic::TimestampMillis(1),
        "schema-logical-type-in-map" => {
            let time = Generic::TimestampMillis(MILLISECONDS);
            fields[3].1 = map("x-opt-enqueued-time", 0, time);
        }
        "schema-field-added" => fields.push(("Extra", Generic::Long(7))),
        "schema-field-renamed" => fields[1].0 = "Position",
        "schema-field-type-changed" => fields[2].1 = Generic::Long(MILLISECONDS),
        "schema-fields-swapped" => fields.swap(1, 2),
        "schema-union-reordered" => fields[4].1 = map("kind", 3, text("sample")),
        "schema-not-a-record" => return text("text"),
        other => panic!("no record is given here for {other}"),
    }
    Generic::Record(
        fields
            .into_iter()
            .map(|(name, value)| (name.to_owned(), value))
            .collect(),
    )
}

/// A file with an unexpected schema must be sound otherwise, or its case would show two faults. The
/// specialised reader stops at the schema and cannot tell, so the generic reader reads the records.
#[test]
fn files_with_an_unexpected_schema_are_valid_avro() {
    let mut checked = 0;
    for path in case_files() {
        let expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        if expected["error"] != "unexpected-schema" {
            continue;
        }
        let file = fs::read(path.with_extension("avro")).unwrap();
        let FileReader::Generic(reader) = read_file(&file, Limits::default()).unwrap() else {
            panic!("{} has a Capture schema", path.display());
        };
        let records: Vec<_> = reader.collect::<Result<_, _>>().unwrap();
        let name = path.file_name().unwrap().to_str().unwrap();
        assert_eq!(records, [generic_record(name)], "{name}");
        checked += 1;
    }
    assert_eq!(checked, 10);
}
