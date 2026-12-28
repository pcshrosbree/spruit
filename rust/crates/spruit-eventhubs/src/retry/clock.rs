//! The time that a request has: a limit of its own, or for the fetch of a token the limits of all requests that wait for it.

use std::future;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use tokio::sync::{Notify, watch};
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
    fn left_at(&self, now: Instant) -> Option<Duration> {
        let limit = self.limit?;
        Some(limit.saturating_sub(now.saturating_duration_since(self.began)))
    }

    /// Whether it is over by the end of this wait.
    fn is_over_by(&self, wait: GrantedWait) -> bool {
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
    async fn is_over(&self) {
        match self.limit {
            Some(limit) => passes(self.began, limit).await,
            None => future::pending().await,
        }
    }
}

/// Comes back once so much time has passed since then.
pub(super) async fn passes(since: Instant, whole: Duration) {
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
struct GrantedWait {
    since: Instant,
    length: Duration,
}

/// The limits of the requests that wait for one fetch of a token (decision 0093, point 1).
#[derive(Debug)]
pub(crate) struct Waiters {
    limits: Mutex<Limits>,
    /// Somebody has left, so the longest limit can be shorter now.
    has_left: Notify,
    /// The wait that the strategy has granted to the fetch. `None` while there is none.
    wait: watch::Sender<Option<GrantedWait>>,
}

#[derive(Debug, Default)]
struct Limits {
    waiting: Vec<Waiting>,
    /// How many have joined so far. The next one gets this number.
    joined: u64,
    /// How many had joined when the fetch last looked at the time.
    seen: u64,
    /// The fetch is over, and it has counted so many. One that joins later was not there when that was decided.
    counted: Option<u64>,
}

#[derive(Debug)]
struct Waiting {
    number: u64,
    limit: TimeLimit,
}

impl Waiters {
    pub(crate) fn new() -> Arc<Self> {
        Arc::new(Self {
            limits: Mutex::default(),
            has_left: Notify::new(),
            wait: watch::Sender::new(None),
        })
    }

    /// The request waits from now on, until the place is dropped.
    pub(crate) fn join(self: &Arc<Self>, limit: TimeLimit) -> WaitingPlace {
        let mut limits = self.limits();
        let number = limits.joined;
        // Nobody joins so often that the numbers run out.
        limits.joined = number.saturating_add(1);
        limits.waiting.push(Waiting { number, limit });
        WaitingPlace {
            waiters: Arc::clone(self),
            number,
            limit,
        }
    }

    /// The longest time that any of them has. `None` if one has no limit. If nobody has any time, that is the end: whoever joins from
    /// then on changes nothing.
    fn left_at(&self, now: Instant) -> Option<Duration> {
        let mut limits = self.limits();
        if limits.counted.is_some() {
            return Some(Duration::ZERO);
        }
        limits.seen = limits.joined;
        let mut longest = Duration::ZERO;
        for waiting in &limits.waiting {
            longest = longest.max(waiting.limit.left_at(now)?);
        }
        if longest.is_zero() {
            limits.counted = Some(limits.seen);
        }
        Some(longest)
    }

    /// It is decided how the fetch ends, by what it saw when it last looked at the time.
    fn are_done(&self) {
        let mut limits = self.limits();
        limits.counted = limits.counted.or(Some(limits.seen));
    }

    /// Comes back when the limits of all of them are over.
    async fn all_are_over(&self) {
        loop {
            // One that joins only makes it later, and then this looks again.
            match self.left_at(Instant::now()) {
                Some(Duration::ZERO) => return,
                Some(left) => tokio::select! {
                    () = time::sleep(left) => {}
                    () = self.has_left.notified() => {}
                },
                None => self.has_left.notified().await,
            }
        }
    }

    /// Nothing can panic while it is held, so it is never poisoned.
    fn limits(&self) -> MutexGuard<'_, Limits> {
        self.limits.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

/// One request among those that wait.
#[derive(Debug)]
pub(crate) struct WaitingPlace {
    waiters: Arc<Waiters>,
    number: u64,
    limit: TimeLimit,
}

impl WaitingPlace {
    /// Whether the end of the fetch is about this request too. If not, it has joined a fetch that was over already.
    pub(crate) fn was_counted(&self) -> bool {
        let counted = self.waiters.limits().counted;
        counted.is_none_or(|counted| self.number < counted)
    }

    /// Comes back once the fetch waits so long that the time of this request is over by the end of it. It counts also if the request
    /// has joined in the middle of the wait.
    pub(crate) async fn waits_too_long(&self) {
        let mut wait = self.waiters.wait.subscribe();
        // The sender lives as long as this place.
        let is_over_by = |wait| self.limit.is_over_by(wait);
        // One that has joined after the end can still find the last wait of that fetch here. It is none of its own.
        let too_long = wait.wait_for(|wait| wait.is_some_and(is_over_by) && self.was_counted());
        if too_long.await.is_err() {
            future::pending::<()>().await;
        }
    }
}

impl Drop for WaitingPlace {
    fn drop(&mut self) {
        self.waiters
            .limits()
            .waiting
            .retain(|waiting| waiting.number != self.number);
        self.waiters.has_left.notify_one();
    }
}

/// The time of a request while it runs.
#[derive(Debug, Clone)]
pub(super) struct RequestClock {
    began: Instant,
    limit: Whose,
}

#[derive(Debug, Clone)]
enum Whose {
    Own(TimeLimit),
    Waiters(Arc<Waiters>),
}

impl RequestClock {
    pub(super) fn with_own_limit(limit: Option<Duration>) -> Self {
        let limit = TimeLimit::starting_now(limit);
        Self {
            began: limit.began,
            limit: Whose::Own(limit),
        }
    }

    pub(super) fn with_that_of(waiters: Arc<Waiters>) -> Self {
        Self {
            began: Instant::now(),
            limit: Whose::Waiters(waiters),
        }
    }

    pub(super) fn now(&self) -> RequestTime {
        let now = Instant::now();
        RequestTime {
            elapsed: now.saturating_duration_since(self.began),
            left: match &self.limit {
                Whose::Own(limit) => limit.left_at(now),
                Whose::Waiters(waiters) => waiters.left_at(now),
            },
            // Nothing fetches a new token yet while the old one is still good.
            is_optional: false,
        }
    }

    /// The limit for what the request itself waits for. A fetch waits for nothing else.
    pub(super) fn limit(&self) -> TimeLimit {
        match &self.limit {
            Whose::Own(limit) => *limit,
            Whose::Waiters(_) => TimeLimit {
                began: self.began,
                limit: None,
            },
        }
    }

    /// Comes back when the limit is over, and never if there is none.
    pub(super) async fn limit_is_over(&self) {
        match &self.limit {
            Whose::Own(limit) => limit.is_over().await,
            Whose::Waiters(waiters) => waiters.all_are_over().await,
        }
    }

    /// The strategy has granted this wait. Those that wait for a token have to know.
    pub(super) fn begins_to_wait(&self, since: Instant, length: Duration) {
        self.tells(Some(GrantedWait { since, length }));
    }

    pub(super) fn waits_no_more(&self) {
        self.tells(None);
    }

    fn tells(&self, wait: Option<GrantedWait>) {
        if let Whose::Waiters(waiters) = &self.limit {
            waiters.wait.send_replace(wait);
        }
    }

    /// It is decided how the request ends. Those that wait for a token and join from now on have no part in it.
    pub(super) fn stops(&self) {
        if let Whose::Waiters(waiters) = &self.limit {
            waiters.are_done();
        }
    }
}
