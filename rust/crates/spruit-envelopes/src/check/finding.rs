//! What the check finds.

use crate::span::Span;
use crate::{EnvelopeFailure, RunName};

/// One thing that the check learned from an event (CHECK-7). It has names of runs and numbers, and never a text of an event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Finding {
    /// The sender had learned that the hub has these events, and they haven't arrived.
    Missing {
        run: RunName,
        numbers: Span,
        /// Whether one of them may be an event that arrived and failed.
        or_failed: bool,
    },
    /// The sender never learned whether the hub has these events, and they haven't arrived.
    GivenUp { run: RunName, numbers: Span },
    /// Nothing is known about these numbers.
    NotChecked { run: RunName, numbers: Span },
    /// The first event of this run says that more runs ended before it than it names. The page counts this as *not checked*.
    MoreRuns { run: RunName },
    /// Another event with this run and number was delivered before. Nobody knows which of the two is honest.
    NumberUsedTwice { run: RunName, number: i64 },
    /// The event itself has failed, for this reason. Its place is that of the event that was given.
    CannotTell(EnvelopeFailure),
}
