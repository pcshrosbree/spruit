//! The Capture file cases in `testdata/capture/`, which the .NET implementation reads too.
//!
//! Comparing schemas is the caller's part. So a case says which schema its file has, and one that is refused for its
//! schema is read as far as the header. Which cases those are follows from their expected results, so no list of
//! names has to be kept.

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

const FOLDERS: [&str; 3] = ["valid", "malformed", "departures"];
/// The results that need the schema to be looked at, which comes after the header.
const SCHEMA_ERRORS: [&str; 2] = ["invalid-schema", "unexpected-schema"];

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

/// The name that the specification gives an error (CAP-33). The limits have none yet.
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
        DecodeError::UnsupportedCodec { .. } => "unsupported-codec",
        DecodeError::MapCountOverflow { .. } => "map-count-overflow",
        DecodeError::MapCountExceedsData { .. } => "map-count-exceeds-data",
        DecodeError::MapBlockSizeMismatch { .. } => "map-block-size-mismatch",
        DecodeError::UnionIndexOutOfRange { .. } => "union-index-out-of-range",
        DecodeError::NegativeBlockCount { .. } => "negative-block-count",
        DecodeError::BadSyncMarker { .. } => "bad-sync-marker",
        DecodeError::DeflateCorrupt { .. } => "deflate-corrupt",
        DecodeError::DeflateTruncated { .. } => "deflate-truncated",
        DecodeError::DeflateTrailingData { .. } => "deflate-trailing-data",
        DecodeError::BlockCountExceedsData { .. } => "block-count-exceeds-data",
        DecodeError::BlockTrailingBytes { .. } => "block-trailing-bytes",
        DecodeError::MetadataEntryTooLarge { .. }
        | DecodeError::MapTooLarge { .. }
        | DecodeError::BlockTooManyRecords { .. }
        | DecodeError::BlockTooLarge { .. }
        | DecodeError::DecompressedBlockTooLarge { .. }
        | DecodeError::CompressionRatioExceeded { .. }
        | DecodeError::DecompressedFileTooLarge { .. }
        | DecodeError::BatchTooLarge { .. }
        | DecodeError::AllocationFailed { .. } => "over a limit, which no shared case is",
    }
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

/// Reads all blocks. Gives the events, and the name of the error if there is one.
fn read_blocks(
    file: &[u8],
    header: &Header<'_>,
    schema: CaptureSchema,
) -> (Vec<Value>, Option<&'static str>) {
    let limits = Limits::default();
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
                return (found, Some(shared_name(&fault)));
            }
        }
    }
}

#[test]
fn every_shared_case_is_read_or_refused_as_expected() {
    let (mut header_faults, mut schema_faults, mut whole) = (0, 0, 0);
    for path in cases() {
        let name = path.display();
        let file = fs::read(&path).unwrap();
        let expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        let error = expected["error"].as_str();
        let header = Header::read(&file, &Limits::default());
        let schema = match expected["schema"].as_str() {
            Some("observed") => CaptureSchema::Observed,
            Some("documented") => CaptureSchema::Documented,
            Some(other) => panic!("{name}: a schema called {other}"),
            None if error.is_some_and(|error| SCHEMA_ERRORS.contains(&error)) => {
                assert!(header.is_ok(), "{name}: {header:?}");
                schema_faults += 1;
                continue;
            }
            None => {
                let refused = shared_name(&header.expect_err("a fault in the header"));
                assert_eq!(Some(refused), error, "{name}");
                header_faults += 1;
                continue;
            }
        };
        let header = header.unwrap_or_else(|error| panic!("{name}: {error}"));
        let codec = match header.codec {
            Codec::Null => "null",
            Codec::Deflate => "deflate",
        };
        assert_eq!(Some(codec), expected["codec"].as_str(), "{name}");
        let (events, refused) = read_blocks(&file, &header, schema);
        assert_eq!(refused, error, "{name}");
        assert_eq!(Value::Array(events), expected["events"], "{name}");
        whole += 1;
    }
    // So that a case cannot get lost: a change in the number of cases has to be made here too.
    assert_eq!((header_faults, schema_faults, whole), (15, 12, 89));
}
