//! One request to storage with all its tries, on tokio: the clock, the waits, the silence and the cancellation around
//! [`RequestSteps`].
//!
//! Each request is a task of its own. So its limit runs on, and its strategy hears how a try has ended, while nobody polls the stream
//! that needs it (decision 0090, point 9).

use std::any::Any;
use std::future::{self, Future};
use std::mem;
use std::panic::{self, AssertUnwindSafe};
use std::pin::Pin;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::task::{Context, Poll};
use std::time::Duration;

use tokio::runtime::Handle;
use tokio::sync::oneshot;
use tokio::task;
use tokio::time::{self, Instant};

use super::clock::{RequestClock, TimeLimit, Waiters, passes};
use super::silence::{Hearing, Silence};
use super::steps::{
    EndReason, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps, RequestTime, Stop,
    TryFailure, WhyNoToken,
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

    /// Sees to it that the request has the room and the token that it needs, before the strategy is asked for a wait. `limit` is that of
    /// the request.
    fn prepare(&mut self, limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send;

    /// Gets a new token if the old one has run out during a wait.
    fn renew(&mut self, limit: TimeLimit) -> impl Future<Output = Result<(), NotReady>> + Send;

    /// Sends one try. It tells `hearing` of each byte that comes, and the hub's memory of the account's name.
    fn send(
        &mut self,
        hearing: Hearing,
    ) -> impl Future<Output = Result<Self::Answer, TryFailure>> + Send;

    /// What the last try has seen of its answer. It is asked right after that try has failed, also if it was given up in a silence.
    fn head(&self) -> Option<AnswerHead> {
        None
    }
}

/// Why a try cannot go out.
#[derive(Debug)]
pub(crate) enum NotReady {
    /// A token that the request needs did not come.
    NoToken(WhyNoToken),
    /// The strategy panicked when it was asked about the token. Each request that waits for the token gets this, and the first one whose
    /// program hears of its end takes the panic.
    StrategyPanicked(SharedPanic),
    /// The token cannot come before the limit of this request is over. It ends at once, as if the limit were over.
    TimeIsUp,
}

/// A number that no other request in the process has.
pub(crate) fn next_request_number() -> u64 {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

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
    outcome: oneshot::Receiver<Result<A, Failure>>,
}

impl<A> RunningRequest<A> {
    /// Waits for the end. A program can give up this wait and begin it again, and nothing is lost. After the end, there is nothing more
    /// to wait for: it then says [`RequestError::TaskIsGone`].
    pub(crate) async fn outcome(&mut self) -> Result<A, RequestError> {
        future::poll_fn(|context| self.poll_outcome(context)).await
    }

    /// The same for who waits together with others.
    pub(crate) fn poll_outcome(
        &mut self,
        context: &mut Context<'_>,
    ) -> Poll<Result<A, RequestError>> {
        if self.outcome.is_terminated() {
            return Poll::Ready(Err(RequestError::TaskIsGone));
        }
        Pin::new(&mut self.outcome)
            .poll(context)
            .map(|outcome| match outcome {
                Ok(outcome) => outcome.map_err(RequestError::from),
                Err(_) => Err(RequestError::TaskIsGone),
            })
    }
}

/// How a request ended without an answer, on the way to the program.
#[derive(Debug)]
struct Failure {
    end: RequestEnd,
    head: Option<AnswerHead>,
    /// What the strategy panicked with, if that is the end.
    panic: Option<SharedPanic>,
}

impl From<Failure> for RequestError {
    /// Only here is a panic taken. A request that the program has dropped meanwhile gets nothing, so another one that waited for the
    /// same token still finds it (decision 0093, point 22).
    fn from(
        Failure {
            mut end,
            head,
            panic,
        }: Failure,
    ) -> Self {
        if end.reason == EndReason::StrategyPanicked {
            if let Some(panic) = panic.and_then(|shared| shared.take()) {
                return Self::StrategyPanicked(panic);
            }
            end.reason = EndReason::NoToken(WhyNoToken::StrategyPanicked);
        }
        // What ended the request came before a panic, if there is one.
        Self::Ended { end, head }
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
    let clock = |limit| RequestClock::with_own_limit(limit);
    start_with(request, clock, strategy, hub, sender)
}

/// The same for a request that has the time of all those that wait for it, and no limit of its own.
pub(crate) fn start_for<S: Sender>(
    waiters: &Arc<Waiters>,
    request: Request,
    strategy: Arc<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
) -> Result<RunningRequest<S::Answer>, NoRuntime> {
    let clock = |_| RequestClock::with_that_of(Arc::clone(waiters));
    start_with(request, clock, strategy, hub, sender)
}

fn start_with<S: Sender>(
    request: Request,
    clock: impl FnOnce(Option<Duration>) -> RequestClock,
    strategy: Arc<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
) -> Result<RunningRequest<S::Answer>, NoRuntime> {
    let runtime = Handle::try_current().map_err(|_| NoRuntime)?;
    // Tokio does not say whether a runtime has timers. Without them, this panics.
    caught(|| drop(time::sleep(Duration::ZERO))).map_err(|_| NoRuntime)?;
    let (reply, outcome) = oneshot::channel();
    let clock = clock(request.limit);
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

/// Does the work until it is done or the request has to stop. Work that is done goes first: the outcome of a try counts, as long as
/// Spruit has not acted on a stop (decision 0093, point 8). A cancellation goes before the limit (point 9).
async fn unless_stopped<T, A>(
    work: impl Future<Output = T>,
    clock: &RequestClock,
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
/// is done, that counts, also if the work has failed. But the end of the limit does not hide a panic of the strategy: all that wait for
/// the token can have the same limit, and then nobody would pass it on.
async fn unless_over<A, W: Future<Output = Result<(), NotReady>>>(
    work: impl FnOnce() -> W,
    clock: &RequestClock,
    reply: &mut Reply<A>,
) -> Result<Result<(), NotReady>, Stop> {
    if let Some(stop) = stop_by_now(clock, reply) {
        return Err(stop);
    }
    let ready = unless_stopped(work(), clock, reply).await?;
    let is_a_panic = matches!(ready, Err(NotReady::StrategyPanicked(_)));
    match stop_by_now(clock, reply) {
        Some(Stop::Limit) if is_a_panic => Ok(ready),
        Some(stop) => Err(stop),
        None => Ok(ready),
    }
}

fn stop_by_now<A>(clock: &RequestClock, reply: &Reply<A>) -> Option<Stop> {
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
type Reply<A> = oneshot::Sender<Result<A, Failure>>;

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
    panic: Option<SharedPanic>,
}

impl<S: Sender> RequestRun<S> {
    async fn go_to_the_end(mut self, mut reply: Reply<S::Answer>) {
        let end = loop {
            if self.steps.is_ending() {
                self.clock.stops();
            }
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
        let answer = self.answer.take();
        let is_answered = end.reason == EndReason::Answered;
        // A panic that is not the end goes no further. To drop it can take its time, so the outcome is sent first.
        let panicked = end.reason == EndReason::StrategyPanicked;
        let (panic, hidden) = if panicked {
            (self.panic.take(), None)
        } else {
            (None, self.panic.take())
        };
        let outcome = answer.filter(|_| is_answered).ok_or(Failure {
            end,
            head: self.head,
            panic,
        });
        // If this fails, the program has dropped the request, and nobody wants the outcome.
        drop(reply.send(outcome));
        drop(hidden);
    }

    async fn prepare(&mut self, reply: &mut Reply<S::Answer>) {
        // If each try fails at once and no wait is granted, nothing else here would let the program's other tasks run.
        task::consume_budget().await;
        let limit = self.clock.limit();
        let ready = unless_over(|| self.sender.prepare(limit), &self.clock, reply).await;
        let now = self.clock.now();
        match ready {
            Ok(Ok(())) => self.steps.ready(now),
            Ok(Err(why)) => self.is_not_ready(why, now),
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    fn is_not_ready(&mut self, why: NotReady, now: RequestTime) {
        match why {
            NotReady::NoToken(why) => self.steps.has_no_token(why, now),
            NotReady::StrategyPanicked(panic) => {
                self.panic.get_or_insert(panic);
                self.steps.panicked(now);
            }
            NotReady::TimeIsUp => self.steps.stop(Stop::Limit, now),
        }
    }

    async fn wait(&mut self, wait: Duration, reply: &mut Reply<S::Answer>) {
        let since = Instant::now();
        self.clock.begins_to_wait(since, wait);
        let passed = unless_stopped(passes(since, wait), &self.clock, reply).await;
        self.clock.waits_no_more();
        let limit = self.clock.limit();
        let over = match passed {
            Ok(()) => unless_over(|| self.sender.renew(limit), &self.clock, reply).await,
            Err(stop) => Err(stop),
        };
        let now = self.clock.now();
        match over {
            Ok(Ok(())) => self.steps.wait_is_over(now),
            Ok(Err(why)) => self.is_not_ready(why, now),
            Err(stop) => self.steps.stop(stop, now),
        }
    }

    async fn pause(&mut self, reply: &mut Reply<S::Answer>) {
        let pause = time::sleep(PAUSE_AFTER_NO);
        let over = unless_stopped(pause, &self.clock, reply).await;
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
            outcome = unless_stopped(sent, &self.clock, reply) => outcome,
            () = task::unconstrained(silence.is_too_long()) => Ok(Err(NO_ANSWER)),
        };
        // Nothing undoes a silence that was too long, however late this looks: no answer, and no failure to connect either.
        let outcome = match outcome {
            Ok(_) if silence.was_too_long() => {
                stop_by_now(&self.clock, reply).map_or(Ok(Err(NO_ANSWER)), Err)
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
                self.panic.get_or_insert(SharedPanic::of(panic));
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
pub(crate) fn caught<T>(call: impl FnOnce() -> T) -> Result<T, PanicPayload> {
    panic::catch_unwind(AssertUnwindSafe(call)).map_err(|payload| PanicPayload(Some(payload)))
}

/// What the program's own code has panicked with. That can panic again when it is dropped, and here it does so without harm, wherever
/// nobody takes it.
#[derive(Debug)]
pub(crate) struct PanicPayload(Option<Box<dyn Any + Send>>);

/// The same for several requests, of which one passes it on.
#[derive(Debug, Clone)]
pub(crate) struct SharedPanic(Arc<Mutex<Option<PanicPayload>>>);

impl SharedPanic {
    pub(crate) fn of(panic: PanicPayload) -> Self {
        Self(Arc::new(Mutex::new(Some(panic))))
    }

    /// `None` if another one has it.
    pub(crate) fn take(&self) -> Option<PanicPayload> {
        // Nothing can panic while it is held, so it is never poisoned.
        let mut panic = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        panic.take()
    }
}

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
