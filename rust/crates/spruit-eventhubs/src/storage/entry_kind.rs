//! Whether an entry of a listing is a file.

use reqwest::header::HeaderMap;

use super::answer_head::only;

/// A listing shows a folder like a file without a byte. It names the kind too, but the library does not hand that on. So Spruit asks for
/// the entry's properties (decision 0122).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum EntryKind {
    File,
    /// It is no blob, whatever its name.
    Folder,
}

impl EntryKind {
    /// From the headers of the answer with the entry's properties. An account without real folders sends no such header. An unknown value
    /// counts as a file: its read shows what it is, while a folder would be left out without a word (decision 0122, points 3 and 4).
    pub(super) fn of(headers: &HeaderMap) -> Self {
        match only(headers, "x-ms-resource-type") {
            Some(value) if value.eq_ignore_ascii_case("directory") => Self::Folder,
            _ => Self::File,
        }
    }
}
