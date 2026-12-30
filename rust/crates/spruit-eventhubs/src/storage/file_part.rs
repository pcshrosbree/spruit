//! A part of a file, and which answer brings it (decisions 0111 and 0127).

use reqwest::header::HeaderMap;

use super::Unusable;
use super::answer_head::{AnswerHead, StorageCode, only};
use super::entry_address::EntryAddress;
use super::list_page::{Entry, is_etag};

/// A file with more bytes is not read: each file is held in memory as a whole. This goes once a file is read in parts.
pub(crate) const LONGEST_FILE: u64 = 64 * 1024 * 1024;

/// The first room for the bytes of a part.
const FIRST_ROOM: usize = 64 * 1024;

/// Which bytes a request asks for, of the version of the file that the list has named.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct FilePart {
    pub(crate) address: EntryAddress,
    /// Without its quotes.
    pub(crate) etag: String,
    /// Of the whole file. The part does not go past it.
    pub(crate) file_length: u64,
    pub(crate) first: u64,
    /// Not zero.
    pub(crate) length: u64,
}

/// Why Spruit does not ask for a file that the list has named.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NotAsked {
    #[error("no address can mean the name of the file")]
    NoAddress,
    /// Without it, nobody could tell the listed version from another one (decision 0072, point 7).
    #[error("the list of files has no usable ETag for the file")]
    NoEtag,
    /// What follows then is not built yet (decision 0130, points 5 to 7).
    #[error("the list of files has no length for the file, or the length 0")]
    NoLength,
    #[error("the file has {length} bytes, and Spruit reads files of at most {most} bytes")]
    TooLong { length: u64, most: u64 },
}

impl FilePart {
    /// All bytes of a file.
    pub(crate) fn whole(file: &Entry) -> Result<Self, NotAsked> {
        let address = EntryAddress::of(&file.name).ok_or(NotAsked::NoAddress)?;
        let length = file.length.filter(|length| *length > 0);
        let length = length.ok_or(NotAsked::NoLength)?;
        if length > LONGEST_FILE {
            return Err(NotAsked::TooLong {
                length,
                most: LONGEST_FILE,
            });
        }
        Ok(Self {
            address,
            etag: file.etag.clone().ok_or(NotAsked::NoEtag)?,
            file_length: length,
            first: 0,
            length,
        })
    }

    /// Whether the body of this answer is the part. The caller has looked at the length that the answer names, and at whether there can be another try: both go
    /// before this.
    pub(super) fn is_brought_by(
        &self,
        head: AnswerHead,
        headers: &HeaderMap,
    ) -> Result<(), Unusable> {
        if !(200..300).contains(&head.status) {
            return Err(refusal(head));
        }
        let etag = only(headers, "etag").and_then(inside_quotes);
        // This goes before everything else that can be wrong: a new read can help.
        if etag.is_some_and(|etag| etag != self.etag) {
            return Err(Unusable::Changed);
        }
        // Whatever the header says, the bytes of a frame are not the file's.
        let is_in_a_frame = headers.contains_key("x-ms-structured-body");
        let is_the_range = || only(headers, "content-range").is_some_and(|range| self.is(range));
        let is_it = head.status == 206 && etag.is_some() && !is_in_a_frame && is_the_range();
        is_it.then_some(()).ok_or(Unusable::Unexpected)
    }

    /// Whether `Content-Range` names this part, as in `bytes 0-3/10`. A star for the length of the file is no fault.
    fn is(&self, content_range: &str) -> bool {
        let is_it = || {
            let (unit, rest) = content_range.split_once(' ')?;
            let (range, whole) = rest.split_once('/')?;
            let (first, last) = range.split_once('-')?;
            let end = number(last)?.checked_add(1)?;
            let is_the_file = whole == "*" || number(whole)? == self.file_length;
            Some(
                unit.eq_ignore_ascii_case("bytes")
                    && number(first)? == self.first
                    && end == self.first.checked_add(self.length)?
                    && is_the_file,
            )
        };
        is_it().unwrap_or_default()
    }
}

/// What a refusal says of the file (decision 0127, point 9). A 401 is about the token.
fn refusal(head: AnswerHead) -> Unusable {
    match (head.status, head.code) {
        (401, _) => Unusable::Refused,
        (_, Some(StorageCode::BlobArchived)) => Unusable::Archived,
        (412, _) => Unusable::Changed,
        (404, Some(StorageCode::BlobNotFound)) => Unusable::Gone,
        _ => Unusable::Refused,
    }
}

/// The ETag of an answer, in the one form that counts (decision 0127, point 3).
fn inside_quotes(etag: &str) -> Option<&str> {
    let inside = etag.strip_prefix('"')?.strip_suffix('"')?;
    is_etag(inside).then_some(inside)
}

/// A number of digits alone. Zeros before it change nothing.
fn number(digits: &str) -> Option<u64> {
    let is_number = !digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit());
    let digits = digits.trim_start_matches('0');
    if is_number && digits.is_empty() {
        return Some(0);
    }
    is_number.then(|| digits.parse().ok()).flatten()
}

/// How much room `needed` bytes of a part get, if there are `most` of them in the end: rounded up to a power of two, but never more than all. While the bytes
/// move, the old room is there beside the new one. For [`LONGEST_FILE`], both together have at most one and a half times its bytes.
pub(super) fn room(needed: usize, most: usize) -> usize {
    let room = needed.max(FIRST_ROOM).checked_next_power_of_two();
    room.map_or(most, |room| room.min(most))
}
