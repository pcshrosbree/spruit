//! The marker that a page of the list names, and by which the next one is asked for.

use std::fmt;

use azure_core::http::Url;

/// Nothing prints it, since it can hold a file's name (decision 0135, point 3).
///
/// On its way to storage it goes past the library, down to Spruit's own HTTP client. The library would write it into the program's log
/// with the address of the request.
#[derive(Clone, PartialEq, Eq, Hash)]
pub(crate) struct Marker(String);

impl Marker {
    /// `None` for an empty text: then there is no next page.
    pub(super) fn of(text: String) -> Option<Self> {
        (!text.is_empty()).then_some(Self(text))
    }

    #[cfg(test)]
    pub(super) fn text(&self) -> &str {
        &self.0
    }

    /// Only for the address that goes out. The library still has its own, and logs it once more after the answer.
    pub(super) fn goes_into(&self, address: &mut Url) {
        address.query_pairs_mut().append_pair("marker", &self.0);
    }
}

impl fmt::Debug for Marker {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Marker")
    }
}
