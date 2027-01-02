//! What storage says of an entry of a listing that can be a folder.

use super::file_part::{inside_quotes, possible_length};
use crate::partition::listed_file::Unavailable;
use crate::partition::new_files::FileVersion;

/// A listing shows a folder like a file without a byte. It names the kind too, but the library does not hand that on. So Spruit asks for
/// the entry's properties (decision 0122).
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum EntryKind {
    File(FileProperties),
    /// It is no blob, whatever its name.
    Folder,
}

/// What the answer says of a file, as far as it counts.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub(crate) struct FileProperties {
    pub(crate) length: Option<u64>,
    /// Without its quotes.
    pub(crate) etag: Option<Box<str>>,
}

impl EntryKind {
    /// From the answer with the entry's properties. `header` gives the value of a header that stands there once and is text. The kind is in `x-ms-resource-type`. An account
    /// without real folders sends none. An unknown value counts as a file: its read shows what it is, while a folder would be left out without a word (decision 0122, points 3 and 4).
    pub(super) fn of<'h>(header: impl Fn(&str) -> Option<&'h str>) -> Self {
        match header("x-ms-resource-type") {
            Some(value) if value.eq_ignore_ascii_case("directory") => Self::Folder,
            _ => Self::File(FileProperties {
                length: header("content-length").and_then(possible_length),
                etag: header("etag").and_then(inside_quotes).map(Box::from),
            }),
        }
    }
}

impl FileProperties {
    /// Whether the listed version has a length by which it can be read (decision 0130, points 5 to 7). The list gives none, or 0. Afterwards, the version has the length of the answer if the list gave none.
    pub(super) fn completes(&self, listed: &mut FileVersion) -> Result<(), Unavailable> {
        listed.length = listed.length.or(self.length);
        let length = listed.length.ok_or(Unavailable::LengthNotKnown)?;
        if length > 0 {
            // The request for the first part shows whether the file has changed.
            return Ok(());
        }
        // Nobody asks for a part, so nothing else would show it.
        let etag = self.etag.as_ref().ok_or(Unavailable::LengthNotKnown)?;
        if listed.etag.as_ref() != Some(etag) {
            return Err(Unavailable::Changed);
        }
        Err(if self.length.is_some_and(|length| length > 0) {
            Unavailable::LengthNotKnown
        } else {
            Unavailable::Empty
        })
    }
}
