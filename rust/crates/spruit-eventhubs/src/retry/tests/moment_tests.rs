//! What counts if two things are there at once, and what holds at the edges: work that never rests, times without a measure, and
//! panics that bring another.

use std::future::{self, Future};
use std::panic;
use std::pin::pin;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{Receiver, sync_channel};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::runtime::Builder;
use tokio::sync::{Notify, oneshot};
use tokio::task;
use tokio::time::{self, Instant};

use super::run_tests::{BUSY, Listening, MINUTE, Scripted, Way, begin, paused_runtime};
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{NotReady, Request, RequestError, Sender, SharedPanic, caught, start};
use crate::retry::silence::{Hearing, Silence};
use crate::retry::steps::{EndReason, TryFailure, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, TryResult};

/// So long nothing may come from storage.
const SILENCE: Duration = Duration::from_secs(30);
const SECOND: Duration = Duration::from_secs(1);
/// Longer than the longest sleep of tokio's.
const FORTY_YEARS: Duration = Duration::from_secs(40 * 365 * 24 * 60 * 60);
/// So often others run before a test gives up.
const OFTEN: usize = 1_000;

/// Where a request waits for the test's signal.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Place {
    Prepare,
    Renew,
    Send,
}

struct Gated {
    place: Place,
    gate: Option<oneshot::Receiver<()>>,
    outcome: Result<(), TryFailure>,
}

impl Gated {
    async fn pass(&mut self, place: Place) {
        if place == self.place
            && let Some(gate) = self.gate.take()
        {
            gate.await.unwrap();
        }
    }
}

impl Sender for Gated {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        self.pass(Place::Prepare).await;
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        self.pass(Place::Renew).await;
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        self.pass(Place::Send).await;
        self.outcome
    }
}

fn request(kind: RequestKind, limit: Option<Duration>) -> Request {
    Request {
        number: 1,
        kind,
        limit,
    }
}

/// The program drops the request, and what the request waits for is there too, before the task runs again. Gives how many questions the
/// strategy got, and what it heard.
fn cancelled_as_it_passes(
    place: Place,
    outcome: Result<(), TryFailure>,
) -> (usize, Vec<TryResult>) {
    let strategy = Arc::new(Listening::default());
    paused_runtime().block_on(async {
        let (signal, gate) = oneshot::channel();
        let sender = Gated {
            place,
            gate: Some(gate),
            outcome,
        };
        let request = request(RequestKind::ReadFile, None);
        let running = start(
            request,
            Shared::of(Arc::clone(&strategy) as _),
            Arc::default(),
            sender,
        )
        .unwrap();
        // Then the request waits at its place.
        time::sleep(SECOND).await;
        signal.send(()).unwrap();
        drop(running);
        time::sleep(SECOND).await;
    });
    (strategy.questions.load(Ordering::Relaxed), strategy.heard())
}

#[test]
fn a_cancellation_goes_before_the_room_that_is_there() {
    assert_eq!(cancelled_as_it_passes(Place::Prepare, Ok(())), (0, vec![]));
}

#[test]
fn a_cancellation_goes_before_a_wait_that_is_over() {
    let asked_for_the_wait_alone = (1, vec![TryResult::Abandoned]);

    assert_eq!(
        cancelled_as_it_passes(Place::Renew, Ok(())),
        asked_for_the_wait_alone
    );
}

#[test]
fn an_answer_that_is_there_goes_before_a_cancellation() {
    assert_eq!(
        cancelled_as_it_passes(Place::Send, Ok(())),
        (2, vec![TryResult::Answered])
    );
}

#[test]
fn a_failure_that_is_there_goes_before_a_cancellation() {
    assert_eq!(
        cancelled_as_it_passes(Place::Send, Err(BUSY)),
        (2, vec![TryResult::Failed])
    );
}

/// The results that the strategy hears within 31 seconds of a try that goes so, with this limit.
fn heard_of(way: Way, limit: Option<Duration>) -> Vec<TryResult> {
    let strategy = Arc::new(Listening::default());
    paused_runtime().block_on(async {
        let sender = Scripted::trying(&[way, Way::Hangs]);
        let running = begin(Arc::clone(&strategy) as _, limit, sender).unwrap();
        time::sleep(SILENCE + SECOND).await;
        let heard = strategy.heard();
        drop(running);
        heard
    })
}

#[test]
fn an_answer_at_the_moment_of_the_limit_counts() {
    let limit = Duration::from_secs(20);

    assert_eq!(
        heard_of(Way::Takes(limit), Some(limit)),
        [TryResult::Answered]
    );
}

#[test]
fn an_answer_after_thirty_silent_seconds_does_not_count() {
    assert_eq!(heard_of(Way::Takes(SILENCE), None), [TryResult::Failed]);
}

/// Its try fails after so much time, for this reason.
struct FailsAfter(Duration, RetryFailure);

impl Sender for FailsAfter {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        time::sleep(self.0).await;
        Err(TryFailure {
            why: self.1,
            http_status: None,
            requested_wait: None,
        })
    }
}

#[test]
fn a_failure_to_connect_counts_only_before_thirty_silent_seconds() {
    let in_time = SILENCE.checked_sub(Duration::from_millis(1)).unwrap();
    for why in [
        RetryFailure::NoConnection,
        RetryFailure::HostNotFound,
        RetryFailure::BrokenOff,
    ] {
        for (after, expected) in [(in_time, why), (SILENCE, RetryFailure::NoAnswer)] {
            // Long enough for one try, and for no second one.
            let limit = Some(SILENCE + SECOND);
            let request = request(RequestKind::ListFiles, limit);
            let strategy = Arc::new(Listening::default());
            let outcome = paused_runtime().block_on(async {
                start(
                    request,
                    Shared::of(strategy),
                    Arc::default(),
                    FailsAfter(after, why),
                )
                .unwrap()
                .outcome()
                .await
            });
            let Err(RequestError::Ended { end, .. }) = outcome else {
                panic!("{outcome:?}");
            };
            assert_eq!(end.last_failure, Some(expected), "{why:?} after {after:?}");
        }
    }
}

#[test]
fn an_answer_just_before_thirty_silent_seconds_counts() {
    let in_time = SILENCE.checked_sub(Duration::from_millis(1)).unwrap();

    assert_eq!(heard_of(Way::Takes(in_time), None), [TryResult::Answered]);
}

#[test]
fn a_status_after_thirty_silent_seconds_does_not_count_either() {
    let last_failure_of = |way| {
        paused_runtime().block_on(async {
            let sender = Scripted::trying(&[way, Way::Hangs]);
            let limit = Some(SILENCE + SECOND);
            let strategy = Arc::new(Listening::default());
            let mut running = begin(strategy, limit, sender).unwrap();
            match running.outcome().await {
                Err(RequestError::Ended { end, .. }) => end.last_failure,
                other => panic!("{other:?}"),
            }
        })
    };

    let in_time = SILENCE.checked_sub(SECOND).unwrap();
    assert_eq!(
        last_failure_of(Way::IsBusyAfter(in_time)),
        Some(RetryFailure::Busy)
    );
    assert_eq!(
        last_failure_of(Way::IsBusyAfter(SILENCE)),
        Some(RetryFailure::NoAnswer)
    );
}

#[test]
fn the_limit_goes_before_a_silence_that_is_too_long_at_the_same_moment() {
    assert_eq!(heard_of(Way::Hangs, Some(SILENCE)), [TryResult::Abandoned]);
}

#[test]
fn the_limit_goes_before_an_answer_after_thirty_silent_seconds_at_the_same_moment() {
    for way in [Way::Takes(SILENCE), Way::IsBusyAfter(SILENCE)] {
        assert_eq!(heard_of(way, Some(SILENCE)), [TryResult::Abandoned]);
    }
}

#[test]
fn a_request_that_is_dropped_before_it_begins_prepares_nothing() {
    let has_begun = Arc::new(AtomicBool::new(false));
    paused_runtime().block_on(async {
        let sender = Preparing(Arc::clone(&has_begun));
        let request = request(RequestKind::ReadFile, None);
        let running = start(
            request,
            Shared::of(Arc::new(Listening::default())),
            Arc::default(),
            sender,
        );
        // Its task has not run yet.
        drop(running.unwrap());
        time::sleep(SECOND).await;
    });

    assert!(!has_begun.load(Ordering::Relaxed));
}

/// Notes that the preparation has begun.
struct Preparing(Arc<AtomicBool>);

impl Sender for Preparing {
    type Answer = ();

    // It begins with the call, and not only when somebody polls the future.
    fn prepare(&mut self, _limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send {
        self.0.store(true, Ordering::Relaxed);
        future::ready(Ok(()))
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        Ok(())
    }
}

/// A new token is needed after the wait, and none comes, after this time.
struct NoNewToken {
    after: Duration,
    renewals: Arc<AtomicUsize>,
}

impl Sender for NoNewToken {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        self.renewals.fetch_add(1, Ordering::Relaxed);
        time::sleep(self.after).await;
        Err(NotReady::NoToken(WhyNoToken::Failed))
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        Ok(())
    }
}

#[test]
fn a_renewal_that_brings_no_token_goes_before_the_limit_at_the_same_moment() {
    let reason_with = |limit| {
        paused_runtime().block_on(async {
            let sender = NoNewToken {
                after: 5 * SECOND,
                renewals: Arc::default(),
            };
            let strategy = Arc::new(Listening::granting(5 * SECOND));
            let request = request(RequestKind::ReadFile, Some(limit));
            let mut running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
            match running.outcome().await {
                Err(RequestError::Ended { end, .. }) => end.reason,
                other => panic!("{other:?}"),
            }
        })
    };

    assert_eq!(reason_with(9 * SECOND), EndReason::TimeIsUp);
    assert_eq!(
        reason_with(10 * SECOND),
        EndReason::NoToken(WhyNoToken::Failed)
    );
}

#[test]
fn no_token_is_fetched_after_a_wait_that_ends_with_a_cancellation() {
    let renewals = Arc::new(AtomicUsize::new(0));
    paused_runtime().block_on(async {
        let sender = NoNewToken {
            after: SECOND,
            renewals: Arc::clone(&renewals),
        };
        let strategy = Arc::new(Listening::granting(5 * SECOND));
        let request = request(RequestKind::ReadFile, None);
        let running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
        // Both timers fire in one turn. A runtime of the current thread then polls what it blocks on before any task, so the task sees
        // the end of its wait and the cancellation at once.
        time::sleep(5 * SECOND).await;
        drop(running);
        time::sleep(SECOND).await;
    });

    assert_eq!(renewals.load(Ordering::Relaxed), 0);
}

/// A sender that always has more to do, as if storage sent single bytes without an end and faster than they can be read.
struct Busy {
    has_begun: Arc<AtomicBool>,
}

impl Sender for Busy {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        self.has_begun.store(true, Ordering::Relaxed);
        loop {
            // It gives way only when it has used up all that tokio lets a task do at once.
            task::consume_budget().await;
        }
    }
}

/// The first result that the strategy hears of a try that never rests. The clock is at `at` then, or the program has cancelled.
fn first_heard_of_busy(limit: Option<Duration>, at: Option<Duration>) -> Option<TryResult> {
    let strategy = Arc::new(Listening::default());
    paused_runtime().block_on(async {
        let request = request(RequestKind::ReadFile, limit);
        let has_begun = Arc::new(AtomicBool::new(false));
        let busy = Busy {
            has_begun: Arc::clone(&has_begun),
        };
        let running = start(
            request,
            Shared::of(Arc::clone(&strategy) as _),
            Arc::default(),
            busy,
        )
        .unwrap();
        for _ in 0..OFTEN {
            if has_begun.load(Ordering::Relaxed) {
                break;
            }
            task::yield_now().await;
        }
        assert!(has_begun.load(Ordering::Relaxed));
        let running = match at {
            Some(at) => {
                time::advance(at).await;
                Some(running)
            }
            None => {
                drop(running);
                None
            }
        };
        for _ in 0..OFTEN {
            if !strategy.heard().is_empty() {
                break;
            }
            task::yield_now().await;
        }
        drop(running);
        strategy.heard().first().copied()
    })
}

#[test]
fn a_cancellation_ends_a_try_that_never_rests() {
    assert_eq!(first_heard_of_busy(None, None), Some(TryResult::Abandoned));
}

#[test]
fn the_limit_ends_a_try_that_never_rests() {
    assert_eq!(
        first_heard_of_busy(Some(SECOND), Some(SECOND)),
        Some(TryResult::Abandoned)
    );
}

#[test]
fn the_silence_ends_a_try_that_never_rests() {
    assert_eq!(
        first_heard_of_busy(None, Some(SILENCE)),
        Some(TryResult::Failed)
    );
}

/// Each try fails at once, up to a number that no test should reach.
struct FailsAtOnce {
    tries: Arc<AtomicUsize>,
}

impl Sender for FailsAtOnce {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        if self.tries.fetch_add(1, Ordering::Relaxed) >= OFTEN {
            // So that a fault fails the test and does not hold it.
            future::pending::<()>().await;
        }
        Err(TryFailure {
            why: RetryFailure::NoConnection,
            http_status: None,
            requested_wait: None,
        })
    }
}

#[test]
fn tries_that_fail_at_once_without_a_wait_let_other_tasks_run() {
    let tries = Arc::new(AtomicUsize::new(0));
    paused_runtime().block_on(async {
        let sender = FailsAtOnce {
            tries: Arc::clone(&tries),
        };
        let request = request(RequestKind::ReadFile, None);
        let running = start(
            request,
            Shared::of(Arc::new(Listening::default())),
            Arc::default(),
            sender,
        );
        for _ in 0..OFTEN {
            task::yield_now().await;
            if tries.load(Ordering::Relaxed) > 0 {
                break;
            }
        }

        let so_far = tries.load(Ordering::Relaxed);
        assert!((1..OFTEN).contains(&so_far), "{so_far}");
        drop(running.unwrap());
    });
}

/// How long the silence lasts in all, if this happens after so much time and nobody has looked at it until then.
async fn silence_with(after: Duration, happens: impl FnOnce(&Hearing)) -> Duration {
    let began = Instant::now();
    let silence = Silence::of(RequestKind::ReadFile);
    time::sleep(after).await;
    happens(&silence.hearing());
    silence.is_too_long().await;
    began.elapsed()
}

#[test]
fn the_silence_counts_from_the_last_byte_and_not_from_the_last_look() {
    paused_runtime().block_on(async {
        assert_eq!(silence_with(10 * SECOND, |_| {}).await, SILENCE);
    });
}

#[test]
fn what_comes_after_a_silence_that_was_too_long_changes_nothing() {
    paused_runtime().block_on(async {
        let late = SILENCE + SECOND;
        assert_eq!(silence_with(late, Hearing::begins_anew).await, late);
        assert_eq!(silence_with(late, Hearing::stands_still).await, late);
    });
}

#[test]
fn the_time_stands_still_as_long_as_a_token_is_fetched() {
    paused_runtime().block_on(async {
        let began = Instant::now();
        let silence = Silence::of(RequestKind::ReadFile);
        silence.hearing().stands_still();
        let mut too_long = pin!(silence.is_too_long());
        // In the middle between two looks.
        assert!(time::timeout(100 * SECOND, &mut too_long).await.is_err());
        silence.hearing().begins_anew();

        too_long.await;

        assert_eq!(began.elapsed(), 100 * SECOND + SILENCE);
    });
}

#[test]
fn a_byte_just_in_time_counts_although_the_old_time_is_over_at_the_next_look() {
    paused_runtime().block_on(async {
        let began = Instant::now();
        let silence = Silence::of(RequestKind::ReadFile);
        let hearing = silence.hearing();
        let byte_at = SILENCE.checked_sub(SECOND).unwrap();
        let mut too_long = pin!(silence.is_too_long());
        assert!(time::timeout(byte_at, &mut too_long).await.is_err());
        hearing.begins_anew();
        // Nobody looks before the first 30 seconds are over.
        time::sleep(SECOND).await;

        too_long.await;

        assert_eq!(began.elapsed(), byte_at + SILENCE);
    });
}

#[test]
fn a_wait_and_a_limit_can_be_longer_than_a_sleep_of_tokio() {
    let waiting = Arc::new(Listening::granting(Duration::MAX));
    let trying = Arc::new(Listening::default());

    paused_runtime().block_on(async {
        let long_wait = start(
            request(RequestKind::GetToken, None),
            Shared::of(Arc::clone(&waiting) as _),
            Arc::default(),
            Scripted::trying(&[Way::Hangs]),
        )
        .unwrap();
        let long_limit = start(
            request(RequestKind::GetToken, Some(Duration::MAX)),
            Shared::of(Arc::clone(&trying) as _),
            Arc::default(),
            Scripted::trying(&[Way::Hangs]),
        )
        .unwrap();
        time::sleep(SECOND).await;
        // The second request waits for its try then.
        assert_eq!(trying.questions.load(Ordering::Relaxed), 2);
        time::sleep(FORTY_YEARS).await;
        // The clock can jump over both at once. So the requests get their turn first.
        time::sleep(SECOND).await;

        assert_eq!(waiting.questions.load(Ordering::Relaxed), 1);
        assert_eq!(waiting.heard(), []);
        assert_eq!(trying.heard(), []);
        drop((long_wait, long_limit));
    });
}

/// A panic with this brings another when it is dropped.
struct PanicsWhenDropped;

impl Drop for PanicsWhenDropped {
    fn drop(&mut self) {
        panic::resume_unwind(Box::new("dropped"));
    }
}

/// Panics when it is asked whether a try may go out, if it is told to, and always when it hears how one ended.
#[derive(Default)]
struct Panicking {
    in_may_send: bool,
    heard: AtomicUsize,
}

impl RetryStrategy for Panicking {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        if self.in_may_send {
            panic::resume_unwind(Box::new("first"));
        }
        true
    }

    fn ended(&self, _what: &RetryContext, _result: TryResult) {
        self.heard.fetch_add(1, Ordering::Relaxed);
        panic::resume_unwind(Box::new(PanicsWhenDropped));
    }
}

fn outcome_with(strategy: &Arc<Panicking>, way: Way) -> Result<u32, RequestError> {
    paused_runtime().block_on(async {
        let sender = Scripted::trying(&[way]);
        let mut running = begin(Arc::clone(strategy) as _, Some(MINUTE), sender).unwrap();
        running.outcome().await
    })
}

#[test]
fn a_second_panic_that_brings_a_third_leaves_the_first_and_one_ended() {
    let strategy = Arc::new(Panicking {
        in_may_send: true,
        ..Panicking::default()
    });

    let outcome = outcome_with(&strategy, Way::Works);

    let Err(RequestError::StrategyPanicked(panic)) = outcome else {
        panic!("{outcome:?}");
    };
    let payload = panic.into_inner().unwrap();
    assert_eq!(payload.downcast_ref::<&str>(), Some(&"first"));
    assert_eq!(strategy.heard.load(Ordering::Relaxed), 1);
}

/// The first panic reaches the program although the second one, in `ended`, blocks its thread as it is dropped.
#[test]
fn a_second_panic_that_blocks_as_it_goes_does_not_hold_up_the_first() {
    struct BlocksWhenDropped(Receiver<()>);

    impl Drop for BlocksWhenDropped {
        fn drop(&mut self) {
            // If the test has failed meanwhile, it ends by itself.
            let (Ok(()) | Err(_)) = self.0.recv_timeout(MINUTE);
        }
    }

    struct PanicsTwice(Mutex<Option<Receiver<()>>>);

    impl RetryStrategy for PanicsTwice {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, _next: &RetryContext) -> bool {
            panic::resume_unwind(Box::new("first"));
        }

        fn ended(&self, _what: &RetryContext, _result: TryResult) {
            let goes_on = self.0.lock().unwrap().take().unwrap();
            panic::resume_unwind(Box::new(BlocksWhenDropped(goes_on)));
        }
    }

    let (lets_go, goes_on) = sync_channel(1);
    let strategy = Arc::new(PanicsTwice(Mutex::new(Some(goes_on))));
    let mut builder = Builder::new_multi_thread();
    let runtime = builder.worker_threads(2).enable_time().build().unwrap();
    let outcome = runtime.block_on(async {
        let sender = Scripted::trying(&[Way::Works]);
        let mut running = begin(strategy, None, sender).unwrap();
        time::timeout(MINUTE / 3, running.outcome()).await
    });
    lets_go.send(()).unwrap();
    let Ok(Err(RequestError::StrategyPanicked(panic))) = outcome else {
        panic!("{outcome:?}");
    };
    let payload = panic.into_inner().unwrap();
    assert_eq!(payload.downcast_ref::<&str>(), Some(&"first"));
}

#[test]
fn a_panic_that_nobody_takes_does_no_harm_when_the_request_is_dropped() {
    struct PanicsAtOnce;
    impl RetryStrategy for PanicsAtOnce {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            panic::resume_unwind(Box::new(PanicsWhenDropped));
        }
    }

    paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Works]);
        let running = begin(Arc::new(PanicsAtOnce), None, sender).unwrap();
        // The outcome is there then, and nobody has taken it.
        time::sleep(SECOND).await;
        drop(running);
    });
}

#[test]
fn a_panic_that_brings_another_does_not_hide_why_the_request_ended() {
    let strategy = Arc::new(Panicking::default());

    // The limit ends the try, and then `ended` panics.
    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Hangs]);
        let mut running = begin(Arc::clone(&strategy) as _, Some(SECOND), sender).unwrap();
        running.outcome().await
    });

    assert!(
        matches!(outcome, Err(RequestError::Ended { end, .. }) if end.reason == EndReason::TimeIsUp),
        "{outcome:?}"
    );
}

#[test]
fn a_panic_that_brings_another_does_not_end_the_process_after_one_of_the_sender() {
    let strategy = Arc::new(Panicking::default());

    let outcome = outcome_with(&strategy, Way::Panics);

    assert!(matches!(outcome, Err(RequestError::SpruitIsAtFault)));
    assert_eq!(strategy.heard.load(Ordering::Relaxed), 1);
}

/// It never answers, so that only what is around it can end the request.
#[test]
fn a_request_for_a_token_has_no_silence() {
    let strategy = Arc::new(Listening::default());

    paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Hangs]);
        let request = request(RequestKind::GetToken, None);
        let running = start(
            request,
            Shared::of(Arc::clone(&strategy) as _),
            Arc::default(),
            sender,
        )
        .unwrap();
        time::sleep(MINUTE).await;

        assert_eq!(strategy.questions.load(Ordering::Relaxed), 2);
        assert_eq!(strategy.heard(), []);
        drop(running);
    });
}

/// The strategy has panicked when it was asked about the token, and the request hears of it at the end of its limit.
struct PanicAboutTheToken(SharedPanic);

impl Sender for PanicAboutTheToken {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        time::sleep(5 * SECOND).await;
        Err(NotReady::StrategyPanicked(self.0.clone()))
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        Ok(())
    }
}

#[test]
fn a_panic_about_the_token_goes_before_the_limit_at_the_same_moment() {
    paused_runtime().block_on(async {
        let panic = caught(|| panic::resume_unwind(Box::new("of the strategy"))).unwrap_err();
        let sender = PanicAboutTheToken(SharedPanic::of(panic));
        let request = request(RequestKind::ReadFile, Some(5 * SECOND));
        let strategy = Arc::new(Listening::default());
        let mut running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
        let outcome = running.outcome().await;
        let is_the_panic = matches!(outcome, Err(RequestError::StrategyPanicked(_)));
        assert!(is_the_panic, "{outcome:?}");
    });
}

/// It hears at the end of its limit that no token has come.
struct NoTokenAtTheLimit(WhyNoToken);

impl Sender for NoTokenAtTheLimit {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        time::sleep(5 * SECOND).await;
        Err(NotReady::NoToken(self.0))
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        Ok(())
    }
}

#[test]
fn that_no_token_comes_goes_before_the_limit_at_the_same_moment() {
    let ends = |why| {
        paused_runtime().block_on(async {
            let request = request(RequestKind::ReadFile, Some(5 * SECOND));
            let strategy = Arc::new(Listening::default());
            let sender = NoTokenAtTheLimit(why);
            let mut running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
            match running.outcome().await {
                Err(RequestError::Ended { end, .. }) => end.reason,
                other => panic!("{other:?}"),
            }
        })
    };
    for why in [WhyNoToken::Refused, WhyNoToken::GivenUp, WhyNoToken::Failed] {
        assert_eq!(ends(why), EndReason::NoToken(why));
    }
    // A mistake of Spruit's own doesn't (decision 0133, point 3).
    assert_eq!(ends(WhyNoToken::SpruitIsAtFault), EndReason::TimeIsUp);
}

/// Both have waited for the token. The program drops the first one before it hears how that ended.
#[test]
fn a_panic_that_one_program_never_hears_of_goes_to_the_other() {
    paused_runtime().block_on(async {
        let panic = caught(|| panic::resume_unwind(Box::new("of the strategy"))).unwrap_err();
        let panic = SharedPanic::of(panic);
        let start = || {
            let sender = PanicAboutTheToken(panic.clone());
            let request = request(RequestKind::ReadFile, None);
            start(
                request,
                Shared::of(Arc::new(Listening::default())),
                Arc::default(),
                sender,
            )
            .unwrap()
        };
        let [first, mut second, mut third] = [start(), start(), start()];
        // The tasks of all three have ended by then.
        time::sleep(6 * SECOND).await;
        drop(first);
        let outcome = second.outcome().await;
        let is_the_panic = matches!(outcome, Err(RequestError::StrategyPanicked(_)));
        assert!(is_the_panic, "{outcome:?}");
        let Err(RequestError::Ended { end, .. }) = third.outcome().await else {
            panic!("another panic, or an answer");
        };
        let reason = EndReason::NoToken(WhyNoToken::StrategyPanicked);
        assert_eq!((end.reason, end.tries), (reason, 0));
    });
}

/// Wakes another task of the program's as the last thing before the strategy is called.
struct Wakes {
    other: Arc<Notify>,
    in_prepare: bool,
}

impl Sender for Wakes {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        if self.in_prepare {
            self.other.notify_one();
        }
        Ok(())
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        if !self.in_prepare {
            self.other.notify_one();
        }
        Ok(())
    }
}

/// The request wakes another task, such as the one that fetches a token for others, and then its strategy blocks the thread. The other thread is free, so the
/// other task goes on.
#[test]
fn a_task_that_a_request_has_woken_goes_on_while_the_strategy_blocks() {
    struct Blocks {
        in_wait_before: bool,
        goes_on: Mutex<Receiver<()>>,
    }

    impl Blocks {
        fn blocks(&self) {
            // If the test has failed meanwhile, it ends by itself.
            let goes_on = self.goes_on.lock().unwrap();
            let (Ok(()) | Err(_)) = goes_on.recv_timeout(MINUTE);
        }
    }

    impl RetryStrategy for Blocks {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            if self.in_wait_before {
                self.blocks();
            }
            Some(Duration::ZERO)
        }

        fn ended(&self, _what: &RetryContext, _result: TryResult) {
            if !self.in_wait_before {
                self.blocks();
            }
        }
    }

    for in_wait_before in [true, false] {
        let mut builder = Builder::new_multi_thread();
        let runtime = builder.worker_threads(2).enable_time().build().unwrap();
        let other = Arc::<Notify>::default();
        let waits = runtime.spawn({
            let other = Arc::clone(&other);
            async move { other.notified().await }
        });
        let (lets_go, goes_on) = sync_channel(1);
        let strategy = Arc::new(Blocks {
            in_wait_before,
            goes_on: Mutex::new(goes_on),
        });
        let goes_on = runtime.block_on(async {
            // The other task sleeps by then.
            time::sleep(SECOND / 5).await;
            let request = request(RequestKind::ReadFile, None);
            let sender = Wakes {
                other,
                in_prepare: in_wait_before,
            };
            let running = start(request, Shared::of(strategy), Arc::default(), sender).unwrap();
            let goes_on = time::timeout(MINUTE / 3, waits).await;
            lets_go.send(()).unwrap();
            drop(running);
            goes_on
        });
        assert!(goes_on.is_ok(), "in `wait_before`: {in_wait_before}");
    }
}
