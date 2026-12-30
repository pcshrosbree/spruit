//! The clock of the machine in a test that pauses tokio's: it goes on with that one, and can be set.

use std::cell::Cell;
use std::future::Future;
use std::pin::{Pin, pin};
use std::task::{Context, Waker};
use std::time::Duration;

use tokio::time::{self, Instant};

use super::token_keeper_tests::NOW;

thread_local! {
    static START: Cell<Option<Instant>> = const { Cell::new(None) };
}

/// It begins anew, with the next look at it.
pub(super) fn starts_the_machine() {
    START.set(None);
}

/// Each test has a thread of its own, and so it has a clock of its own.
pub(super) fn machine() -> Duration {
    let now = Instant::now();
    let start = START.get().unwrap_or(now);
    START.set(Some(start));
    Duration::from_secs(NOW) + now.duration_since(start)
}

/// It goes on by itself, and tokio's does not.
pub(super) fn sets_the_machine_forward(by: Duration) {
    let start = START.get().unwrap_or_else(Instant::now);
    START.set(Some(start.checked_sub(by).unwrap()));
}

/// Somebody sets it back. Tokio's goes on.
pub(super) fn sets_the_machine_back(by: Duration) {
    START.set(START.get().map(|start| start + by));
}

/// Polls it once, and nobody is woken for it.
pub(super) fn is_waiting(waiting: Pin<&mut (impl Future + ?Sized)>) -> bool {
    let mut context = Context::from_waker(Waker::noop());
    waiting.poll(&mut context).is_pending()
}

/// Lets the time pass, and no other task run. The clock goes on in the first poll already.
pub(super) fn goes_on(time: Duration) {
    let advance = pin!(time::advance(time));
    assert!(is_waiting(advance));
}
