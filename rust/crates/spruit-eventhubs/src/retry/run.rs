//! One request to storage with all its tries, on tokio: the clock, the waits, the silence and the cancellation around
//! [`RequestSteps`].
//!
//! Each request is a task of its own. So its limit runs on, and its strategy hears how a try has ended, while nobody polls the stream
//! that needs it (decision 0090, point 9).

use std::any::Any;
use std::future::{self, Future};
use std::mem;
use std::panic::{self, AssertUnwindSafe};
use std::sync::Arc;
use std::time::Duration;

use tokio::runtime::Handle;
use tokio::sync::oneshot;
use tokio::task;
use tokio::time::{self, Instant};

use super::silence::{Hearing, Silence};
use super::steps::{
    EndReason, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps, RequestTime, Stop, TryFailure,
};
use super::strategy::RetryStrategy;
use super::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};
use crate::storage::answer_head::AnswerHead;

/// What a request needs from the outside. The tests play it from a script, and what talks to storage is the other one.
///
/// Each future is dropped if the request has to stop before it is ready.
pub(crate) trait Sender: Send + 'static {
    /// What a whole answer gives.
    type Answer: Send + 'static;

    /// Sees to it that the request has the room and the token that it needs, before the strategy is asked for a wait.
    fn prepare(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send;

    /// Gets a new token if the old one has run out during a wait.
    fn renew(&mut self) -> impl Future<Output = Result<(), NoToken>> + Send;

    /// Sends one try. It tells `hearing` of each byte that comes, and the hub's memory of a token and of the account's name.
    fn send(
        &mut self,
        hearing: Hearing,
    ) -> impl Future<Output = Result<Self::Answer, TryFailure>> + Send;

    /// What the last try has seen of its answer. It is asked right after that try has failed, also if it was given up in a silence.
    fn head(&self) -> Option<AnswerHead> {
        None
    }
}

/// A token that the request needs did not come.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct NoToken;

/// Which request it is, and how long it may take.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Request {
    /// No other request in the process has this number.
    pub(crate) number: u64,
    pub(crate) kind: RequestKind,
    /// The time for all its tries. `None` for no limit.
    pub(crate) limit: Option<Duration>,
}

/// Why a request gave no answer.
#[derive(Debug)]
pub(crate) enum RequestError {
    /// It ended without one.
    Ended {
        end: RequestEnd,
        /// What came with the last failed try, if storage has answered it.
        head: Option<AnswerHead>,
    },
    /// The strategy panicked, and this is what it panicked with.
    StrategyPanicked(PanicPayload),
    /// The runtime has ended, or the code that sends the request has panicked.
    TaskIsGone,
}

/// The program polls the stream outside tokio, or in a runtime without timers.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("a read from storage has to run inside a tokio runtime with its timers enabled")]
pub(crate) struct NoRuntime;

/// A request that is under way. To drop it cancels the request. The strategy still hears how its last wait ended.
#[derive(Debug)]
pub(crate) struct RunningRequest<A> {
    outcome: oneshot::Receiver<Result<A, RequestError>>,
}

impl<A> RunningRequest<A> {
    /// Waits for the end. A program can give up this wait and begin it again, and nothing is lost. After the end, there is nothing more
    /// to wait for: it then says [`RequestError::TaskIsGone`].
    pub(crate) async fn outcome(&mut self) -> Result<A, RequestError> {
        if self.outcome.is_terminated() {
            return Err(RequestError::TaskIsGone);
        }
        (&mut self.outcome)
            .await
            .unwrap_or(Err(RequestError::TaskIsGone))
    }
}

/// Starts a request. Its limit begins now.
///
/// The request goes on, and hears that it was dropped, as long as the runtime runs. A runtime of the current thread runs only while
/// somebody blocks on it.
pub(crate) fn start<S: Sender>(
    request: Request,
    strategy: Arc<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
) -> Result<RunningRequest<S::Answer>, NoRuntime> {
    let runtime = Handle::try_current().map_err(|_| NoRuntime)?;
    // Tokio does not say whether a runtime has timers. Without them, this panics.
    caught(|| drop(time::sleep(Duration::ZERO))).map_err(|_| NoRuntime)?;
    let (reply, outcome) = oneshot::channel();
    let clock = RequestClock::starting_now(request.limit);
    let run = RequestRun {
        kind: request.kind,
        steps: RequestSteps::new(request.number, request.kind),
        clock,
        strategy,
        hub,
        sender,
        answer: None,
        head: None,
        panic: None,
    };
    runtime.spawn(run.go_to_the_end(reply));
    Ok(RunningRequest { outcome })
}

/// The time of one request.
#[derive(Debug, Clone, Copy)]
struct RequestClock {
    began: Instant,
    limit: Option<Duration>,
}

impl RequestClock {
    fn starting_now(limit: Option<Duration>) -> Self {
        Self {
            began: Instant::now(),
            limit,
        }
    }

    fn now(&self) -> RequestTime {
        let elapsed = self.began.elapsed();
        RequestTime {
            elapsed,
            left: self.limit.map(|limit| limit.saturating_sub(elapsed)),
            // Nothing fetches a new token yet while the old one is still good.
            is_optional: false,
        }
    }

    /// Comes back when the limit is over, and never if there is none.
    async fn limit_is_over(&self) {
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

/// Does the work until it is done or the request has to stop. Work that is done goes first: the outcome of a try counts, as long as
/// Spruit has not acted on a stop (decision 0093, point 8). A cancellation goes before the limit (point 9).
async fn unless_stopped<T, A>(
    work: impl Future<Output = T>,
    clock: RequestClock,
    reply: &mut Reply<A>,
) -> Result<T, Stop> {
    let stopped = async {
        tokio::select! {
            biased;
            () = reply.closed() => Stop::Cancelled,
            () = clock.limit_is_over() => Stop::Limit,
        }
    };
    tokio::select! {
        biased;
        done = work => Ok(done),
        // Unconstrained, or work that is always busy would use up what tokio lets a task do at once, and no stop would be seen.
        stop = task::unconstrained(stopped) => Err(stop),
    }
}

/// The same for getting what a try needs. If the request has to stop already, the work does not begin. If it has to stop by the time when the work
/// is done, that counts, also if the work has failed.
async fn unless_over<T, A, W: Future<Output = T>>(
    work: impl FnOnce() -> W,
    clock: RequestClock,
    reply: &mut Reply<A>,
) -> Result<T, Stop> {
    if let Some(stop) = stop_by_now(clock, reply) {
        return Err(stop);
    }
    let done = unless_stopped(work(), clock, reply).await?;
    stop_by_now(clock, reply).map_or(Ok(done), Err)
}

fn stop_by_now<A>(clock: RequestClock, reply: &Reply<A>) -> Option<Stop> {
    if reply.is_closed() {
        Some(Stop::Cancelled)
    } else {
        (clock.now().left == Some(Duration::ZERO)).then_some(Stop::Limit)
    }
}

/// Nothing has come for too long.
const NO_ANSWER: TryFailure = TryFailure {
    why: RetryFailure::NoAnswer,
    http_status: None,
    requested_wait: None,
};

/// Where the task sends the outcome. It is closed once the program has dropped the request.
type Reply<A> = oneshot::Sender<Result<A, RequestError>>;

struct RequestRun<S: Sender> {
    kind: RequestKind,
    steps: RequestSteps,
    clock: RequestClock,
    strategy: Arc<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
    /// A whole answer that the strategy has still to hear of.
    answer: Option<S::Answer>,
    /// Of the last try that failed.
    head: Option<AnswerHead>,
    /// What the strategy panicked with, the first time.
    panic: Option<PanicPayload>,
}

impl<S: Sender> RequestRun<S> {
    async fn go_to_the_end(mut self, mut reply: Reply<S::Answer>) {
        let end = loop {
            match self.steps.step() {
                RequestStep::Prepare => self.prepare(&mut reply).await,
                RequestStep::AskWaitBefore => self.ask_wait_before(&reply),
                RequestStep::Wait(wait) => self.wait(wait, &mut reply).await,
                RequestStep::AskMaySend => self.ask_may_send(&reply),
                RequestStep::Send => self.send(&mut reply).await,
                RequestStep::TellEnded(result) => self.tell_ended(result, &reply),
                RequestStep::Pause => self.pause(&mut reply).await,
                RequestStep::Done(end) => break end,
            }
        };
        let outcome =
            match (self.answer.take(), self.panic.take()) {
                (_, Some(panic)) if end.reason == EndReason::StrategyPanicked => {
                    Err(RequestError::StrategyPanicked(panic))
                }
                // What ended the request came before a panic, if there is one.
                (answer, _) => answer.filter(|_| end.reason == EndReason::Answered).ok_or(
                    RequestError::Ended {
                        end,
                        head: self.head,
                    },
                ),
            };
        // If this fails, the program has dropped the request, and nobody wants the outcome.
        drop(reply.send(outcome));
    }

    async fn prepare(&mut self, reply: &mut Reply<S::Answer>) {
        // If each try fails at once and no wait is granted, nothing else here would let the program's other tasks run.
        task::consume_budget().await;
        let ready = unless_over(|| self.sender.prepare(), self.clock, reply).await;
        let now = self.clock.now();
        match ready {
            Ok(Ok(())) => self.steps.ready(now),
            Ok(Err(NoToken)) => self.steps.has_no_token(now),
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    async fn wait(&mut self, wait: Duration, reply: &mut Reply<S::Answer>) {
        let passed = unless_stopped(passes(Instant::now(), wait), self.clock, reply).await;
        let over = match passed {
            Ok(()) => unless_over(|| self.sender.renew(), self.clock, reply).await,
            Err(stop) => Err(stop),
        };
        let now = self.clock.now();
        match over {
            Ok(Ok(())) => self.steps.wait_is_over(now),
            Ok(Err(NoToken)) => self.steps.has_no_token(now),
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    async fn pause(&mut self, reply: &mut Reply<S::Answer>) {
        let pause = time::sleep(PAUSE_AFTER_NO);
        let over = unless_stopped(pause, self.clock, reply).await;
        let now = self.clock.now();
        match over {
            Ok(()) => self.steps.pause_is_over(now),
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    async fn send(&mut self, reply: &mut Reply<S::Answer>) {
        let silence = Silence::of(self.kind);
        let sent = self.sender.send(silence.hearing());
        // If the limit ends together with the silence, the limit counts.
        let outcome = tokio::select! {
            biased;
            outcome = unless_stopped(sent, self.clock, reply) => outcome,
            () = task::unconstrained(silence.is_too_long()) => Ok(Err(NO_ANSWER)),
        };
        // Nothing undoes a silence that was too long, however late this looks: no answer, and no failure to connect either.
        let outcome = match outcome {
            Ok(_) if silence.was_too_long() => {
                stop_by_now(self.clock, reply).map_or(Ok(Err(NO_ANSWER)), Err)
            }
            other => other,
        };
        let now = self.clock.now();
        match outcome {
            Ok(Ok(answer)) => {
                self.answer = Some(answer);
                self.steps.answer_came(now);
            }
            Ok(Err(failure)) => {
                self.head = self.sender.head();
                self.steps.try_failed(failure, &self.hub, now);
            }
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    fn ask_wait_before(&mut self, reply: &Reply<S::Answer>) {
        let asked = self.ask(reply, |strategy, next| strategy.wait_before(next));
        if let Some(wait) = asked {
            self.steps.granted(wait, self.clock.now());
        }
    }

    fn ask_may_send(&mut self, reply: &Reply<S::Answer>) {
        let asked = self.ask(reply, |strategy, next| strategy.may_send(next));
        if let Some(yes) = asked {
            self.steps.may_go(yes, self.clock.now());
        }
    }

    fn tell_ended(&mut self, result: TryResult, reply: &Reply<S::Answer>) {
        let told = self.ask(reply, |strategy, what| strategy.ended(what, result));
        if told.is_some() {
            self.steps.told(self.clock.now());
        }
    }

    /// Calls the strategy. `None` if it has panicked, and then the steps know of it. Spruit cannot interrupt the call, so it looks at a
    /// cancellation right after it.
    fn ask<T>(
        &mut self,
        reply: &Reply<S::Answer>,
        call: impl FnOnce(&dyn RetryStrategy, &RetryContext) -> T,
    ) -> Option<T> {
        let answer = caught(|| call(&*self.strategy, self.steps.context()));
        let now = self.clock.now();
        if reply.is_closed() {
            self.steps.stop(Stop::Cancelled, now);
        }
        match answer {
            Ok(answer) => Some(answer),
            Err(panic) => {
                self.panic.get_or_insert(panic);
                self.steps.panicked(now);
                None
            }
        }
    }
}

impl<S: Sender> Drop for RequestRun<S> {
    /// If the runtime ends, or the code that sends a try panics, the task is dropped in the middle of the request. Each wait that the
    /// strategy has granted still gets its one `ended` (decision 0090, point 8).
    fn drop(&mut self) {
        let is_owed = match self.steps.step() {
            RequestStep::Wait(_)
            | RequestStep::AskMaySend
            | RequestStep::Send
            | RequestStep::TellEnded(_) => true,
            RequestStep::Prepare
            | RequestStep::AskWaitBefore
            | RequestStep::Pause
            | RequestStep::Done(_) => false,
        };
        if is_owed {
            // Nobody is left who could hear of a panic.
            drop(caught(|| {
                self.strategy
                    .ended(self.steps.context(), TryResult::Abandoned);
            }));
        }
    }
}

/// Calls the program's own code. What it leaves behind after a panic is its own matter: Spruit keeps nothing of the call.
fn caught<T>(call: impl FnOnce() -> T) -> Result<T, PanicPayload> {
    panic::catch_unwind(AssertUnwindSafe(call)).map_err(|payload| PanicPayload(Some(payload)))
}

/// What the program's own code has panicked with. That can panic again when it is dropped, and here it does so without harm, wherever
/// nobody takes it.
#[derive(Debug)]
pub(crate) struct PanicPayload(Option<Box<dyn Any + Send>>);

impl PanicPayload {
    /// For who lets the program meet the panic.
    pub(crate) fn into_inner(mut self) -> Option<Box<dyn Any + Send>> {
        self.0.take()
    }
}

impl Drop for PanicPayload {
    fn drop(&mut self) {
        let payload = self.0.take();
        if let Err(another) = panic::catch_unwind(AssertUnwindSafe(|| drop(payload))) {
            mem::forget(another);
        }
    }
}
