//! What decides about the waits between the tries of a request.

use std::time::Duration;

use super::backoff::Backoff;
use super::{RetryContext, TryResult};

/// Decides how long a request waits before each try, and whether the try may go out (decisions 0086, 0090 and 0094).
///
/// One object serves all requests of a hub, from several threads at once. Its methods have to return promptly, since Spruit cannot
/// interrupt them.
pub(crate) trait RetryStrategy: Send + Sync {
    /// How long to wait before the next try, the first one included. `None` gives the request up.
    fn wait_before(&self, next: &RetryContext) -> Option<Duration>;

    /// Whether the try may go out, asked right after the wait. After a no, Spruit pauses shortly and asks for a wait again. If the request
    /// is for a new token and the old one is still good, a no ends it.
    fn may_send(&self, _next: &RetryContext) -> bool {
        true
    }

    /// What came of a wait that was granted. It comes once for each, with the values of the last question before it. It must not panic.
    fn ended(&self, _what: &RetryContext, _result: TryResult) {}
}

impl RetryStrategy for Backoff {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        Some(Self::wait_before(self, next))
    }
}
