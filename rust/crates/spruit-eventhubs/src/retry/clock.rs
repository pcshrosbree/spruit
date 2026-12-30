//! The time that a request has.

use std::future;
use std::time::Duration;

use tokio::time::{self, Instant};

use super::steps::RequestTime;

/// Since when a request runs, and how long it may.
#[derive(Debug, Clone, Copy)]
pub(crate) struct TimeLimit {
    began: Instant,
    /// `None` for no limit.
    limit: Option<Duration>,
}

impl TimeLimit {
    pub(crate) fn starting_now(limit: Option<Duration>) -> Self {
        Self {
            began: Instant::now(),
            limit,
        }
    }

    /// `None` if there is no limit.
    pub(crate) fn left_at(&self, now: Instant) -> Option<Duration> {
        let limit = self.limit?;
        Some(limit.saturating_sub(now.saturating_duration_since(self.began)))
    }

    /// Whether it is over by the end of this wait.
    pub(crate) fn is_over_by(&self, wait: GrantedWait) -> bool {
        // Either the request or the wait began first.
        let head_start = wait.since.saturating_duration_since(self.began);
        let missed = self.began.saturating_duration_since(wait.since);
        let end = wait
            .length
            .saturating_sub(missed)
            .saturating_add(head_start);
        self.limit.is_some_and(|limit| end >= limit)
    }

    /// Comes back when the limit is over, and never if there is none.
    pub(super) async fn is_over(&self) {
        match self.limit {
            Some(limit) => passes(self.began, limit).await,
            None => future::pending().await,
        }
    }
}

/// Comes back once so much time has passed since then.
pub(crate) async fn passes(since: Instant, whole: Duration) {
    while since.elapsed() < whole {
        match since.checked_add(whole) {
            Some(end) => time::sleep_until(end).await,
            // Longer than the clock can count. Tokio sleeps for some years then, and this looks again.
            None => time::sleep(whole).await,
        }
    }
}

/// A wait that the strategy has granted. Its end can be later than the clock can count.
#[derive(Debug, Clone, Copy)]
pub(crate) struct GrantedWait {
    since: Instant,
    length: Duration,
}

impl GrantedWait {
    pub(crate) fn new(since: Instant, length: Duration) -> Self {
        Self { since, length }
    }

    pub(crate) fn is_zero(self) -> bool {
        self.length.is_zero()
    }
}

impl TimeLimit {
    /// The time of the request at this moment.
    pub(super) fn now(&self) -> RequestTime {
        let now = Instant::now();
        RequestTime {
            elapsed: now.saturating_duration_since(self.began),
            left: self.left_at(now),
        }
    }
}
