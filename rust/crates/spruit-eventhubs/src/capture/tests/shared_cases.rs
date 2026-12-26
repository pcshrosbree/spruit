//! The Capture file cases in `testdata/capture/`, which the .NET implementation reads too.
//!
//! Each file is read in three steps: the header, the schema, and the blocks. A case says which of them refuses its file.
//! It is read from three sources, and each has to give what the case says.
//! An error is compared in its public form.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Value, json};

use super::format_error;
use super::sources;
use super::stored::{self, Entries, Stored, events};
use crate::capture::batch::Batch;
use crate::capture::error_kind::CaptureErrorKind;
use crate::capture::format_error::CaptureFormatError;
use crate::capture::header::{Codec, Header};
use crate::capture::limits::{DecompressedBlockBytes, Limits};
use crate::capture::pieces::Pieces;
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;
use crate::capture::schema;

const FOLDERS: [&str; 6] = [
    "valid",
    "malformed",
    "departures",
    "schemas",
    "limits",
    "real",
];
/// So that a case cannot get lost: a change in the number of cases has to be made here too.
const HEADER_FAULTS: usize = 19;
const SCHEMA_FAULTS: usize = 35;
const READ_TO_THEIR_END: usize = 150;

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
fn shared_name(kind: CaptureErrorKind) -> &'static str {
    match kind {
        CaptureErrorKind::BadMagic => "bad-magic",
        CaptureErrorKind::Truncated => "truncated",
        CaptureErrorKind::VarintOverflow => "varint-overflow",
        CaptureErrorKind::NegativeLength => "negative-length",
        CaptureErrorKind::LengthExceedsInput => "length-exceeds-input",
        CaptureErrorKind::InvalidUtf8 => "invalid-utf8",
        CaptureErrorKind::DuplicateMetadataKey => "duplicate-metadata-key",
        CaptureErrorKind::MissingSchema => "missing-schema",
        CaptureErrorKind::InvalidSchema => "invalid-schema",
        CaptureErrorKind::UnexpectedSchema => "unexpected-schema",
        CaptureErrorKind::UnsupportedCodec => "unsupported-codec",
        CaptureErrorKind::MapCountOverflow => "map-count-overflow",
        CaptureErrorKind::MapCountExceedsData => "map-count-exceeds-data",
        CaptureErrorKind::MapBlockSizeMismatch => "map-block-size-mismatch",
        CaptureErrorKind::UnionIndexOutOfRange => "union-index-out-of-range",
        CaptureErrorKind::NegativeBlockCount => "negative-block-count",
        CaptureErrorKind::BadSyncMarker => "bad-sync-marker",
        CaptureErrorKind::DeflateCorrupt => "deflate-corrupt",
        CaptureErrorKind::DeflateTrailingData => "deflate-trailing-data",
        CaptureErrorKind::BlockCountExceedsData => "block-count-exceeds-data",
        CaptureErrorKind::BlockTrailingBytes => "block-trailing-bytes",
        CaptureErrorKind::LimitExceeded => "limit-exceeded",
        CaptureErrorKind::SequenceNumberNotRising
        | CaptureErrorKind::EnqueuedTimeUnusable
        | CaptureErrorKind::OffsetUnusable => panic!("the decoder does not judge an event"),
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
            "decompressed-block-bytes" => {
                limits.max_decompressed_block_bytes = DecompressedBlockBytes::new(bytes()).unwrap()
            }
            "decompressed-file-bytes" => limits.max_decompressed_file_bytes = value,
            "map-entries" => limits.max_map_entries = value,
            "batch-bytes" => limits.max_batch_bytes = bytes(),
            other => panic!("a limit called {other}"),
        }
    }
    limits
}

/// Compares an error with what the case says: its name, and for a limit which one it is and its value.
fn check_error(case: &Value, given: Option<&CaptureFormatError>, path: &str) {
    assert_eq!(
        given.map(|error| shared_name(error.kind())),
        case["error"].as_str(),
        "{path}"
    );
    let limit = given
        .and_then(CaptureFormatError::limit)
        .map(|(limit, value)| (limit.to_string(), json!(value)));
    let expected = case.get("limit").map(|name| {
        let name = name.as_str().unwrap();
        (name.to_owned(), case["limits"][name].clone())
    });
    assert_eq!(limit, expected, "{path}");
}

/// Checks the case of a file that is refused before its first block: nothing of the file is known or delivered.
fn check_not_opened(case: &Value, error: &CaptureFormatError, path: &str) {
    check_error(case, Some(error), path);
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
    source: &mut Pieces<'_>,
    header: &Header<'_>,
    schema: CaptureSchema,
    limits: Limits,
) -> (Vec<Value>, Option<CaptureFormatError>) {
    let mut reader = BlockReader::new(header.framing, schema, limits);
    let mut batch = Batch::new();
    let mut found = Vec::new();
    loop {
        let read = source.read_block(&mut reader, &mut batch);
        found.extend(events(&batch).iter().map(written));
        match read {
            Ok(true) => {}
            Ok(false) => return (found, None),
            Err(error) => return (found, Some(format_error::refused(error))),
        }
    }
}

/// How far a file is read.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Reached {
    HeaderFault,
    SchemaFault,
    Blocks,
}

fn check_case(source: &mut Pieces<'_>, expected: &Value, name: &str) -> Reached {
    let limits = limits_of(expected);
    let header = match source.read_header(&limits) {
        Ok(header) => header,
        Err(error) => {
            check_not_opened(expected, &format_error::refused(error), name);
            return Reached::HeaderFault;
        }
    };
    let schema = match schema::identify(header.schema_json, header.schema_offset) {
        Ok(schema) => schema,
        Err(error) => {
            check_not_opened(expected, &format_error::refused(error), name);
            return Reached::SchemaFault;
        }
    };
    let schema_name = match schema {
        CaptureSchema::Documented => "documented",
        CaptureSchema::Observed => "observed",
    };
    assert_eq!(Some(schema_name), expected["schema"].as_str(), "{name}");
    let codec = match header.framing.codec {
        Codec::Null => "null",
        Codec::Deflate => "deflate",
    };
    assert_eq!(Some(codec), expected["codec"].as_str(), "{name}");
    let (events, error) = read_blocks(source, &header, schema, limits);
    check_error(expected, error.as_ref(), name);
    assert_eq!(Value::Array(events), expected["events"], "{name}");
    Reached::Blocks
}

#[test]
fn every_shared_case_is_read_or_refused_as_expected() {
    let mut reached = Vec::new();
    for path in cases() {
        let file = fs::read(&path).unwrap();
        let expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        for (mut source, name) in sources(&file).into_iter().zip(["whole", "exact", "ahead"]) {
            let name = format!("{}, {name}", path.display());
            reached.push(check_case(&mut source, &expected, &name));
        }
    }
    for (step, cases) in [
        (Reached::HeaderFault, HEADER_FAULTS),
        (Reached::SchemaFault, SCHEMA_FAULTS),
        (Reached::Blocks, READ_TO_THEIR_END),
    ] {
        let found = reached.iter().filter(|&&reached| reached == step).count();
        assert_eq!(found, 3 * cases, "{step:?}");
    }
}
