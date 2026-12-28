//! Whether an entry of a listing is a file.

/// A listing shows a folder like a file without a byte. It names the kind too, but the library does not hand that on. So Spruit asks for
/// the entry's properties (decision 0122).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum EntryKind {
    File,
    /// It is no blob, whatever its name.
    Folder,
}

impl EntryKind {
    /// From the header `x-ms-resource-type` of the answer with the entry's properties, if it stands there once and is text. An account
    /// without real folders sends none. An unknown value counts as a file: its read shows what it is, while a folder would be left out without a word (decision 0122, points 3 and 4).
    pub(super) fn of(resource_type: Option<&str>) -> Self {
        match resource_type {
            Some(value) if value.eq_ignore_ascii_case("directory") => Self::Folder,
            _ => Self::File,
        }
    }
}
