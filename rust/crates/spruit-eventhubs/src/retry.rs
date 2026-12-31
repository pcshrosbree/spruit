//! When Spruit sends a request to storage or opens a hub, and when it does so again.

pub(crate) mod backoff;
#[cfg(feature = "storage")]
pub(crate) mod clock;
#[cfg(feature = "storage")]
pub(crate) mod outermost;
#[cfg(feature = "storage")]
pub(crate) mod owed;
#[cfg(feature = "storage")]
pub(crate) mod programs_own;
#[cfg(feature = "storage")]
pub(crate) mod run;
#[cfg(feature = "storage")]
pub(crate) mod silence;
pub(crate) mod steps;
#[cfg(feature = "storage")]
pub(crate) mod strategy;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;

use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

/// What a request is for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum RequestKind {
    /// A page of the list of files.
    ListFiles,
    /// A part of a file, or its properties.
    ReadFile,
    /// The token that the others need.
    GetToken,
    /// A receiver of a hub (decision 0110). It goes on until the connection is repaired.
    OpenReceiver,
}

/// The failures after which Spruit can try again (decision 0094, point 2).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum RetryFailure {
    /// Connecting has failed.
    NoConnection,
    /// There is no such name, or the system does not tell this from a name server that is silent.
    HostNotFound,
    /// The credential gives no token.
    NoToken,
    /// No byte has come for 30 seconds. At a hub: no receiver was open by then, or the event at which the read goes on
    /// didn't come within the answer time.
    NoAnswer,
    /// The connection broke, or the answer is cut short or is not HTTP.
    BrokenOff,
    /// HTTP 429 or 503, or a hub says so.
    Busy,
    /// HTTP 408, 500, 502 or 504, or a hub reports a fault of its own.
    ServerError,
    /// The consumer group has as many readers of the partition as it may. Only a hub says so.
    TooManyReaders,
    /// A hub gives a reason that Spruit doesn't know, or none at an opening.
    Unknown,
}

/// What a strategy is told with each call.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct RetryContext {
    /// No other request in the process has this number, and it stays the same over all tries.
    pub(crate) request_number: u64,
    /// What the request is for.
    pub(crate) kind: RequestKind,
    /// How many tries of it have failed.
    pub(crate) failed_tries: u64,
    /// Why the last one failed. `None` if none has.
    pub(crate) last_failure: Option<RetryFailure>,
    /// The HTTP status of the last failure, after `Busy` and `ServerError`.
    pub(crate) http_status: Option<u16>,
    /// The time since the request began.
    pub(crate) elapsed: Duration,
    /// The time until the request's limit. `None` if it has none.
    pub(crate) time_left: Option<Duration>,
    /// What is left of the wait that storage asked for. `None` if it asked for none.
    pub(crate) requested_wait: Option<Duration>,
}

/// How a try has ended, or a wait that was granted.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum TryResult {
    /// The service has answered, also with "not found" or "forbidden".
    Answered,
    /// One of the failures of [`RetryFailure`].
    Failed,
    /// Given up before its outcome was known, or the strategy itself said that it may not go out.
    Abandoned,
}

/// What an open hub remembers of storage, for all its reads (decision 0087, point 6). For its receivers it has another one. Each of the two only ever becomes true, also
/// in a try that fails afterwards: for storage as soon as it has happened, and for a receiver once its opening is over.
#[derive(Debug, Default)]
pub(crate) struct StorageMemory {
    has_had_token: AtomicBool,
    has_found_name: AtomicBool,
}

impl StorageMemory {
    /// The credential has given a token for storage.
    pub(crate) fn token_came(&self) {
        self.has_had_token.store(true, Ordering::Relaxed);
    }

    /// The name server has given an address for the storage account.
    pub(crate) fn name_was_found(&self) {
        self.has_found_name.store(true, Ordering::Relaxed);
    }

    /// Without a token or the account's name, there is another try only if the hub has had it once.
    pub(crate) fn allows_another_try(&self, after: RetryFailure) -> bool {
        match after {
            RetryFailure::NoToken => self.has_had_token.load(Ordering::Relaxed),
            RetryFailure::HostNotFound => self.has_found_name.load(Ordering::Relaxed),
            RetryFailure::NoConnection
            | RetryFailure::NoAnswer
            | RetryFailure::BrokenOff
            | RetryFailure::Busy
            | RetryFailure::ServerError
            | RetryFailure::TooManyReaders
            | RetryFailure::Unknown => true,
        }
    }
}
