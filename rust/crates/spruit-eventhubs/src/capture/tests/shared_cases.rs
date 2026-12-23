//! The Capture file cases in `testdata/capture/`, which the .NET implementation reads too.
//!
//! Each file is read in three steps: the header, the schema, and the blocks. A case says which of them refuses its file.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Value, json};

use super::stored::{self, Entries, Stored, events};
use crate::capture::batch::Batch;
use crate::capture::error::{BlockError, DecodeError};
use crate::capture::header::{Codec, Header};
use crate::capture::limits::Limits;
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;
use crate::capture::schema;

const FOLDERS: [&str; 5] = ["valid", "malformed", "departures", "schemas", "limits"];
/// So that a case cannot get lost: a change in the number of cases has to be made here too.
const HEADER_FAULTS: usize = 18;
const SCHEMA_FAULTS: usize = 35;
const READ_TO_THEIR_END: usize = 148;

fn cases() -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/capture");
    let files = FOLDERS
        .iter()
        .flat_map(|folder| fs::read_dir(root.join(folder)).unwrap());
    let mut files: Vec<PathBuf> = files.map(|file| file.unwrap().path()).collect();
    files.retain(|path| {
        path.extension()
            .is_some_and(|extension| extension == "avro")
    });
    files.sort();
    files
}

/// The name that the specification gives an error (CAP-33).
fn shared_name(error: &DecodeError) -> &'static str {
    match error {
        DecodeError::BadMagic => "bad-magic",
        DecodeError::Truncated { .. } => "truncated",
        DecodeError::VarintOverflow { .. } => "varint-overflow",
        DecodeError::NegativeLength { .. } => "negative-length",
        DecodeError::LengthExceedsInput { .. } => "length-exceeds-input",
        DecodeError::InvalidUtf8 { .. } => "invalid-utf8",
        DecodeError::DuplicateMetadataKey { .. } => "duplicate-metadata-key",
        DecodeError::MissingSchema => "missing-schema",
        DecodeError::InvalidSchema { .. } => "invalid-schema",
        DecodeError::UnexpectedSchema { .. } => "unexpected-schema",
        DecodeError::UnsupportedCodec { .. } => "unsupported-codec",
        DecodeError::MapCountOverflow { .. } => "map-count-overflow",
        DecodeError::MapCountExceedsData { .. } => "map-count-exceeds-data",
        DecodeError::MapBlockSizeMismatch { .. } => "map-block-size-mismatch",
        DecodeError::UnionIndexOutOfRange { .. } => "union-index-out-of-range",
        DecodeError::NegativeBlockCount { .. } => "negative-block-count",
        DecodeError::BadSyncMarker { .. } => "bad-sync-marker",
        DecodeError::DeflateCorrupt { .. } => "deflate-corrupt",
        DecodeError::DeflateTrailingData { .. } => "deflate-trailing-data",
        DecodeError::BlockCountExceedsData { .. } => "block-count-exceeds-data",
        DecodeError::BlockTrailingBytes { .. } => "block-trailing-bytes",
        DecodeError::LimitExceeded { .. } => "limit-exceeded",
        DecodeError::AllocationFailed { .. } => "out of memory, which no shared case is",
    }
}

/// The limits of a case: the defaults, but for those that its `limits` names.
fn limits_of(case: &Value) -> Limits {
    let mut limits = Limits::default();
    let Some(given) = case.get("limits") else {
        return limits;
    };
    for (name, value) in given.as_object().unwrap() {
        let value = value.as_u64().unwrap();
        let bytes = || usize::try_from(value).unwrap();
        match name.as_str() {
            "metadata-entries" => limits.max_metadata_entries = value,
            "metadata-entry-bytes" => limits.max_metadata_entry_bytes = bytes(),
            "block-records" => limits.max_block_records = value,
            "block-bytes" => limits.max_block_bytes = bytes(),
            "decompressed-block-bytes" => limits.max_decompressed_block_bytes = bytes(),
            "decompressed-file-bytes" => limits.max_decompressed_file_bytes = value,
            "map-entries" => limits.max_map_entries = value,
            "batch-bytes" => limits.max_batch_bytes = bytes(),
            other => panic!("a limit called {other}"),
        }
    }
    limits
}

/// Compares an error with what the case says: its name, and for a limit which one it is and its value.
fn check_error(case: &Value, given: Option<&DecodeError>, path: &str) {
    assert_eq!(given.map(shared_name), case["error"].as_str(), "{path}");
    let limit = match given {
        Some(DecodeError::LimitExceeded { limit, value, .. }) => {
            Some((limit.to_string(), json!(value)))
        }
        _ => None,
    };
    let expected = case.get("limit").map(|name| {
        let name = name.as_str().unwrap();
        (name.to_owned(), case["limits"][name].clone())
    });
    assert_eq!(limit, expected, "{path}");
}

/// Checks the case of a file that is refused before its first block: nothing of the file is known or delivered.
fn check_not_opened(case: &Value, refused: &DecodeError, path: &str) {
    check_error(case, Some(refused), path);
    let rest = [&case["schema"], &case["codec"], &case["events"]];
    assert_eq!(rest, [&Value::Null, &Value::Null, &json!([])], "{path}");
}

/// An event as the cases write it down.
fn written(event: &Stored) -> Value {
    let entries = |entries: &Entries| entries.iter().map(written_entry).collect::<Vec<_>>();
    json!({
        "seq": event.sequence_number,
        "offset": event.offset,
        "enqueued_time_utc": event.enqueued_time_utc,
        "system_properties": entries(&event.system_properties),
        "properties": entries(&event.properties),
        "body": event.body.as_deref().map(hex),
    })
}

fn written_entry((key, value): &(String, stored::Value)) -> Value {
    let value = match value {
        stored::Value::Long(value) => json!({ "long": value }),
        stored::Value::Double(bits) => json!({ "double": format!("{bits:016x}") }),
        stored::Value::String(value) => json!({ "string": value }),
        stored::Value::Bytes(value) => json!({ "bytes": hex(value) }),
        stored::Value::Null => json!({ "null": null }),
    };
    json!([key, value])
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

/// Reads all blocks. Gives the events, and the error if there is one.
fn read_blocks(
    file: &[u8],
    header: &Header<'_>,
    schema: CaptureSchema,
    limits: Limits,
) -> (Vec<Value>, Option<DecodeError>) {
    let mut reader = BlockReader::new(file, header, schema, limits);
    let mut batch = Batch::new();
    let mut found = Vec::new();
    loop {
        let read = reader.read_block(&mut batch);
        found.extend(events(&batch).iter().map(written));
        match read {
            Ok(true) => {}
            Ok(false) => return (found, None),
            Err(BlockError::File(fault) | BlockError::Record { fault, .. }) => {
                return (found, Some(fault));
            }
        }
    }
}

#[test]
fn every_shared_case_is_read_or_refused_as_expected() {
    let (mut header_faults, mut schema_faults, mut whole) = (0, 0, 0);
    for path in cases() {
        let name = path.display().to_string();
        let file = fs::read(&path).unwrap();
        let expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        let limits = limits_of(&expected);
        let header = match Header::read(&file, &limits) {
            Ok(header) => header,
            Err(refused) => {
                check_not_opened(&expected, &refused, &name);
                header_faults += 1;
                continue;
            }
        };
        let schema = match schema::identify(header.schema_json, header.schema_offset) {
            Ok(schema) => schema,
            Err(refused) => {
                check_not_opened(&expected, &refused, &name);
                schema_faults += 1;
                continue;
            }
        };
        let schema_name = match schema {
            CaptureSchema::Documented => "documented",
            CaptureSchema::Observed => "observed",
        };
        assert_eq!(Some(schema_name), expected["schema"].as_str(), "{name}");
        let codec = match header.codec {
            Codec::Null => "null",
            Codec::Deflate => "deflate",
        };
        assert_eq!(Some(codec), expected["codec"].as_str(), "{name}");
        let (events, refused) = read_blocks(&file, &header, schema, limits);
        check_error(&expected, refused.as_ref(), &name);
        assert_eq!(Value::Array(events), expected["events"], "{name}");
        whole += 1;
    }
    assert_eq!(
        (header_faults, schema_faults, whole),
        (HEADER_FAULTS, SCHEMA_FAULTS, READ_TO_THEIR_END)
    );
}
