//! The marker by which a page of the list is asked for.

use std::fmt;

use azure_core::http::Url;

/// Goes past the storage library, down to Spruit's own HTTP client. The library would write it into the program's log with the address of
/// the request, and a marker can hold a file's name (decision 0135, point 3). Nothing prints it.
#[derive(Clone)]
pub(super) struct Marker(String);

impl Marker {
    pub(super) fn of(text: String) -> Self {
        Self(text)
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
