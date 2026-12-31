//! The tries of one read to have a receiver: when the next one may go out, and when it is enough (decision 0110, ITEM-25).
//!
//! The order is that of every request ([`RequestSteps`]). This has the clock, and calls the program's strategy. It waits for nothing: whoever has
//! it waits, and asks again.
//!
//! One request goes from the first need of a receiver until the connection is repaired. A try of it goes from the opening until then, and not only
//! until the receiver is open. The next break begins another request, with the full time.

use std::fmt;
use std::sync::Arc;
use std::time::Duration;

use tokio::time::Instant;

use super::silence::SilenceTime;
use crate::retry::owed::OwedEnd;
use crate::retry::programs_own::Shared;
use crate::retry::run::{PanicPayload, SharedPanic, caught, next_request_number};
use crate::retry::steps::{
    EndReason, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps, RequestTime, Stop, TryFailure,
};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, StorageMemory};

/// So long Spruit tries if the program sets no other time.
#[cfg_attr(
    not(any(test, spruit_first_read)),
    expect(dead_code, reason = "no program can open a live read yet")
)]
pub(crate) const USUAL_LIMIT: Duration = Duration::from_secs(5 * 60);

/// How a hub is opened, and for how long Spruit tries. All reads of the hub share it.
#[derive(Clone)]
pub(crate) struct HubAccess {
    /// The program's, or Spruit's own.
    pub(crate) strategy: Shared<dyn RetryStrategy>,
    /// `None` for no limit.
    pub(crate) limit: Option<Duration>,
    /// Whether a token and the host's name have ever worked for this hub.
    pub(crate) memory: Arc<StorageMemory>,
    /// How long a receiver may bring nothing before the hub is asked why.
    pub(crate) silence: SilenceTime,
}

impl fmt::Debug for HubAccess {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("HubAccess")
            .field("limit", &self.limit)
            .finish_non_exhaustive()
    }
}

/// What is to be done to get a receiver.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum NextTry {
    /// Open one, or go on with the one that this try has opened.
    Opens,
    /// Wait until so much time has passed since then, and ask again.
    Waits { since: Instant, length: Duration },
    /// There is no other try.
    Over(RequestEnd),
}

/// See the module.
pub(super) struct HubTries {
    access: HubAccess,
    /// `None` as long as no receiver is needed.
    request: Option<OpenRequest>,
    /// What the strategy has panicked with, the first time.
    panic: Option<SharedPanic>,
}

/// Without the strategy: its own text could hold a secret.
impl fmt::Debug for HubTries {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let step = self.request.as_ref().map(|request| request.steps.step());
        f.debug_struct("HubTries")
            .field("step", &step)
            .finish_non_exhaustive()
    }
}

struct OpenRequest {
    steps: RequestSteps,
    /// If the read is dropped in the middle, the strategy hears of its last wait as this goes.
    owed: Option<OwedEnd>,
    clock: StoppableClock,
    /// When the wait that is under way began, and how long it is.
    waits: Option<(Instant, Duration)>,
}

/// The time of a request. It stands still while a receiver is open at a proven place.
struct StoppableClock {
    limit: Option<Duration>,
    /// Without the stretch that runs now.
    ran: Duration,
    /// `None` while it stands still.
    runs_since: Option<Instant>,
}

impl StoppableClock {
    fn now(&self) -> RequestTime {
        let elapsed = self.ran.saturating_add(
            self.runs_since
                .map_or(Duration::ZERO, |since| since.elapsed()),
        );
        RequestTime {
            elapsed,
            left: self.limit.map(|limit| limit.saturating_sub(elapsed)),
        }
    }

    fn stands_still(&mut self) {
        self.ran = self.now().elapsed;
        self.runs_since = None;
    }

    fn runs_on(&mut self) {
        self.runs_since.get_or_insert_with(Instant::now);
    }
}

impl HubTries {
    pub(super) fn new(access: HubAccess) -> Self {
        Self {
            access,
            request: None,
            panic: None,
        }
    }

    pub(super) fn memory(&self) -> &StorageMemory {
        &self.access.memory
    }

    /// Goes on until something is to be opened or waited for. Asked again with nothing in between, it says the same, and a wait has less left. So a
    /// caller that gives up and comes back loses no try, and begins none twice.
    pub(super) fn next(&mut self) -> NextTry {
        self.begins();
        self.goes_on()
    }

    /// A receiver is needed, and the time for all tries runs from here on. If it runs already, nothing changes.
    pub(super) fn begins(&mut self) {
        let limit = self.access.limit;
        self.request.get_or_insert_with(|| OpenRequest::new(limit));
    }

    fn goes_on(&mut self) -> NextTry {
        loop {
            let Some(request) = &mut self.request else {
                // An answer has ended it, and nothing is needed.
                return NextTry::Opens;
            };
            let wait = match request.steps.step() {
                RequestStep::Prepare => {
                    request.steps.ready(request.clock.now());
                    continue;
                }
                RequestStep::Wait(wait) => wait,
                // It ends with the limit. No wait of the strategy's is longer than that.
                RequestStep::Pause => (request.clock.now().left)
                    .map_or(PAUSE_AFTER_NO, |left| left.min(PAUSE_AFTER_NO)),
                RequestStep::Send => return NextTry::Opens,
                RequestStep::Done(end) => return NextTry::Over(end),
                RequestStep::AskWaitBefore
                | RequestStep::AskMaySend
                | RequestStep::TellEnded(_) => {
                    self.speaks_with_the_strategy();
                    continue;
                }
            };
            let (since, length) = *(request.waits).get_or_insert_with(|| (Instant::now(), wait));
            if since.elapsed() < length {
                return NextTry::Waits { since, length };
            }
            request.waits = None;
            let now = request.clock.now();
            if request.steps.step() == RequestStep::Pause {
                request.steps.pause_is_over(now);
            } else {
                request.steps.wait_is_over(now);
            }
        }
    }

    /// The receiver is open and at the right place. From here on, the time stands still.
    pub(super) fn stands_still(&mut self) {
        if let Some(request) = &mut self.request {
            request.clock.stands_still();
        }
    }

    /// The read lets go of a receiver at its place and needs another one, but no try has failed. If one is under way, it goes on, and so does its time.
    pub(super) fn runs_on(&mut self) {
        if let Some(request) = &mut self.request {
            request.clock.runs_on();
        }
    }

    /// The try has failed, and the strategy hears of it at once. The time runs on from where it stood. After a repair, there is no try, and the next
    /// request begins without a failed one.
    pub(super) fn has_failed(&mut self, why: RetryFailure) {
        if let Some(request) = &mut self.request {
            request.clock.runs_on();
            let failure = TryFailure {
                why,
                http_status: None,
                requested_wait: None,
            };
            let now = request.clock.now();
            (request.steps).try_failed(failure, &self.access.memory, now);
            self.speaks_with_the_strategy();
        }
    }

    /// Something of ours has failed, so nobody knows what would have come of the try. The strategy hears that it was abandoned.
    pub(super) fn is_given_up(&mut self) {
        self.request = None;
    }

    /// The connection is repaired, or the hub's answer ends the read. The strategy hears of it at once, and only the first time.
    ///
    /// # Errors
    ///
    /// The strategy has panicked as it heard of that.
    pub(super) fn has_answered(&mut self) -> Result<(), SharedPanic> {
        let Some(request) = &mut self.request else {
            return Ok(());
        };
        if request.steps.step() != RequestStep::Send {
            return Ok(());
        }
        request.steps.answer_came(request.clock.now());
        // It has nothing left but to tell the strategy.
        self.goes_on();
        self.request = None;
        self.panic.take().map_or(Ok(()), Err)
    }

    /// The time for all tries was over before this one had an outcome. The strategy hears that nobody knows what would have come of it.
    pub(super) fn time_is_up(&mut self) {
        if let Some(request) = &mut self.request {
            request.steps.stop(Stop::Limit, request.clock.now());
        }
    }

    /// Whether it is settled that there is no other try.
    pub(super) fn is_over(&self) -> bool {
        let step = self.request.as_ref().map(|request| request.steps.step());
        matches!(step, Some(RequestStep::Done(_)))
    }

    /// When the time for all tries is over: once so much has passed since then. `None` if there is no limit, or if the time stands still.
    pub(super) fn end(&self) -> Option<(Instant, Duration)> {
        let clock = &self.request.as_ref()?.clock;
        let limit = clock.limit?;
        Some((clock.runs_since?, limit.saturating_sub(clock.ran)))
    }

    /// Whether the time for all tries is over.
    pub(super) fn has_no_time(&self) -> bool {
        self.end()
            .is_some_and(|(since, length)| since.elapsed() >= length)
    }

    /// What the strategy has panicked with, if that is the end. Nobody hears of a panic that came after another end.
    pub(super) fn take_panic(&mut self, end: &RequestEnd) -> Option<SharedPanic> {
        (self.panic.take()).filter(|_| end.reason == EndReason::StrategyPanicked)
    }

    fn speaks_with_the_strategy(&mut self) {
        let strategy = self.access.strategy.clone();
        let Some(request) = &mut self.request else {
            return;
        };
        let said = match request.steps.step() {
            RequestStep::AskWaitBefore => request.asks_for_a_wait(&strategy),
            RequestStep::AskMaySend => request.asks_whether_it_may_go(&strategy),
            RequestStep::TellEnded(result) => {
                let owed = request.owed.take();
                let told = owed.map_or(Ok(()), |mut owed| {
                    owed.came_to(result);
                    owed.tell()
                });
                told.map(|()| request.steps.told(request.clock.now()))
            }
            RequestStep::Prepare
            | RequestStep::Wait(_)
            | RequestStep::Send
            | RequestStep::Pause
            | RequestStep::Done(_) => Ok(()),
        };
        if let Err(panic) = said {
            self.panic.get_or_insert(SharedPanic::of(panic));
            request.steps.panicked(request.clock.now());
        }
    }
}

impl OpenRequest {
    fn new(limit: Option<Duration>) -> Self {
        Self {
            steps: RequestSteps::new(next_request_number(), RequestKind::OpenReceiver),
            owed: None,
            clock: StoppableClock {
                limit,
                ran: Duration::ZERO,
                runs_since: Some(Instant::now()),
            },
            waits: None,
        }
    }

    fn asks_for_a_wait(
        &mut self,
        strategy: &Shared<dyn RetryStrategy>,
    ) -> Result<(), PanicPayload> {
        let words = *self.steps.context();
        let wait = asks(strategy, &words, |strategy, next| {
            strategy.wait_before(next)
        })?;
        if wait.is_some() {
            self.owed = Some(OwedEnd::for_a_wait(strategy.clone(), words));
        }
        self.steps.granted(wait, self.clock.now());
        Ok(())
    }

    fn asks_whether_it_may_go(
        &mut self,
        strategy: &Shared<dyn RetryStrategy>,
    ) -> Result<(), PanicPayload> {
        let words = *self.steps.context();
        if let Some(owed) = &mut self.owed {
            owed.was_asked(words);
        }
        let yes = asks(strategy, &words, |strategy, next| strategy.may_send(next))?;
        self.steps.may_go(yes, self.clock.now());
        Ok(())
    }
}

/// Asks in the task of the program's that waits for the read. If the strategy blocks, it holds up that task, and all others of a runtime
/// with one thread. tokio's way to let others go on meanwhile isn't for such a task: it can panic there, as in a `LocalSet`.
fn asks<T>(
    strategy: &Shared<dyn RetryStrategy>,
    words: &RetryContext,
    question: impl FnOnce(&dyn RetryStrategy, &RetryContext) -> T,
) -> Result<T, PanicPayload> {
    caught(|| question(&**strategy, words))
}

/// How the tries have ended, in words.
pub(super) fn words_of(end: &RequestEnd) -> &'static str {
    match end.reason {
        EndReason::TimeIsUp => "the time for it was over",
        EndReason::WaitTooLong => "the next wait was too long for the time that was left",
        EndReason::Refused => "the retry strategy allowed no try",
        EndReason::GivenUp => "the retry strategy gave up",
        EndReason::Failed => "there is no other try after such a failure",
        EndReason::StrategyPanicked => "the retry strategy panicked",
        EndReason::Answered | EndReason::NoToken(_) | EndReason::Cancelled => "the tries ended",
    }
}
