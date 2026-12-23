//! The Capture file cases in `testdata/capture/`, which the .NET implementation reads too.
//!
//! Until the whole decoder is here, each case is checked as far as the header goes: the error of one
//! that is refused there, and otherwise that the header is read, with its codec. Where a case
//! stops follows from its expected result, so no list of names has to be kept.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::Value;

use crate::capture::error::DecodeError;
use crate::capture::header::{Codec, Header};
use crate::capture::limits::Limits;

const FOLDERS: [&str; 3] = ["valid", "malformed", "departures"];
/// So that a case cannot get lost: a change in the number of cases has to be made here too.
const CASES: usize = 115;
const HEADER_FAULTS: usize = 15;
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
        DecodeError::MetadataEntryTooLarge { .. } | DecodeError::MapTooLarge { .. } => {
            "over a limit, which no shared case is"
        }
    }
}

#[test]
fn every_shared_header_is_read_or_refused_as_expected() {
    let (mut checked, mut faults) = (0, 0);
    for path in cases() {
        let file = fs::read(&path).unwrap();
        let expected: Value =
            serde_json::from_slice(&fs::read(path.with_extension("json")).unwrap()).unwrap();
        let error = expected["error"].as_str();
        let result = Header::read(&file, &Limits::default());
        checked += 1;
        // A case that names no schema was refused before its schema was accepted.
        let stops_in_header = expected["schema"].is_null()
            && !error.is_some_and(|name| SCHEMA_ERRORS.contains(&name));
        if stops_in_header {
            faults += 1;
            let refused = shared_name(&result.expect_err("a fault in the header"));
            assert_eq!(Some(refused), error, "{}", path.display());
            continue;
        }
        let header = result.unwrap_or_else(|error| panic!("{}: {error}", path.display()));
        if let Some(codec) = expected["codec"].as_str() {
            let read = match header.codec {
                Codec::Null => "null",
                Codec::Deflate => "deflate",
            };
            assert_eq!(read, codec, "{}", path.display());
        }
        if error.is_none() {
            // A sound file ends with its marker, and has a block after the header.
            assert!(file.ends_with(&header.sync), "{}", path.display());
            assert!(header.end < file.len(), "{}", path.display());
        }
    }
    assert_eq!((checked, faults), (CASES, HEADER_FAULTS));
}
