//! What talks to Azure Storage, through Microsoft's library (decision 0072).
//!
//! The library builds each request and reads each page. Spruit's own HTTP client sits below it, so that Spruit sees every answer before
//! the library does. What a try has seen there decides about its end, and never the library's error: its text can hold what a server
//! wrote, so it is dropped where it comes up (decision 0072, point 11).

pub(crate) mod answer_head;
mod container;
mod list_page;
mod lookup;
mod page_bounds;
mod page_shape;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
mod wire;

/// Why storage's answer gives no page of a listing, and another try would not help.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NoPage {
    /// The answer has a status that is no success, and after which there is no other try.
    Refused,
    /// The page exceeds one of Spruit's limits. Even a valid page can exceed the byte limit.
    TooLarge,
    /// It has a status of success and is no page of a listing.
    NotAListing,
    /// There is no memory for it.
    NoMemory,
    /// The request could not be written.
    NoRequest,
}
