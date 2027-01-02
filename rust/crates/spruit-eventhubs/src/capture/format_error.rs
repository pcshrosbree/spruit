//! The error that a program sees when a Capture file cannot be read, and how the decoder's own errors become one.

use std::fmt::Display;

use super::error::{BlockError, DecodeError};
use super::error_kind::CaptureErrorKind;
use super::error_name::ErrorName;
use super::limits::{self, CaptureLimitName};
use crate::Timestamp;
use crate::read_error::ReadError;

/// A Capture file cannot be read, or not to its end. [`kind`](Self::kind) says why: the file is damaged, or it is sound but
/// goes over a limit, has a schema or a codec that Spruit does not read, or has an event that cannot be used.
///
/// It never holds an event's contents, or a secret such as a signed URL. Only Spruit makes it.
#[derive(Debug, thiserror::Error)]
#[error("{}{}{}", prefix(.0.file_name.as_ref()), .0.message, last_event(.0.last_sequence_number))]
pub struct CaptureFormatError(Box<Contents>);

/// In a box, since a `Result` is as large as its error.
#[derive(Debug)]
struct Contents {
    kind: CaptureErrorKind,
    file_name: Option<ErrorName>,
    offset: Option<u64>,
    in_record: Option<InRecord>,
    limit: Option<(CaptureLimitName, u64)>,
    sequence_number: Option<i64>,
    /// Of an event that can't be used, if its time can be.
    #[cfg_attr(
        not(feature = "storage"),
        expect(dead_code, reason = "only a read of files and hub compares it")
    )]
    enqueued_time: Option<Timestamp>,
    last_sequence_number: Option<i64>,
    new_start: Option<i64>,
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
        self.0.kind
    }

    /// The file: a blob's name, a path, or a URL without the user part, the query and the fragment. `None` if it is not
    /// known, for example for bytes in memory. The name is cut at the first `?` or `#`. One `\\?\` that
    /// it begins with, as some Windows paths do, stays and is not looked at. The result is `None` if nothing else is
    /// left, or if what is left contains a sign of a password or a control character. It is `None` too if the name has more than
    /// 100,000 bytes, and never a shortened name: the error's text then shows how the name begins, with at most 1,024 bytes of it.
    #[must_use]
    pub fn file_name(&self) -> Option<&str> {
        self.0.file_name.as_ref().and_then(ErrorName::field)
    }

    /// Where the fault is, as a position in the file, counted from 0: where the faulty value starts or, for a fault in a
    /// record, where its block starts. For a map block of the header that ends before its size, it is where its entries
    /// ended. `None` for a fault that has no place, such as a missing schema. This is not an event's offset in Event Hubs.
    #[must_use]
    pub fn offset(&self) -> Option<u64> {
        self.0.offset
    }

    /// For a fault in a record, which one of its block it is, counted from 0.
    #[must_use]
    pub fn record(&self) -> Option<u64> {
        self.0.in_record.map(|at| at.record)
    }

    /// For a fault in a record, where the faulty value starts in the block's decompressed data, counted from 0.
    /// For a map block of the record that ends before its size, it is where its entries ended. `None` for an event that cannot
    /// be used.
    #[must_use]
    pub fn data_offset(&self) -> Option<u64> {
        self.0.in_record.and_then(|at| at.data_offset)
    }

    /// For [`CaptureErrorKind::LimitExceeded`], which limit, and its value.
    #[must_use]
    pub fn limit(&self) -> Option<(CaptureLimitName, u64)> {
        self.0.limit
    }

    /// For an event that cannot be used, its sequence number.
    #[must_use]
    pub fn sequence_number(&self) -> Option<i64> {
        self.0.sequence_number
    }

    /// Its enqueued time, if that can be used.
    #[cfg(feature = "storage")]
    pub(crate) fn enqueued_time(&self) -> Option<Timestamp> {
        self.0.enqueued_time
    }

    /// The sequence number of the last event that came out before the fault, or `None` if none did. It is the last one of the
    /// last block that the program has had.
    #[must_use]
    pub fn last_sequence_number(&self) -> Option<i64> {
        self.0.last_sequence_number
    }

    /// The error for an event that cannot be used. Its block starts at `block_offset`, and it is record `place` there.
    pub(crate) fn of_event(
        kind: CaptureErrorKind,
        block_offset: usize,
        place: usize,
        (sequence_number, enqueued_time): (i64, Option<Timestamp>),
        message: String,
    ) -> Self {
        Self(Box::new(Contents {
            kind,
            file_name: None,
            offset: Some(limits::to_u64(block_offset)),
            in_record: Some(InRecord {
                record: limits::to_u64(place),
                data_offset: None,
            }),
            limit: None,
            sequence_number: Some(sequence_number),
            enqueued_time,
            last_sequence_number: None,
            new_start: None,
            message,
        }))
    }

    /// Says which event came out last.
    pub(crate) fn after(mut self, sequence_number: Option<i64>) -> Self {
        self.0.last_sequence_number = sequence_number;
        self
    }

    /// Says which file it is. `name` is a blob's name, a path or a URL that the caller has cleared of secrets. As a second
    /// safeguard, what could hold one is left out here too, or the whole name is.
    pub(crate) fn in_file(mut self, name: &str) -> Self {
        self.0.file_name = ErrorName::of(name);
        self
    }

    /// The sequence number at which a new read can start, if the reader found one (ITEM-22). It is behind the file that cannot be used,
    /// or that of the file's own first event, if the numbers begin again there.
    #[cfg_attr(
        not(test),
        expect(dead_code, reason = "no public read goes over several files yet")
    )]
    pub(crate) fn new_start(&self) -> Option<i64> {
        self.0.new_start
    }

    pub(crate) fn with_new_start(mut self, sequence_number: Option<i64>) -> Self {
        self.0.new_start = sequence_number;
        self
    }
}

fn prefix(file_name: Option<&ErrorName>) -> String {
    file_name.map_or_else(String::new, |name| format!("{name}: "))
}

fn last_event(sequence_number: Option<i64>) -> String {
    sequence_number.map_or_else(String::new, |number| {
        format!("; the last event before it has the sequence number {number}")
    })
}

/// How Windows begins a path that it takes as it stands. `std::fs::canonicalize` returns such paths there. Its `?` is not the one
/// that begins a URL's query.
const WINDOWS_PREFIX: &str = r"\\?\";

/// Sets aside one [`WINDOWS_PREFIX`] at the beginning, if there is one, and cuts the rest at its first `?` or `#`. `None` if
/// nothing is left of the rest, or if what is left has a sign of a password, or a control character. Otherwise it is kept,
/// with the prefix. A secret that has no such sign is not found.
pub(crate) fn without_secrets(name: &str) -> Option<&str> {
    let judged = name.strip_prefix(WINDOWS_PREFIX).unwrap_or(name);
    let rest = judged.split(['?', '#']).next().unwrap_or_default();
    let doubtful = rest.is_empty()
        || rest.contains('@')
        || has_text_after_colon(rest)
        || rest.contains(char::is_control);
    let left_out = judged.len().checked_sub(rest.len())?;
    let end = name.len().checked_sub(left_out)?;
    if doubtful { None } else { name.get(..end) }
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

impl From<DecodeError> for ReadError {
    fn from(fault: DecodeError) -> Self {
        judge(&fault, None, &fault)
    }
}

impl From<BlockError> for ReadError {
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
fn judge(fault: &DecodeError, in_record: Option<(usize, u64)>, words: &impl Display) -> ReadError {
    use CaptureErrorKind as Kind;
    let mut exceeded = None;
    let (kind, offset) = match *fault {
        // That is no fault of the file.
        DecodeError::AllocationFailed { .. } => return ReadError::OutOfMemory,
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
    ReadError::Capture(CaptureFormatError(Box::new(Contents {
        kind,
        file_name: None,
        offset: in_record.map_or(offset, |(block, _)| Some(limits::to_u64(block))),
        in_record: in_record.map(|(_, record)| InRecord {
            record,
            data_offset: offset,
        }),
        limit: exceeded,
        sequence_number: None,
        enqueued_time: None,
        last_sequence_number: None,
        new_start: None,
        message: words.to_string(),
    })))
}
