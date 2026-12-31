//! One request to storage with all its tries, on tokio: the clock, the waits, the silence and the cancellation around
//! [`RequestSteps`].
//!
//! Each request is a task of its own. So its limit runs on, and its strategy hears how a try has ended, while nobody polls the stream
//! that needs it (decision 0090, point 9).

use std::any::Any;
use std::future::{self, Future};
use std::panic::{self, AssertUnwindSafe};
use std::pin::Pin;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex as Lock, PoisonError};
use std::task::{Context, Poll, ready};
use std::time::Duration;

use tokio::runtime::Handle;
use tokio::sync::{Mutex, oneshot};
use tokio::task;
use tokio::time::{self, Instant};

use super::clock::{TimeLimit, passes};
use super::outermost::{Promise, Promised, may_block};
use super::owed::OwedEnd;
use super::programs_own::{Shared, goes_elsewhere};
use super::silence::{Hearing, Silence};
use super::steps::{
    EndReason, PAUSE_AFTER_NO, RequestEnd, RequestStep, RequestSteps, RequestTime, Stop,
    TryFailure, WhyNoToken,
};
use super::strategy::RetryStrategy;
use super::{RequestKind, RetryContext, RetryFailure, StorageMemory, TryResult};
use crate::storage::answer_head::AnswerHead;
use crate::storage::held_place::HeldPlace;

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

    /// Where the request keeps its place while it waits for a token, so that the program's drop gives it back. One that never waits for a
    /// token gives a new one.
    fn place(&self) -> HeldPlace {
        HeldPlace::default()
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
    /// The runtime in which the request ran has ended.
    TaskIsGone,
    /// Code of Spruit's own has panicked: that of this request, or that which fetched its token.
    SpruitIsAtFault,
}

/// The program polls the stream outside tokio, or in a runtime without timers.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("a read from storage has to run inside a tokio runtime with its timers enabled")]
pub(crate) struct NoRuntime;

/// A request that is under way. To drop it cancels the request. The strategy still hears how its last wait ended.
#[derive(Debug)]
pub(crate) struct RunningRequest<A> {
    outcome: oneshot::Receiver<Result<A, Failure>>,
    /// Comes only if the outcome does not.
    gone: oneshot::Receiver<HowGone>,
    place: HeldPlace,
}

/// Why the task of a request is gone without an outcome.
#[derive(Debug)]
enum HowGone {
    Lost,
    SpruitIsAtFault,
    /// The strategy had panicked before that, and it counts.
    StrategyPanicked(SharedPanic),
}

impl<A> Drop for RunningRequest<A> {
    /// From here on, the request counts nowhere. Its task hears of it by the closed channel, when it runs next. That comes second: a task that
    /// is woken before could take the place away itself, and stand still with it.
    fn drop(&mut self) {
        self.place.request_is_dropped();
        self.outcome.close();
    }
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
        if !self.outcome.is_terminated()
            && let Ok(outcome) = ready!(Pin::new(&mut self.outcome).poll(context))
        {
            return Poll::Ready(outcome.map_err(RequestError::from));
        }
        if self.gone.is_terminated() {
            return Poll::Ready(Err(RequestError::TaskIsGone));
        }
        let gone = ready!(Pin::new(&mut self.gone).poll(context));
        Poll::Ready(Err(
            gone.map_or(RequestError::TaskIsGone, RequestError::from)
        ))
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
        if end.reason == EndReason::NoToken(WhyNoToken::SpruitIsAtFault) {
            return Self::SpruitIsAtFault;
        }
        // What ended the request came before a panic, if there is one.
        Self::Ended { end, head }
    }
}

impl From<HowGone> for RequestError {
    fn from(gone: HowGone) -> Self {
        match gone {
            HowGone::Lost => Self::TaskIsGone,
            HowGone::SpruitIsAtFault => Self::SpruitIsAtFault,
            // Another one that waited for the same token can have taken it.
            HowGone::StrategyPanicked(panic) => panic
                .take()
                .map_or(Self::SpruitIsAtFault, Self::StrategyPanicked),
        }
    }
}

/// Starts a request. Its limit begins now.
///
/// The request goes on, and hears that it was dropped, as long as the runtime runs. A runtime of the current thread runs only while
/// somebody blocks on it.
pub(crate) fn start<S: Sender>(
    request: Request,
    strategy: Shared<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
) -> Result<RunningRequest<S::Answer>, NoRuntime> {
    let runtime = Handle::try_current().map_err(|_| NoRuntime)?;
    // Tokio does not say whether a runtime has timers. Without them, this panics.
    caught(|| drop(time::sleep(Duration::ZERO))).map_err(|_| NoRuntime)?;
    let (reply, outcome) = oneshot::channel();
    let (tell, gone) = oneshot::channel();
    let place = sender.place();
    let run = RequestRun::new(request, strategy, hub, sender);
    let run = Arc::new(Mutex::new(run));
    let promise = RequestPromise {
        run: Arc::clone(&run),
        tell: Some(tell),
    };
    runtime.spawn(Promised::new(promise).around(goes_to_the_end(run, reply)));
    Ok(RunningRequest {
        outcome,
        gone,
        place,
    })
}

/// The task of the request and its promise share the run: if the task's own code panics, only its hold on the run goes, and what can block as
/// it is dropped stays until the program has its error.
type SharedRun<S> = Arc<Mutex<RequestRun<S>>>;

async fn goes_to_the_end<S: Sender>(run: SharedRun<S>, reply: Reply<S::Answer>) {
    run.lock().await.go_to_the_end(reply).await;
}

struct RequestPromise<S: Sender> {
    run: SharedRun<S>,
    tell: Option<oneshot::Sender<HowGone>>,
}

impl<S: Sender> RequestPromise<S> {
    fn tells(&mut self, how: HowGone) {
        if let Some(tell) = self.tell.take() {
            // If this fails, the program has dropped the request.
            drop(tell.send(how));
        }
    }
}

impl<S: Sender> Promise for RequestPromise<S> {
    fn was_lost(&mut self) {
        self.tells(HowGone::Lost);
    }

    fn was_at_fault(&mut self) {
        let in_hand = self.run.try_lock().ok().and_then(|run| run.panic.clone());
        // If the request is over by a panic of the strategy already, that came first (decision 0093, point 22).
        self.tells(in_hand.map_or(HowGone::SpruitIsAtFault, HowGone::StrategyPanicked));
    }
}

/// What the program hears if the strategy has panicked and Spruit's own code breaks before that is passed on. No other way leads there in a test.
#[cfg(test)]
pub(super) async fn breaks_after_a_panic<S: Sender>(
    request: Request,
    strategy: Shared<dyn RetryStrategy>,
    sender: S,
    panic: SharedPanic,
) -> RequestError {
    let mut run = RequestRun::new(request, strategy, Arc::default(), sender);
    run.panic = Some(panic);
    let (tell, gone) = oneshot::channel();
    let run = Arc::new(Mutex::new(run));
    let tell = Some(tell);
    RequestPromise { run, tell }.was_at_fault();
    gone.await.unwrap().into()
}

/// Does the work until it is done or the request has to stop. Work that is done goes first: the outcome of a try counts, as long as
/// Spruit has not acted on a stop (decision 0093, point 8). A cancellation goes before the limit (point 9).
async fn unless_stopped<T, A>(
    work: impl Future<Output = T>,
    clock: &TimeLimit,
    reply: &mut Reply<A>,
) -> Result<T, Stop> {
    let stopped = async {
        tokio::select! {
            biased;
            () = reply.closed() => Stop::Cancelled,
            () = clock.is_over() => Stop::Limit,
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
/// the token can have the same limit, and then nobody would pass it on. Nor does it hide that no token has come and none will (decision 0133,
/// point 3). It does hide a mistake of Spruit's own.
async fn unless_over<A, W: Future<Output = Result<(), NotReady>>>(
    work: impl FnOnce() -> W,
    clock: &TimeLimit,
    reply: &mut Reply<A>,
) -> Result<Result<(), NotReady>, Stop> {
    if let Some(stop) = stop_by_now(clock, reply) {
        return Err(stop);
    }
    let ready = unless_stopped(work(), clock, reply).await?;
    let goes_before_the_limit = matches!(
        ready,
        Err(NotReady::StrategyPanicked(_)
            | NotReady::NoToken(WhyNoToken::Refused | WhyNoToken::GivenUp | WhyNoToken::Failed))
    );
    match stop_by_now(clock, reply) {
        Some(Stop::Limit) if goes_before_the_limit => Ok(ready),
        Some(stop) => Err(stop),
        None => Ok(ready),
    }
}

fn stop_by_now<A>(clock: &TimeLimit, reply: &Reply<A>) -> Option<Stop> {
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
    /// First, so that the strategy hears of its last wait before anything of the program's goes. Each wait that it has granted gets its one
    /// `ended`, also if the task is dropped in the middle (decision 0090, point 8).
    owed: Option<OwedEnd>,
    /// What the strategy panicked with, the first time.
    panic: Option<SharedPanic>,
    kind: RequestKind,
    steps: RequestSteps,
    clock: TimeLimit,
    strategy: Shared<dyn RetryStrategy>,
    hub: Arc<StorageMemory>,
    sender: S,
    /// A whole answer that the strategy has still to hear of.
    answer: Option<S::Answer>,
    /// Of the last try that failed.
    head: Option<AnswerHead>,
}

impl<S: Sender> RequestRun<S> {
    fn new(
        request: Request,
        strategy: Shared<dyn RetryStrategy>,
        hub: Arc<StorageMemory>,
        sender: S,
    ) -> Self {
        Self {
            owed: None,
            panic: None,
            kind: request.kind,
            steps: RequestSteps::new(request.number, request.kind),
            clock: TimeLimit::starting_now(request.limit),
            strategy,
            hub,
            sender,
            answer: None,
            head: None,
        }
    }

    async fn go_to_the_end(&mut self, mut reply: Reply<S::Answer>) {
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
        let answer = self.answer.take();
        let is_answered = end.reason == EndReason::Answered;
        // A panic that is not the end goes no further.
        let panicked = end.reason == EndReason::StrategyPanicked;
        let panic = self.panic.take_if(|_| panicked);
        let outcome = answer.filter(|_| is_answered).ok_or(Failure {
            end,
            head: self.head,
            panic,
        });
        // If this fails, the program has dropped the request, and nobody wants the outcome.
        drop(reply.send(outcome));
    }

    /// The first panic of the strategy counts. Nobody hears of a later one.
    fn has_panicked(&mut self, panic: SharedPanic, now: RequestTime) {
        self.panic.get_or_insert(panic);
        self.steps.panicked(now);
    }

    async fn prepare(&mut self, reply: &mut Reply<S::Answer>) {
        // If each try fails at once and no wait is granted, nothing else here would let the program's other tasks run.
        task::consume_budget().await;
        let limit = self.clock;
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
            NotReady::StrategyPanicked(panic) => self.has_panicked(panic, now),
            NotReady::TimeIsUp => self.steps.stop(Stop::Limit, now),
        }
    }

    async fn wait(&mut self, wait: Duration, reply: &mut Reply<S::Answer>) {
        let since = Instant::now();
        let passed = unless_stopped(passes(since, wait), &self.clock, reply).await;
        let limit = self.clock;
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
        let words = *self.steps.context();
        let asked = self.ask(reply, |strategy, next| strategy.wait_before(next));
        if let Some(wait) = asked {
            if wait.is_some() {
                self.owed = Some(OwedEnd::for_a_wait(self.strategy.clone(), words));
            }
            self.steps.granted(wait, self.clock.now());
        }
    }

    fn ask_may_send(&mut self, reply: &Reply<S::Answer>) {
        if let Some(owed) = &mut self.owed {
            owed.was_asked(*self.steps.context());
        }
        let asked = self.ask(reply, |strategy, next| strategy.may_send(next));
        if let Some(yes) = asked {
            self.steps.may_go(yes, self.clock.now());
        }
    }

    fn tell_ended(&mut self, result: TryResult, reply: &Reply<S::Answer>) {
        let told = self.owed.take().map_or(Ok(()), |mut owed| {
            owed.came_to(result);
            may_block(|| owed.tell())
        });
        if self.has_said(reply, told).is_some() {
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
        let answer = caught(|| may_block(|| call(&*self.strategy, self.steps.context())));
        self.has_said(reply, answer)
    }

    fn has_said<T>(
        &mut self,
        reply: &Reply<S::Answer>,
        answer: Result<T, PanicPayload>,
    ) -> Option<T> {
        let now = self.clock.now();
        if reply.is_closed() {
            self.steps.stop(Stop::Cancelled, now);
        }
        match answer {
            Ok(answer) => Some(answer),
            Err(panic) => {
                self.has_panicked(SharedPanic::of(panic), now);
                None
            }
        }
    }
}

/// Calls the program's own code. What it leaves behind after a panic is its own matter: Spruit keeps nothing of the call.
pub(crate) fn caught<T>(call: impl FnOnce() -> T) -> Result<T, PanicPayload> {
    panic::catch_unwind(AssertUnwindSafe(call)).map_err(|payload| PanicPayload(Some(payload)))
}

/// What the program's own code has panicked with. To drop it can block, or panic again. So if nobody takes it, it goes elsewhere.
#[derive(Debug)]
pub(crate) struct PanicPayload(Option<Box<dyn Any + Send>>);

/// The same for several requests, of which one passes it on.
#[derive(Debug, Clone)]
pub(crate) struct SharedPanic(Arc<Lock<Option<PanicPayload>>>);

/// Two are equal if they are the same one, whoever holds it.
impl PartialEq for SharedPanic {
    fn eq(&self, other: &Self) -> bool {
        Arc::ptr_eq(&self.0, &other.0)
    }
}

impl Eq for SharedPanic {}

impl SharedPanic {
    pub(crate) fn of(panic: PanicPayload) -> Self {
        Self(Arc::new(Lock::new(Some(panic))))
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
        if let Some(payload) = self.0.take() {
            goes_elsewhere(payload);
        }
    }
}
