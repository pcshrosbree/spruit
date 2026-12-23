//! The error that a program sees when a Capture file is refused, and how the decoder's own errors become one.

use std::fmt::Display;

use super::error::{BlockError, DecodeError};
use super::error_kind::CaptureErrorKind;
use super::limits::{self, CaptureLimitName};

/// A Capture file is refused. [`kind`](Self::kind) says why: the file is damaged, or it is sound but goes over a limit, or
/// has a schema or a codec that Spruit does not read.
///
/// It never holds an event's contents, or a secret such as a signed URL. Only Spruit makes it.
#[derive(Debug, thiserror::Error)]
#[error("{}{message}", prefix(.file_name.as_deref()))]
pub struct CaptureFormatError {
    kind: CaptureErrorKind,
    file_name: Option<String>,
    offset: Option<u64>,
    in_record: Option<InRecord>,
    limit: Option<(CaptureLimitName, u64)>,
    message: String,
}

#[derive(Debug, Clone, Copy)]
struct InRecord {
    record: u64,
    data_offset: Option<u64>,
}

impl CaptureFormatError {
    /// What is wrong.
    #[must_use]
    pub fn kind(&self) -> CaptureErrorKind {
        self.kind
    }

    /// The file: a blob's name, a path, or a URL without the user part, the query and the fragment. `None` if it is not
    /// known, for example for bytes in memory. The name is cut at the first `?` or `#`. The result is `None` if nothing
    /// remains, or if what remains contains a sign of a password or a control character.
    #[must_use]
    pub fn file_name(&self) -> Option<&str> {
        self.file_name.as_deref()
    }

    /// Where the fault is, as a position in the file, counted from 0: where the faulty value starts or, for a fault in a
    /// record, where its block starts. For a map block of the header that ends before its size, it is where its entries
    /// ended. `None` for a fault that has no place, such as a missing schema.
    #[must_use]
    pub fn offset(&self) -> Option<u64> {
        self.offset
    }

    /// For a fault in a record, which one of its block it is, counted from 0.
    #[must_use]
    pub fn record(&self) -> Option<u64> {
        self.in_record.map(|at| at.record)
    }

    /// For a fault in a record, where the faulty value starts in the block's decompressed data, counted from 0.
    /// For a map block of the record that ends before its size, it is where its entries ended.
    #[must_use]
    pub fn data_offset(&self) -> Option<u64> {
        self.in_record.and_then(|at| at.data_offset)
    }

    /// For [`CaptureErrorKind::LimitExceeded`], which limit, and its value.
    #[must_use]
    pub fn limit(&self) -> Option<(CaptureLimitName, u64)> {
        self.limit
    }

    /// Says which file it is. `name` is a blob's name, a path or a URL that the caller has cleared of secrets. As a second
    /// safeguard, what could hold one is left out here too, or the whole name is.
    pub(crate) fn in_file(mut self, name: &str) -> Self {
        self.file_name = without_secrets(name);
        self
    }
}

fn prefix(file_name: Option<&str>) -> String {
    file_name.map_or_else(String::new, |name| format!("{name}: "))
}

/// Leaves out everything from the first `?` or `#`. `None` if nothing is left, or if what is left has a sign of a password,
/// or a control character. It cannot find a secret that has no such sign.
fn without_secrets(name: &str) -> Option<String> {
    let name = name.split(['?', '#']).next().unwrap_or_default();
    let doubtful = name.is_empty()
        || name.contains('@')
        || has_text_after_colon(name)
        || name.contains(char::is_control);
    (!doubtful).then(|| name.to_owned())
}

/// Whether a colon is followed by anything but the digits 0 to 9 before the next slash, the next backslash or the end. So a
/// scheme, a port and a drive's letter pass, and a password does not, unless it is a number.
fn has_text_after_colon(mut text: &str) -> bool {
    while let Some((_, after)) = text.split_once(':') {
        text = after.trim_start_matches(|character: char| character.is_ascii_digit());
        if !text.is_empty() && !text.starts_with(['/', '\\']) {
            return true;
        }
    }
    false
}

/// Why the decoder gave no result.
#[derive(Debug)]
pub(crate) enum Failure {
    /// The file is refused.
    Refused(CaptureFormatError),
    /// There was no memory for this many bytes. That is no fault of the file, so it is no [`CaptureFormatError`].
    OutOfMemory {
        /// The bytes asked for.
        bytes: usize,
    },
}

impl From<DecodeError> for Failure {
    fn from(fault: DecodeError) -> Self {
        judge(&fault, None, &fault)
    }
}

impl From<BlockError> for Failure {
    fn from(error: BlockError) -> Self {
        match &error {
            BlockError::File(fault) => judge(fault, None, &error),
            BlockError::Record {
                block_offset,
                record,
                fault,
            } => judge(fault, Some((*block_offset, *record)), &error),
        }
    }
}

/// What a fault becomes. `in_record` is where the block of a fault in a record starts, and which of its records it is. `words`
/// say what is wrong. The match has no catch-all, so a new error cannot become public, or be lost, without a decision here.
fn judge(fault: &DecodeError, in_record: Option<(usize, u64)>, words: &impl Display) -> Failure {
    use CaptureErrorKind as Kind;
    let mut exceeded = None;
    let (kind, offset) = match *fault {
        DecodeError::AllocationFailed { bytes, .. } => return Failure::OutOfMemory { bytes },
        DecodeError::BadMagic => (Kind::BadMagic, Some(0)),
        DecodeError::Truncated { offset, .. } => (Kind::Truncated, Some(offset)),
        DecodeError::VarintOverflow { offset } => (Kind::VarintOverflow, Some(offset)),
        DecodeError::NegativeLength { offset, .. } => (Kind::NegativeLength, Some(offset)),
        DecodeError::LengthExceedsInput { offset, .. } => (Kind::LengthExceedsInput, Some(offset)),
        DecodeError::InvalidUtf8 { offset, .. } => (Kind::InvalidUtf8, Some(offset)),
        DecodeError::DuplicateMetadataKey { offset, .. } => {
            (Kind::DuplicateMetadataKey, Some(offset))
        }
        DecodeError::MissingSchema => (Kind::MissingSchema, None),
        DecodeError::InvalidSchema { offset } => (Kind::InvalidSchema, Some(offset)),
        DecodeError::UnexpectedSchema { offset } => (Kind::UnexpectedSchema, Some(offset)),
        DecodeError::UnsupportedCodec { offset, .. } => (Kind::UnsupportedCodec, Some(offset)),
        DecodeError::MapCountOverflow { offset } => (Kind::MapCountOverflow, Some(offset)),
        DecodeError::MapCountExceedsData { offset, .. } => {
            (Kind::MapCountExceedsData, Some(offset))
        }
        DecodeError::MapBlockSizeMismatch { offset, .. } => {
            (Kind::MapBlockSizeMismatch, Some(offset))
        }
        DecodeError::UnionIndexOutOfRange { offset, .. } => {
            (Kind::UnionIndexOutOfRange, Some(offset))
        }
        DecodeError::NegativeBlockCount { offset, .. } => (Kind::NegativeBlockCount, Some(offset)),
        DecodeError::BadSyncMarker { offset } => (Kind::BadSyncMarker, Some(offset)),
        DecodeError::DeflateCorrupt { offset } => (Kind::DeflateCorrupt, Some(offset)),
        DecodeError::DeflateTrailingData { offset } => (Kind::DeflateTrailingData, Some(offset)),
        DecodeError::BlockCountExceedsData { offset, .. } => {
            (Kind::BlockCountExceedsData, Some(offset))
        }
        DecodeError::BlockTrailingBytes { offset, .. } => (Kind::BlockTrailingBytes, Some(offset)),
        DecodeError::LimitExceeded {
            offset,
            limit,
            value,
        } => {
            exceeded = Some((limit, value));
            (Kind::LimitExceeded, Some(offset))
        }
    };
    let offset = offset.map(limits::to_u64);
    Failure::Refused(CaptureFormatError {
        kind,
        file_name: None,
        offset: in_record.map_or(offset, |(block, _)| Some(limits::to_u64(block))),
        in_record: in_record.map(|(_, record)| InRecord {
            record,
            data_offset: offset,
        }),
        limit: exceeded,
        message: words.to_string(),
    })
}
