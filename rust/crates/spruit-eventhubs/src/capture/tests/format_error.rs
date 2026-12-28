//! What a program sees of a refused file, made from each of the decoder's own errors.

use std::error::Error;

use proptest::prelude::*;
use serde_json::Value;

use crate::canonical_form::json_of;
use crate::capture::error::{BlockError, DecodeError};
use crate::{CaptureErrorKind as Kind, CaptureFormatError, CaptureLimitName, ReadError};

/// Made up, and in every part of a URL that can hold one.
const SECRET: &str = "MadeUpSecret";
const OFFSET: usize = 7;

pub(super) fn refused(fault: impl Into<ReadError>) -> CaptureFormatError {
    match fault.into() {
        ReadError::Capture(error) => error,
        error @ (ReadError::OutOfMemory | ReadError::Io(_)) => panic!("{error}"),
    }
}

fn marker() -> DecodeError {
    DecodeError::BadSyncMarker { offset: OFFSET }
}

/// Every error that is about the file. All but two are at `offset`, so that a wrong field shows.
#[expect(
    clippy::too_many_lines,
    reason = "a table, with one entry for each error"
)]
fn faults(offset: usize) -> Vec<(DecodeError, Kind)> {
    let what = "value";
    vec![
        (DecodeError::BadMagic, Kind::BadMagic),
        (
            DecodeError::Truncated {
                offset,
                end: 9,
                what,
            },
            Kind::Truncated,
        ),
        (DecodeError::VarintOverflow { offset }, Kind::VarintOverflow),
        (
            DecodeError::NegativeLength {
                offset,
                value: -1,
                what,
            },
            Kind::NegativeLength,
        ),
        (
            DecodeError::LengthExceedsInput {
                offset,
                length: 9,
                available: 8,
                what,
            },
            Kind::LengthExceedsInput,
        ),
        (DecodeError::InvalidUtf8 { offset, what }, Kind::InvalidUtf8),
        (
            DecodeError::DuplicateMetadataKey { offset, key: what },
            Kind::DuplicateMetadataKey,
        ),
        (DecodeError::MissingSchema, Kind::MissingSchema),
        (DecodeError::InvalidSchema { offset }, Kind::InvalidSchema),
        (
            DecodeError::UnexpectedSchema { offset },
            Kind::UnexpectedSchema,
        ),
        (
            DecodeError::UnsupportedCodec {
                offset,
                name: "zstandard".to_owned(),
            },
            Kind::UnsupportedCodec,
        ),
        (
            DecodeError::MapCountOverflow { offset },
            Kind::MapCountOverflow,
        ),
        (
            DecodeError::MapCountExceedsData {
                offset,
                count: 9,
                available: 8,
            },
            Kind::MapCountExceedsData,
        ),
        (
            DecodeError::MapBlockSizeMismatch {
                offset,
                declared_end: 9,
            },
            Kind::MapBlockSizeMismatch,
        ),
        (
            DecodeError::UnionIndexOutOfRange {
                offset,
                index: 9,
                branches: 2,
                what,
            },
            Kind::UnionIndexOutOfRange,
        ),
        (
            DecodeError::NegativeBlockCount { offset, count: -1 },
            Kind::NegativeBlockCount,
        ),
        (DecodeError::BadSyncMarker { offset }, Kind::BadSyncMarker),
        (DecodeError::DeflateCorrupt { offset }, Kind::DeflateCorrupt),
        (
            DecodeError::DeflateTrailingData { offset },
            Kind::DeflateTrailingData,
        ),
        (
            DecodeError::BlockCountExceedsData {
                offset,
                count: 9,
                available: 8,
            },
            Kind::BlockCountExceedsData,
        ),
        (
            DecodeError::BlockTrailingBytes { offset, extra: 9 },
            Kind::BlockTrailingBytes,
        ),
        (
            DecodeError::LimitExceeded {
                offset,
                limit: CaptureLimitName::MapEntries,
                value: 9,
            },
            Kind::LimitExceeded,
        ),
    ]
}

#[test]
fn every_error_about_the_file_has_its_kind_place_and_words() {
    let faults = [7, 4_000].map(|offset| {
        faults(offset)
            .into_iter()
            .map(move |(fault, kind)| (offset, fault, kind))
    });
    for (offset, fault, kind) in faults.into_iter().flatten() {
        let words = fault.to_string();
        let error = refused(fault);
        assert_eq!(error.kind(), kind);
        let place = if kind == Kind::BadMagic {
            Some(0)
        } else {
            (kind != Kind::MissingSchema).then(|| u64::try_from(offset).unwrap())
        };
        assert_eq!(error.offset(), place, "{kind:?}");
        assert_eq!(error.to_string(), words);
        let limit = (kind == Kind::LimitExceeded).then_some((CaptureLimitName::MapEntries, 9));
        assert_eq!(error.limit(), limit, "{kind:?}");
        assert_eq!((error.record(), error.data_offset()), (None, None));
        assert_eq!(error.file_name(), None);
    }
}

#[test]
fn a_fault_in_a_record_has_its_blocks_place_and_its_own() {
    let error = refused(BlockError::Record {
        block_offset: 500,
        record: 3,
        fault: DecodeError::LimitExceeded {
            offset: OFFSET,
            limit: CaptureLimitName::BatchBytes,
            value: 9,
        },
    });
    assert_eq!(error.kind(), Kind::LimitExceeded);
    assert_eq!(error.offset(), Some(500));
    assert_eq!((error.record(), error.data_offset()), (Some(3), Some(7)));
    assert_eq!(error.limit(), Some((CaptureLimitName::BatchBytes, 9)));
    let words = "record 3 of the block at byte 500: batch-bytes goes over its limit of 9 at byte 7";
    assert_eq!(error.to_string(), words);
    assert!(error.source().is_none());
}

#[test]
fn a_fault_in_a_blocks_framing_is_in_no_record() {
    let error = refused(BlockError::File(marker()));
    assert_eq!((error.offset(), error.record()), (Some(7), None));
    assert_eq!(error.kind(), Kind::BadSyncMarker);
    assert_eq!(error.to_string(), marker().to_string());
}

/// It is no fault of the file, so it must not say so. In a record, it comes with the record's error around it.
#[test]
fn a_lack_of_memory_is_no_refusal() {
    let lack = || DecodeError::AllocationFailed {
        offset: OFFSET,
        bytes: 64,
    };
    let in_record = BlockError::Record {
        block_offset: 500,
        record: 3,
        fault: lack(),
    };
    for failure in [ReadError::from(lack()), in_record.into()] {
        assert!(matches!(failure, ReadError::OutOfMemory), "{failure:?}");
    }
}

/// The same names as in the .NET tests.
#[test]
fn a_files_name_is_kept_without_secrets() {
    for (given, kept) in [
        (
            "ns/hub/0/2026/12/17/10/21/14.avro",
            Some("ns/hub/0/2026/12/17/10/21/14.avro"),
        ),
        ("/data/a file.avro", Some("/data/a file.avro")),
        ("file:///data/a.avro", Some("file:///data/a.avro")),
        ("file:///C:/a.avro", Some("file:///C:/a.avro")),
        ("C:\\a.avro", Some("C:\\a.avro")),
        ("//x.test/c/b.avro", Some("//x.test/c/b.avro")),
        ("https://x.test/c//b.avro", Some("https://x.test/c//b.avro")),
        ("https://x.test/c/b.avro", Some("https://x.test/c/b.avro")),
        (
            "https://x.test:10000/c/b.avro",
            Some("https://x.test:10000/c/b.avro"),
        ),
        ("https://x.test:/c/b.avro", Some("https://x.test:/c/b.avro")),
        ("https://x.test:9", Some("https://x.test:9")),
        ("c/b.avro?sig=MadeUpSecret", Some("c/b.avro")),
        (
            "https://x.test/c/b.avro?sv=1&sig=MadeUpSecret",
            Some("https://x.test/c/b.avro"),
        ),
        (
            "https://x.test/c/b.avro#MadeUpSecret",
            Some("https://x.test/c/b.avro"),
        ),
        (
            "https://x.test/c/b.avro#a?sig=MadeUpSecret",
            Some("https://x.test/c/b.avro"),
        ),
        (
            "https://x.test/c/b.avro?u=me:MadeUpSecret@y",
            Some("https://x.test/c/b.avro"),
        ),
        ("https://MadeUpSecret@x.test/c/b.avro", None),
        ("https://MadeUpSecret/a@x.test/c/b.avro", None),
        ("https://me:MadeUpSecret@x.test/c/b.avro", None),
        ("https://me:MadeUpSecret/a@x.test/b.avro", None),
        ("https://me:MadeUpSecret\\a@x.test/b.avro", None),
        ("https://me:MadeUpSecret#a@x.test/b.avro", None),
        ("https://me:MadeUpSecret?a@x.test/b.avro", None),
        ("https:///me:MadeUpSecret#a@x.test/b.avro", None),
        ("https://x.test//me:MadeUpSecret#a@y.test/b.avro", None),
        ("https://me:12MadeUpSecret#a@x.test/b.avro", None),
        ("https://me:12:MadeUpSecret#a@x.test/b.avro", None),
        ("//me:MadeUpSecret#a@x.test/b.avro", None),
        ("me:MadeUpSecret", None),
        ("https:MadeUpSecret", None),
        ("https://x.test:\u{661}/b.avro", None),
        ("https://x.test:9/a:MadeUpSecret/b.avro", None),
        ("https://[::1]/c/b.avro", None),
        ("10:21:14.avro", None),
        ("a:1:2/b.avro", None),
        ("a@b/c.avro", None),
        ("a.avro\nb", None),
        ("a\u{85}b.avro", None),
        ("?sig=MadeUpSecret", None),
        ("", None),
    ] {
        assert_kept(given, kept);
    }
}

/// Windows begins some paths with `\\?\`. That stays, and the rest is judged as any name. The same names as in the .NET tests.
#[test]
fn a_windows_prefix_stays_in_a_files_name() {
    for (given, kept) in [
        (r"\\?\C:\data\events.avro", Some(r"\\?\C:\data\events.avro")),
        (
            r"\\?\UNC\server\share\a.avro",
            Some(r"\\?\UNC\server\share\a.avro"),
        ),
        (r"\\?\C:\a.avro?sig=MadeUpSecret", Some(r"\\?\C:\a.avro")),
        (r"\\?\C:\a.avro#MadeUpSecret", Some(r"\\?\C:\a.avro")),
        (r"\\?\C:\a.avro?u=me:MadeUpSecret@y", Some(r"\\?\C:\a.avro")),
        (r"\\?\", None),
        (r"\\?\?sig=MadeUpSecret", None),
        (r"\\?\C:\a@b.avro", None),
        (r"\\?\me:MadeUpSecret", None),
        ("\\\\?\\C:\\a\nb.avro", None),
        (
            r"\\?\https://x.test/c/b.avro?sig=MadeUpSecret",
            Some(r"\\?\https://x.test/c/b.avro"),
        ),
        (
            r"\\?\https://x.test/c/b.avro#a?sig=MadeUpSecret",
            Some(r"\\?\https://x.test/c/b.avro"),
        ),
        // Once only.
        (r"\\?\\\?\C:\a.avro", Some(r"\\?\\\")),
        // No other beginning, and nowhere else.
        (r"\\.\C:\a?b", Some(r"\\.\C:\a")),
        (r"\\.\", Some(r"\\.\")),
        ("//?/C:/a", Some("//")),
        (r"\\?C:\a.avro", Some(r"\\")),
        (r"c\\?\C:\a.avro", Some(r"c\\")),
    ] {
        assert_kept(given, kept);
    }
}

fn assert_kept(given: &str, kept: Option<&str>) {
    let error = refused(marker()).in_file(given);
    assert_eq!(error.file_name(), kept, "{given}");
    assert!(!format!("{error} {error:?}").contains(SECRET), "{given}");
    let words = marker().to_string();
    let words = kept.map_or_else(|| words.clone(), |kept| format!("{kept}: {words}"));
    assert_eq!(error.to_string(), words);
}

/// A name as a shared case gives it: a text, none, or pieces with how often each comes.
fn written_out(name: &Value) -> Option<String> {
    let Some(pieces) = name.as_array() else {
        return name.as_str().map(str::to_owned);
    };
    let piece = |piece: &Value| {
        let times = usize::try_from(piece[1].as_u64().unwrap()).unwrap();
        piece[0].as_str().unwrap().repeat(times)
    };
    Some(pieces.iter().map(piece).collect())
}

/// The cases in `testdata/names/errors.json`, which both languages share.
#[test]
fn an_error_keeps_as_much_of_a_long_name_as_the_case_says() {
    let path = concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../../../testdata/names/errors.json"
    );
    let cases = json_of(path.as_ref());
    let cases = cases.as_array().unwrap();
    assert!(cases.len() >= 15, "cases are missing");
    for case in cases {
        let name = &case["name"];
        let error = refused(marker()).in_file(&written_out(&case["file"]).unwrap());
        let (field, text) = (written_out(&case["field"]), written_out(&case["text"]));

        assert_eq!(error.file_name(), field.as_deref(), "{name}");
        let words = marker().to_string();
        let expected = text
            .as_ref()
            .map_or_else(|| words.clone(), |text| format!("{text}: {words}"));
        assert_eq!(error.to_string(), expected, "{name}");
        // The form for finding faults counts as text.
        let shown = format!("file_name: {text:?},");
        assert!(format!("{error:?}").contains(&shown), "{name}: {error:?}");
    }
}

proptest! {
    /// A name that is kept has no sign of a secret.
    ///
    /// **What this proves:** it has no `?`, `#`, `@` or control character, only digits follow a colon up to the next
    /// slash, and the rule leaves it as it is. What the rule missed could be a secret. The one exception is the `?` in
    /// a `\\?\` that the name begins with.
    ///
    /// **Why random inputs matter:** they join the signs in orders that nobody thought of.
    ///
    /// **Parameters:** `pieces`: up to 11 of the signs, and some text that the rule passes over.
    #[test]
    fn a_kept_name_is_clean_and_stays_so(
        pieces in prop::collection::vec(
            prop::sample::select(vec![
                "//", "/", ":", "@", "?", "#", "\\", "https:", "7", "a", ".", "\n", "\u{85}", "\u{661}", r"\\?\",
            ]),
            0..12,
        ),
    ) {
        let error = refused(marker()).in_file(&pieces.concat());
        if let Some(kept) = error.file_name() {
            let rest = kept.strip_prefix(r"\\?\").unwrap_or(kept);
            prop_assert!(!rest.is_empty());
            prop_assert!(!rest.contains(|c: char| matches!(c, '?' | '#' | '@') || c.is_control()));
            for part in rest.split(['/', '\\']) {
                let after = part.split_once(':').map_or("", |(_, after)| after);
                prop_assert!(after.bytes().all(|byte| byte.is_ascii_digit()));
            }
            let again = refused(marker()).in_file(kept);
            prop_assert_eq!(again.file_name(), Some(kept));
        }
    }
}
