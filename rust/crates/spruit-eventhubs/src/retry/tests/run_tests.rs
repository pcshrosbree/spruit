//! What the shared cases do not show of the task that runs a request: that it needs no one who polls it, and what holds if it is dropped
//! in the middle.

use std::collections::VecDeque;
use std::future::{self, Future};
use std::panic;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::runtime::{Builder, Runtime};
use tokio::time;

use crate::retry::backoff::Backoff;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{
    NoRuntime, NotReady, Request, RequestError, RunningRequest, Sender, SharedPanic,
    breaks_after_a_panic, caught, start,
};
use crate::retry::silence::Hearing;
use crate::retry::steps::{EndReason, TryFailure, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};

pub(super) const MINUTE: Duration = Duration::from_secs(60);
const ANSWER: u32 = 42;

/// How a try goes, or the preparation before it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Way {
    Works,
    /// It takes so long, and works then.
    Takes(Duration),
    Hangs,
    IsBusy,
    /// Storage says so after this time.
    IsBusyAfter(Duration),
    Panics,
}

/// A sender whose tries go in a given way, one after the other. The last one stays for all others.
pub(super) struct Scripted {
    prepare: Way,
    tries: VecDeque<Way>,
}

impl Scripted {
    pub(super) fn trying(tries: &[Way]) -> Self {
        Self {
            prepare: Way::Works,
            tries: tries.iter().copied().collect(),
        }
    }
}

pub(super) const BUSY: TryFailure = TryFailure {
    why: RetryFailure::Busy,
    http_status: Some(503),
    requested_wait: None,
};

async fn go(way: Way) -> Result<(), TryFailure> {
    match way {
        Way::Works => {}
        Way::Takes(time) => time::sleep(time).await,
        Way::Hangs => future::pending().await,
        Way::IsBusy => return Err(BUSY),
        Way::IsBusyAfter(time) => {
            time::sleep(time).await;
            return Err(BUSY);
        }
        Way::Panics => panic::resume_unwind(Box::new("the sender")),
    }
    Ok(())
}

impl Sender for Scripted {
    type Answer = u32;

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        let ready = go(self.prepare).await;
        ready.map_err(|_| NotReady::NoToken(WhyNoToken::Failed))
    }

    fn renew(&mut self, _limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send {
        future::ready(Ok(()))
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<u32, TryFailure> {
        let way = self.tries.pop_front().unwrap();
        if self.tries.is_empty() {
            self.tries.push_back(way);
        }
        go(way).await.map(|()| ANSWER)
    }
}

/// Grants a wait, always the same, and writes down what it hears.
#[derive(Debug, Default)]
pub(super) struct Listening {
    wait: Duration,
    says_no: bool,
    panics_at_end: bool,
    heard: Mutex<Vec<TryResult>>,
    /// How many questions there were, for a wait and whether a try may go out.
    pub(super) questions: AtomicUsize,
}

impl Listening {
    /// Grants so long a wait before each try.
    pub(super) fn granting(wait: Duration) -> Self {
        Self {
            wait,
            ..Self::default()
        }
    }

    pub(super) fn heard(&self) -> Vec<TryResult> {
        self.heard.lock().unwrap().clone()
    }
}

impl RetryStrategy for Listening {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        self.questions.fetch_add(1, Ordering::Relaxed);
        Some(self.wait)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        self.questions.fetch_add(1, Ordering::Relaxed);
        !self.says_no
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
        if self.panics_at_end {
            panic::resume_unwind(Box::new("the strategy"));
        }
    }
}

pub(super) fn paused_runtime() -> Runtime {
    Builder::new_current_thread()
        .enable_time()
        .start_paused(true)
        .build()
        .unwrap()
}

pub(super) fn begin(
    strategy: Arc<dyn RetryStrategy>,
    limit: Option<Duration>,
    sender: Scripted,
) -> Result<RunningRequest<u32>, NoRuntime> {
    let request = Request {
        number: 1,
        kind: RequestKind::ReadFile,
        limit,
    };
    start(request, Shared::of(strategy), Arc::default(), sender)
}

/// Lets the request get to where it waits, and ends the runtime then. Whoever waits for the outcome hears that the task is gone.
fn end_the_runtime_during(strategy: &Arc<Listening>, sender: Scripted) {
    let runtime = paused_runtime();
    let mut running = runtime.block_on(async {
        let running = begin(Arc::clone(strategy) as _, None, sender).unwrap();
        time::sleep(Duration::from_secs(1)).await;
        running
    });
    assert_eq!(strategy.heard(), [], "it should still wait");
    drop(runtime);
    let outcome = paused_runtime().block_on(running.outcome());
    assert!(matches!(outcome, Err(RequestError::TaskIsGone)));
}

#[test]
fn outside_a_runtime_nothing_starts_and_nothing_panics() {
    let started = begin(
        Arc::new(Backoff::default()),
        None,
        Scripted::trying(&[Way::Works]),
    );

    assert_eq!(started.err(), Some(NoRuntime));
}

#[test]
fn in_a_runtime_without_timers_nothing_starts() {
    let runtime = Builder::new_current_thread().build().unwrap();

    let started = runtime.block_on(async {
        begin(
            Arc::new(Backoff::default()),
            None,
            Scripted::trying(&[Way::Works]),
        )
    });

    assert_eq!(started.err(), Some(NoRuntime));
}

#[test]
fn spruits_own_strategy_brings_a_busy_storage_to_an_answer() {
    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::IsBusy, Way::IsBusy, Way::Works]);
        let mut running = begin(Arc::new(Backoff::default()), Some(MINUTE), sender).unwrap();
        running.outcome().await
    });

    assert_eq!(outcome.unwrap(), ANSWER);
}

#[test]
fn a_request_goes_on_while_nobody_polls_it() {
    let strategy = Arc::new(Listening::default());

    paused_runtime().block_on(async {
        let running = begin(
            Arc::clone(&strategy) as _,
            None,
            Scripted::trying(&[Way::Works]),
        );
        time::sleep(MINUTE).await;

        assert_eq!(strategy.heard(), [TryResult::Answered]);
        drop(running);
    });
}

#[test]
fn the_limit_runs_on_while_nobody_polls_it() {
    let strategy = Arc::new(Listening::default());

    paused_runtime().block_on(async {
        let limit = Duration::from_secs(20);
        let running = begin(
            Arc::clone(&strategy) as _,
            Some(limit),
            Scripted::trying(&[Way::Hangs]),
        );
        // Shorter than the silence that would end the try too.
        time::sleep(Duration::from_secs(25)).await;

        assert_eq!(strategy.heard(), [TryResult::Abandoned]);
        drop(running);
    });
}

#[test]
fn a_wait_for_the_outcome_can_be_given_up_and_begun_again() {
    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Takes(Duration::from_secs(20))]);
        let mut running = begin(Arc::new(Backoff::default()), None, sender).unwrap();
        let early = time::timeout(Duration::from_secs(10), running.outcome()).await;
        assert!(early.is_err());
        running.outcome().await
    });

    assert_eq!(outcome.unwrap(), ANSWER);
}

#[test]
fn a_second_look_at_the_outcome_does_not_panic() {
    paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Works]);
        let mut running = begin(Arc::new(Backoff::default()), None, sender).unwrap();
        running.outcome().await.unwrap();

        let second = running.outcome().await;

        assert!(matches!(second, Err(RequestError::TaskIsGone)));
    });
}

#[test]
fn without_a_token_before_the_first_question_nobody_is_asked() {
    let strategy = Arc::new(Listening::default());

    let outcome = paused_runtime().block_on(async {
        let sender = Scripted {
            prepare: Way::IsBusy,
            tries: VecDeque::from([Way::Works]),
        };
        let mut running = begin(Arc::clone(&strategy) as _, None, sender).unwrap();
        running.outcome().await
    });

    let Err(RequestError::Ended { end, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    let reason = EndReason::NoToken(WhyNoToken::Failed);
    assert_eq!((end.reason, end.tries), (reason, 0));
    assert_eq!(strategy.questions.load(Ordering::Relaxed), 0);
}

#[test]
fn a_strategy_that_always_says_no_ends_with_the_limit() {
    let strategy = Arc::new(Listening {
        says_no: true,
        ..Listening::default()
    });

    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Works]);
        let limit = Some(Duration::from_millis(1_001));
        let mut running = begin(Arc::clone(&strategy) as _, limit, sender).unwrap();
        running.outcome().await
    });

    let Err(RequestError::Ended { end, .. }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!((end.reason, end.tries), (EndReason::TimeIsUp, 0));
    // At once, and after each of ten pauses. With a pause of 101 milliseconds, it would be one less.
    assert_eq!(strategy.heard(), [TryResult::Abandoned; 11]);
}

#[test]
fn a_try_that_the_end_of_the_runtime_cuts_off_is_abandoned() {
    let strategy = Arc::new(Listening::default());

    end_the_runtime_during(&strategy, Scripted::trying(&[Way::Hangs]));

    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
}

#[test]
fn a_wait_that_the_end_of_the_runtime_cuts_off_is_abandoned() {
    let strategy = Arc::new(Listening {
        wait: MINUTE,
        ..Listening::default()
    });

    end_the_runtime_during(&strategy, Scripted::trying(&[Way::Works]));

    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
}

#[test]
fn without_a_granted_wait_the_end_of_the_runtime_tells_the_strategy_nothing() {
    let strategy = Arc::new(Listening::default());
    let sender = Scripted {
        prepare: Way::Hangs,
        tries: VecDeque::from([Way::Works]),
    };

    end_the_runtime_during(&strategy, sender);

    assert_eq!(strategy.heard(), []);
}

#[test]
fn a_panic_of_ended_stays_inside_when_the_runtime_ends_during_a_wait() {
    let strategy = Arc::new(Listening {
        wait: MINUTE,
        panics_at_end: true,
        ..Listening::default()
    });

    end_the_runtime_during(&strategy, Scripted::trying(&[Way::Works]));

    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
}

#[test]
fn a_panic_of_what_sends_a_try_still_tells_the_strategy() {
    let strategy = Arc::new(Listening::default());

    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Panics]);
        let mut running = begin(Arc::clone(&strategy) as _, None, sender).unwrap();
        running.outcome().await
    });

    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
    assert!(matches!(outcome, Err(RequestError::SpruitIsAtFault)));
}

#[test]
fn a_panic_of_ended_after_a_panic_of_the_sender_does_not_end_the_process() {
    // The second panic would come while the first one unwinds the task, and Rust would end the process.
    let strategy = Arc::new(Listening {
        panics_at_end: true,
        ..Listening::default()
    });

    let outcome = paused_runtime().block_on(async {
        let sender = Scripted::trying(&[Way::Panics]);
        let mut running = begin(Arc::clone(&strategy) as _, None, sender).unwrap();
        running.outcome().await
    });

    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
    assert!(matches!(outcome, Err(RequestError::SpruitIsAtFault)));
}

/// What came first counts (decision 0093, point 22).
#[test]
fn a_panic_of_the_strategy_goes_before_a_mistake_of_spruits_that_follows_it() {
    let panic = caught(|| panic::resume_unwind(Box::new("of the strategy"))).unwrap_err();
    let request = Request {
        number: 0,
        kind: RequestKind::ListFiles,
        limit: None,
    };
    let strategy = Arc::<Listening>::default();
    let error = paused_runtime().block_on(breaks_after_a_panic(
        request,
        Shared::of(strategy),
        Scripted::trying(&[]),
        SharedPanic::of(panic),
    ));
    assert!(
        matches!(error, RequestError::StrategyPanicked(_)),
        "{error:?}"
    );
}

#[test]
fn the_memory_of_the_hub_decides_about_another_try() {
    // The layer has to hand its own hub to the steps, and not a fresh one.
    struct NotFound;
    impl Sender for NotFound {
        type Answer = u32;
        fn prepare(
            &mut self,
            _limit: TimeLimit,
        ) -> impl Future<Output = Result<(), NotReady>> + Send {
            future::ready(Ok(()))
        }
        fn renew(
            &mut self,
            _limit: TimeLimit,
        ) -> impl Future<Output = Result<(), NotReady>> + Send {
            future::ready(Ok(()))
        }
        async fn send(&mut self, _hearing: Hearing) -> Result<u32, TryFailure> {
            // It takes some time, so that the limit ends the request in any case.
            time::sleep(Duration::from_secs(1)).await;
            Err(TryFailure {
                why: RetryFailure::HostNotFound,
                http_status: None,
                requested_wait: None,
            })
        }
    }
    let tries_with = |hub: StorageMemory| {
        paused_runtime().block_on(async {
            let request = Request {
                number: 1,
                kind: RequestKind::ListFiles,
                limit: Some(MINUTE),
            };
            let strategy = Arc::new(Listening {
                wait: Duration::from_secs(25),
                ..Listening::default()
            });
            let mut running =
                start(request, Shared::of(strategy), Arc::new(hub), NotFound).unwrap();
            match running.outcome().await {
                Err(RequestError::Ended { end, .. }) => end.tries,
                other => panic!("{other:?}"),
            }
        })
    };
    let found = StorageMemory::default();
    found.name_was_found();

    assert_eq!(tries_with(StorageMemory::default()), 1);
    assert_eq!(tries_with(found), 2);
}
