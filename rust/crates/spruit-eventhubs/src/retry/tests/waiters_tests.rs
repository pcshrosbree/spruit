//! Several requests wait for one fetch of a token, each with its own limit (decision 0093, point 1).

use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::time::{self, Instant};

use super::run_tests::{Scripted, Way, paused_runtime};
use crate::retry::clock::{RequestClock, TimeLimit, Waiters, WaitingPlace};
use crate::retry::run::{Request, RequestError, RunningRequest, start_for};
use crate::retry::steps::EndReason;
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, StorageMemory, TryResult};

const SECOND: Duration = Duration::from_secs(1);

/// Grants these waits one after the other, and then none. Notes how much time is left at each question, and how each try ended.
#[derive(Debug)]
struct Noting {
    waits: Mutex<VecDeque<Duration>>,
    left: Mutex<Vec<Option<Duration>>>,
    left_after_the_wait: Mutex<Vec<Option<Duration>>>,
    heard: Mutex<Vec<TryResult>>,
}

impl Noting {
    fn granting(waits: &[Duration]) -> Arc<Self> {
        Arc::new(Self {
            waits: Mutex::new(waits.iter().copied().collect()),
            left: Mutex::default(),
            left_after_the_wait: Mutex::default(),
            heard: Mutex::default(),
        })
    }

    fn left(&self) -> Vec<Option<Duration>> {
        self.left.lock().unwrap().clone()
    }

    fn heard(&self) -> Vec<TryResult> {
        self.heard.lock().unwrap().clone()
    }
}

impl RetryStrategy for Noting {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        self.left.lock().unwrap().push(next.time_left);
        self.waits.lock().unwrap().pop_front()
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        let mut left = self.left_after_the_wait.lock().unwrap();
        left.push(next.time_left);
        true
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
    }
}

fn fetch(
    waiters: &Arc<Waiters>,
    strategy: &Arc<impl RetryStrategy + 'static>,
    tries: &[Way],
) -> RunningRequest<u32> {
    let request = Request {
        number: 1,
        kind: RequestKind::GetToken,
        limit: None,
    };
    let sender = Scripted::trying(tries);
    let hub = Arc::<StorageMemory>::default();
    start_for(waiters, request, Arc::clone(strategy) as _, hub, sender).unwrap()
}

/// A request with so many seconds left waits from now on.
fn joins(waiters: &Arc<Waiters>, seconds: Option<u64>) -> WaitingPlace {
    waiters.join(TimeLimit::starting_now(seconds.map(Duration::from_secs)))
}

fn reason<T: std::fmt::Debug>(outcome: Result<T, RequestError>) -> EndReason {
    match outcome {
        Err(RequestError::Ended { end, .. }) => end.reason,
        other => panic!("{other:?}"),
    }
}

/// Whether the wait of the fetch is too long for this request, by now.
async fn is_too_long_for(place: &WaitingPlace) -> bool {
    time::timeout(Duration::ZERO, place.waits_too_long())
        .await
        .is_ok()
}

#[test]
fn the_strategy_hears_the_longest_time_that_any_of_them_has_at_each_question() {
    let strategy = Noting::granting(&[Duration::ZERO, 10 * SECOND, 10 * SECOND]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let _short = joins(&waiters, Some(40));
        let long = joins(&waiters, Some(240));
        let mut fetch = fetch(&waiters, &strategy, &[Way::IsBusy, Way::IsBusy, Way::Works]);
        // In the middle of the first wait, the one with the most time leaves. The wait goes on for the other one.
        time::sleep(5 * SECOND).await;
        drop(long);
        let begun = Instant::now();
        fetch.outcome().await.unwrap();
        assert_eq!(begun.elapsed(), 15 * SECOND);
    });
    let seconds = |left: &Mutex<Vec<Option<Duration>>>| -> Vec<_> {
        let left = left.lock().unwrap();
        left.iter().map(|left| left.unwrap().as_secs()).collect()
    };
    assert_eq!(seconds(&strategy.left), [240, 240, 30]);
    assert_eq!(seconds(&strategy.left_after_the_wait), [240, 30, 20]);
}

#[test]
fn without_a_limit_for_one_of_them_there_is_none() {
    let strategy = Noting::granting(&[Duration::ZERO]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let _limited = joins(&waiters, Some(40));
        let unlimited = joins(&waiters, None);
        let mut fetch = fetch(&waiters, &strategy, &[Way::Hangs]);
        time::sleep(100 * SECOND).await;
        assert!(time::timeout(SECOND, fetch.outcome()).await.is_err());
        // The other one has had no time left for long.
        drop(unlimited);
        let outcome = time::timeout(SECOND, fetch.outcome()).await.unwrap();
        assert_eq!(reason(outcome), EndReason::TimeIsUp);
    });
    assert_eq!(strategy.left(), [None]);
}

#[test]
fn the_fetch_ends_with_the_longest_limit_of_those_that_are_left() {
    let strategy = Noting::granting(&[Duration::ZERO]);
    paused_runtime().block_on(async {
        let begun = Instant::now();
        let waiters = Waiters::new();
        let _short = joins(&waiters, Some(40));
        let long = joins(&waiters, Some(240));
        let mut fetch = fetch(&waiters, &strategy, &[Way::Hangs]);
        time::sleep(5 * SECOND).await;
        drop(long);
        assert_eq!(reason(fetch.outcome().await), EndReason::TimeIsUp);
        assert_eq!(begun.elapsed(), 40 * SECOND);
    });
    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
}

#[test]
fn one_that_joins_gives_the_fetch_its_time() {
    let strategy = Noting::granting(&[Duration::ZERO]);
    paused_runtime().block_on(async {
        let begun = Instant::now();
        let waiters = Waiters::new();
        let _first = joins(&waiters, Some(40));
        let mut fetch = fetch(&waiters, &strategy, &[Way::Hangs]);
        time::sleep(30 * SECOND).await;
        let _second = joins(&waiters, Some(40));
        assert_eq!(reason(fetch.outcome().await), EndReason::TimeIsUp);
        assert_eq!(begun.elapsed(), 70 * SECOND);
    });
}

#[test]
fn a_wait_is_too_long_only_for_whom_it_does_not_fit() {
    let strategy = Noting::granting(&[2 * SECOND, 10 * SECOND]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        // The second wait begins two seconds later. By its end, the first one has no time left, and the second one a second.
        let just_not = joins(&waiters, Some(12));
        let just = joins(&waiters, Some(13));
        let no_limit = joins(&waiters, None);
        let mut fetch = fetch(&waiters, &strategy, &[Way::IsBusy, Way::Works]);
        assert!(!is_too_long_for(&just_not).await);
        just_not.waits_too_long().await;
        assert!(!is_too_long_for(&just).await);
        assert!(!is_too_long_for(&no_limit).await);
        // For one that joins, the rest of the wait counts.
        time::sleep(4 * SECOND).await;
        assert!(is_too_long_for(&joins(&waiters, Some(6))).await);
        assert!(!is_too_long_for(&joins(&waiters, Some(7))).await);
        fetch.outcome().await.unwrap();
        // Nothing is waited for any more.
        assert!(!is_too_long_for(&joins(&waiters, Some(0))).await);
    });
}

#[test]
fn a_wait_that_fits_nobody_ends_the_fetch() {
    let strategy = Noting::granting(&[Duration::ZERO, 10 * SECOND]);
    paused_runtime().block_on(async {
        let begun = Instant::now();
        let waiters = Waiters::new();
        let _places = [joins(&waiters, Some(9)), joins(&waiters, Some(10))];
        let mut fetch = fetch(&waiters, &strategy, &[Way::IsBusy]);
        assert_eq!(reason(fetch.outcome().await), EndReason::WaitTooLong);
        assert_eq!(begun.elapsed(), Duration::ZERO);
    });
}

/// The wait ends later than the clock can count, and only who has no limit can wait so long.
#[test]
fn a_wait_without_an_end_is_too_long_for_everybody_with_a_limit() {
    let strategy = Noting::granting(&[Duration::ZERO, Duration::MAX]);
    paused_runtime().block_on(async {
        let begun = Instant::now();
        let waiters = Waiters::new();
        let no_limit = joins(&waiters, None);
        let limited = joins(&waiters, Some(5));
        let _fetch = fetch(&waiters, &strategy, &[Way::IsBusy]);
        limited.waits_too_long().await;
        assert!(is_too_long_for(&joins(&waiters, Some(5))).await);
        assert!(!is_too_long_for(&no_limit).await);
        assert_eq!(begun.elapsed(), Duration::ZERO);
    });
}

/// Both are longer than the clock can count, and still one of them is longer.
#[test]
fn a_wait_without_an_end_can_fit_a_longer_limit() {
    let strategy = Noting::granting(&[Duration::ZERO, Duration::MAX - 10 * SECOND]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let longer = waiters.join(TimeLimit::starting_now(Some(Duration::MAX)));
        let shorter = Duration::MAX - 11 * SECOND;
        let shorter = waiters.join(TimeLimit::starting_now(Some(shorter)));
        let _fetch = fetch(&waiters, &strategy, &[Way::IsBusy]);
        shorter.waits_too_long().await;
        assert!(!is_too_long_for(&longer).await);
    });
}

/// It has joined at the very time at which the fetch ended, and the end was not about it.
#[test]
fn only_who_was_there_is_counted() {
    let strategy = Noting::granting(&[Duration::ZERO, 10 * SECOND]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let first = joins(&waiters, Some(5));
        let mut fetch = fetch(&waiters, &strategy, &[Way::IsBusy]);
        assert_eq!(reason(fetch.outcome().await), EndReason::WaitTooLong);
        let late = joins(&waiters, Some(240));
        assert!(first.was_counted());
        assert!(!late.was_counted());
    });
}

/// Lets each try go out. When it hears of the end, another request joins.
#[derive(Debug)]
struct JoinedAtTheEnd {
    /// Before the first try, and after it.
    waits: [Duration; 2],
    waiters: Arc<Waiters>,
    late: Mutex<Option<WaitingPlace>>,
}

impl RetryStrategy for JoinedAtTheEnd {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        Some(self.waits[usize::from(next.failed_tries > 0)])
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        if result == TryResult::Abandoned {
            *self.late.lock().unwrap() = Some(joins(&self.waiters, Some(240)));
        }
    }
}

/// The time is over, or a wait is too long for all, and the strategy still has to hear of it. One that joins then has its time, but the
/// end was decided without it.
#[test]
fn who_joins_while_the_strategy_hears_of_the_end_is_not_counted() {
    for (way, expected) in [
        (Way::Hangs, EndReason::TimeIsUp),
        (Way::IsBusy, EndReason::WaitTooLong),
    ] {
        paused_runtime().block_on(async {
            let waiters = Waiters::new();
            let first = joins(&waiters, Some(40));
            let strategy = Arc::new(JoinedAtTheEnd {
                waits: [Duration::ZERO, 50 * SECOND],
                waiters: Arc::clone(&waiters),
                late: Mutex::default(),
            });
            let mut fetch = fetch(&waiters, &strategy, &[way]);
            assert_eq!(reason(fetch.outcome().await), expected);
            assert!(first.was_counted());
            let late = strategy.late.lock().unwrap().take().unwrap();
            assert!(!late.was_counted());
        });
    }
}

/// The end of the fetch is decided, and its last wait still stands there for a moment.
#[test]
fn the_last_wait_of_a_fetch_is_not_about_one_that_joins_after_the_end() {
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let clock = RequestClock::with_that_of(Arc::clone(&waiters));
        let first = joins(&waiters, Some(0));
        clock.begins_to_wait(Instant::now(), 30 * SECOND);
        assert_eq!(clock.now().left, Some(Duration::ZERO));
        let late = joins(&waiters, Some(5));
        assert!(is_too_long_for(&first).await);
        assert!(!is_too_long_for(&late).await);
    });
}

/// The second try is under way. One that joins at its very last moment ends by its limit, and not by the wait before that try.
#[test]
fn a_wait_that_is_over_is_about_nobody() {
    let strategy = Noting::granting(&[Duration::ZERO, 10 * SECOND]);
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let _first = joins(&waiters, Some(60));
        let _fetch = fetch(&waiters, &strategy, &[Way::IsBusy, Way::Hangs]);
        time::sleep(5 * SECOND).await;
        assert!(is_too_long_for(&joins(&waiters, Some(0))).await);
        time::sleep(10 * SECOND).await;
        assert!(!is_too_long_for(&joins(&waiters, Some(0))).await);
    });
}

/// The fetch looks at the time more than once before it acts on it. One that joins in between must not make it go on: it would not be
/// counted.
#[test]
fn each_later_look_at_the_time_agrees_that_nobody_has_any() {
    paused_runtime().block_on(async {
        let waiters = Waiters::new();
        let clock = RequestClock::with_that_of(Arc::clone(&waiters));
        let _first = joins(&waiters, Some(0));
        assert_eq!(clock.now().left, Some(Duration::ZERO));
        let _late = joins(&waiters, Some(240));
        assert_eq!(clock.now().left, Some(Duration::ZERO));
    });
}
