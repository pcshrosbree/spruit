//! The error for a refused file as another crate sees it. That crate cannot make one, so this looks at the types only.
#![deny(unreachable_patterns)]

use std::error::Error;
use std::hash::Hash;

use spruit_eventhubs::{CaptureErrorKind, CaptureFormatError, CaptureLimitName};

#[test]
fn the_types_have_the_traits_that_a_program_needs() {
    fn error<T: Error + Send + Sync + 'static>() {}
    fn value<T: Copy + Eq + Hash + std::fmt::Debug>() {}
    error::<CaptureFormatError>();
    value::<CaptureErrorKind>();
    value::<CaptureLimitName>();
}

/// The catch-all is unreachable, and this does not compile, if a list stops being marked as one that can grow.
#[test]
#[expect(
    clippy::match_like_matches_macro,
    reason = "the macro would hide the warning about the catch-all"
)]
fn the_lists_can_grow() {
    let known = match CaptureErrorKind::Truncated {
        CaptureErrorKind::BadMagic
        | CaptureErrorKind::Truncated
        | CaptureErrorKind::VarintOverflow
        | CaptureErrorKind::NegativeLength
        | CaptureErrorKind::LengthExceedsInput
        | CaptureErrorKind::InvalidUtf8
        | CaptureErrorKind::DuplicateMetadataKey
        | CaptureErrorKind::MissingSchema
        | CaptureErrorKind::InvalidSchema
        | CaptureErrorKind::UnexpectedSchema
        | CaptureErrorKind::UnsupportedCodec
        | CaptureErrorKind::MapCountOverflow
        | CaptureErrorKind::MapCountExceedsData
        | CaptureErrorKind::MapBlockSizeMismatch
        | CaptureErrorKind::UnionIndexOutOfRange
        | CaptureErrorKind::NegativeBlockCount
        | CaptureErrorKind::BadSyncMarker
        | CaptureErrorKind::DeflateCorrupt
        | CaptureErrorKind::DeflateTrailingData
        | CaptureErrorKind::BlockCountExceedsData
        | CaptureErrorKind::BlockTrailingBytes
        | CaptureErrorKind::LimitExceeded
        | CaptureErrorKind::SequenceNumberNotRising
        | CaptureErrorKind::EnqueuedTimeUnusable
        | CaptureErrorKind::OffsetUnusable => true,
        _ => false,
    };
    assert!(known);
    let known = match CaptureLimitName::MapEntries {
        CaptureLimitName::MetadataEntries
        | CaptureLimitName::MetadataEntryBytes
        | CaptureLimitName::BlockRecords
        | CaptureLimitName::BlockBytes
        | CaptureLimitName::DecompressedBlockBytes
        | CaptureLimitName::DecompressedFileBytes
        | CaptureLimitName::MapEntries
        | CaptureLimitName::BatchBytes => true,
        _ => false,
    };
    assert!(known);
}
