//! What talks to Azure Storage, through Microsoft's library (decision 0072).
//!
//! The library builds each request and reads each page. Spruit's own HTTP client sits below it, so that Spruit sees every answer before
//! the library does. What a try has seen there decides about its end, and never the library's error: its text can hold what a server
//! wrote, so it is dropped where it comes up (decision 0072, point 11).

mod answer_error;
pub(crate) mod answer_head;
mod arrived;
mod container;
mod entry_address;
mod entry_kind;
mod file_part;
#[cfg(any(test, spruit_first_read))]
pub(crate) mod first_read;
pub(crate) mod held_place;
mod list_page;
mod lookup;
mod marker;
mod markers;
mod page_bounds;
mod page_shape;
pub(crate) mod partition_files;
mod progress;
mod shared_desk;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
pub(crate) mod tests;
pub(crate) mod token;
mod token_desk;
pub(crate) mod token_keeper;
mod token_run;
mod token_sender;
mod wire;

/// Why a request has not brought what was asked for, and another try would not help.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Unusable {
    /// The answer has a status that is no success, and after which there is no other try.
    Refused,
    /// The entry is no longer there. To the question about an entry, every 404 says so (decision 0122, point 5). To a request for a part of a file, only one with
    /// the code for it does (decision 0127, point 9).
    Gone,
    /// The file is no longer the one that the list has named.
    Changed,
    /// The file is in the archive tier, from which nothing can be read.
    Archived,
    /// A page of a listing exceeds one of Spruit's limits. Even a valid page can exceed the byte limit.
    TooLarge,
    /// It has a status of success, and is not what was asked for.
    Unexpected,
    /// There is no memory for it.
    NoMemory,
    /// The request could not be written.
    NoRequest,
}
