//! The clock that knows dates. Tokio's knows none, and a test replaces this one.

use std::time::{Duration, SystemTime};

/// Says how long 1970 is ago. Storage can name a date until which it asks to wait, and a token runs out at one.
pub(crate) type DateClock = fn() -> Duration;

/// The clock of the machine.
pub(crate) fn since_1970() -> Duration {
    #[expect(
        clippy::disallowed_methods,
        reason = "this is the clock that a test replaces"
    )]
    let now = SystemTime::now();
    now.duration_since(SystemTime::UNIX_EPOCH)
        .unwrap_or_default()
}
