//! How long Spruit waits before it sends a request to storage again.

mod backoff;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;

use std::time::Duration;

/// What a request to storage is for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum RequestKind {
    /// A page of the list of files.
    ListFiles,
    /// A part of a file, or its properties.
    ReadFile,
    /// The token that the others need.
    GetToken,
}

/// What the wait before the next try of a request can depend on.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct RetryContext {
    /// What the request is for.
    kind: RequestKind,
    /// How many tries of it have failed.
    failed_tries: u32,
    /// The time until the request's limit. `None` if it has none.
    time_left: Option<Duration>,
    /// What is left of the wait that storage asked for. `None` if it asked for none.
    requested_wait: Option<Duration>,
}
