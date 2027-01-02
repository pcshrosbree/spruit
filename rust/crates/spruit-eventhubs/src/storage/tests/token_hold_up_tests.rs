//! What the program's own code does as Spruit calls it or lets go of it holds up nobody who has an answer coming: not if it blocks its thread, and not if
//! it panics twice.

use std::cell::Cell;
use std::error::Error;
use std::fmt;
use std::future;
use std::panic;
use std::pin::{Pin, pin};
use std::sync::mpsc::{Receiver, SyncSender, sync_channel};
use std::sync::{Arc, Mutex};
use std::task::{Context, Poll};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use azure_core::time::OffsetDateTime;
use tokio::runtime::{Builder, Runtime};
use tokio::sync::Notify;
use tokio::task::yield_now;
use tokio::time;

use super::machine::{goes_on, is_waiting, machine, starts_the_machine};
use super::server::Gate;
use super::token_keeper_tests::{NOW, Scripted, Way, ask, keeper_asking, token_from};
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RetryContext, TryResult};
use crate::storage::token_desk::{Came, LONGEST_ATTEMPT, Outcome};
use crate::storage::token_keeper::TokenKeeper;
use crate::storage::token_sender::AskedCredential;

const SECOND: Duration = Duration::from_secs(1);
const MILLISECOND: Duration = Duration::from_millis(1);
/// Of real time. Whoever isn't held up needs far less.
const LONG_ENOUGH: Duration = Duration::from_secs(20);

fn two_threads() -> Runtime {
    let mut builder = Builder::new_multi_thread();
    builder.worker_threads(2).enable_time().build().unwrap()
}

fn one_thread() -> Runtime {
    let mut builder = Builder::new_current_thread();
    builder.enable_time().build().unwrap()
}

/// Blocks its thread until the test lets it go.
#[derive(Debug)]
struct Blocks(Arc<Mutex<Receiver<()>>>);

impl Blocks {
    fn new() -> (Self, SyncSender<()>) {
        let (lets_go, goes_on) = sync_channel(1);
        (Self(Arc::new(Mutex::new(goes_on))), lets_go)
    }

    /// If the test has failed meanwhile, it ends by itself.
    fn blocks(&self) {
        let goes_on = self.0.lock().unwrap();
        let (Ok(()) | Err(_)) = goes_on.recv_timeout(2 * LONG_ENOUGH);
    }
}

/// What a credential gives, and what its future does then.
#[derive(Clone, Copy)]
enum Gives {
    Token,
    /// What the program has put into its error blocks too as it is dropped.
    ErrorThatBlocks,
    Panic,
    /// What it panics with blocks too as it is dropped.
    PanicThatBlocks,
}

/// Its future blocks as it is dropped.
struct BlocksAsItGoes {
    gives: Gives,
    blocks: Blocks,
}

impl fmt::Debug for BlocksAsItGoes {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("BlocksAsItGoes")
    }
}

struct Asked(Gives, Blocks);

impl fmt::Debug for Asked {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Asked")
    }
}

impl fmt::Display for Asked {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("of the credential")
    }
}

impl Error for Asked {}

impl Drop for Asked {
    fn drop(&mut self) {
        self.1.blocks();
    }
}

impl Future for Asked {
    type Output = azure_core::Result<AccessToken>;

    fn poll(self: Pin<&mut Self>, _context: &mut Context<'_>) -> Poll<Self::Output> {
        match self.0 {
            Gives::Token => {
                let until = i64::try_from(NOW).unwrap() + 3_600;
                let until = OffsetDateTime::from_unix_timestamp(until).unwrap();
                Poll::Ready(Ok(AccessToken::new("new", until)))
            }
            Gives::ErrorThatBlocks => {
                let own = Self(Gives::Panic, Blocks(Arc::clone(&self.1.0)));
                Poll::Ready(Err(azure_core::Error::new(ErrorKind::Credential, own)))
            }
            Gives::Panic => panic::resume_unwind(Box::new("of the credential")),
            Gives::PanicThatBlocks => {
                let blocks = Blocks(Arc::clone(&self.1.0));
                panic::resume_unwind(Box::new(Self(Gives::Panic, blocks)));
            }
        }
    }
}

/// The library writes this trait with the macro of `async-trait`. This is what the macro makes of `async fn get_token`.
impl TokenCredential for BlocksAsItGoes {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        _scopes: &'scopes [&'scope str],
        _options: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        Box::pin(Asked(self.gives, Blocks(Arc::clone(&self.blocks.0))))
    }
}

/// Asks in a task of the runtime, as each request does.
fn asked_in(runtime: &Runtime, keeper: &Arc<TokenKeeper>) -> Option<Result<String, EndReason>> {
    let keeper = Arc::clone(keeper);
    let asks = runtime.spawn(async move { ask(&keeper, 600).await });
    let asked = runtime.block_on(async { time::timeout(LONG_ENOUGH, asks).await });
    asked.ok().map(Result::unwrap)
}

const NO_TOKEN: Result<String, EndReason> = Err(EndReason::NoToken(WhyNoToken::Failed));

/// Its future goes in a thread of its own, also if an error or a panic of the credential ends the call, and also on a runtime with one thread.
#[test]
fn a_credential_that_blocks_as_it_goes_holds_nobody_up() {
    let runtimes: [fn() -> Runtime; 2] = [one_thread, two_threads];
    let ways = [
        Gives::Token,
        Gives::ErrorThatBlocks,
        Gives::Panic,
        Gives::PanicThatBlocks,
    ];
    let all = runtimes
        .into_iter()
        .flat_map(|one| ways.map(|way| (one, way)));
    for (runtime, gives) in all {
        let runtime = runtime();
        let (blocks, lets_go) = Blocks::new();
        let credential = Arc::new(BlocksAsItGoes { gives, blocks });
        let keeper = keeper_asking(&credential, Arc::new(Listens));
        let got = asked_in(&runtime, &keeper);
        drop(lets_go);
        let expected = match gives {
            Gives::Token => Ok("Bearer new".to_owned()),
            Gives::ErrorThatBlocks | Gives::Panic | Gives::PanicThatBlocks => NO_TOKEN,
        };
        assert_eq!(got, Some(expected));
    }
}

/// Spruit's own code breaks as it takes the answer. On this runtime with one thread, nobody would hear of it if the program's drop ran there.
#[test]
fn a_mistake_over_an_answer_that_blocks_as_it_goes_holds_nobody_up() {
    let runtime = one_thread();
    let (blocks, lets_go) = Blocks::new();
    let gives = Gives::PanicThatBlocks;
    let credential = Arc::new(BlocksAsItGoes { gives, blocks });
    let breaks = |_: &Came| panic::resume_unwind(Box::new("of Spruit"));
    let mut asked = AskedCredential::asking(runtime.handle(), Shared::of(credential), breaks);
    let came = runtime.block_on(async { time::timeout(LONG_ENOUGH, &mut asked.came).await });
    drop(lets_go);
    let came = came.map(|came| came.unwrap().what);
    assert!(matches!(came, Ok(Outcome::SpruitIsAtFault)), "{came:?}");
}

#[derive(Debug)]
struct Listens;

impl RetryStrategy for Listens {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }
}

/// It blocks as it hears how the fetch has gone.
#[derive(Debug)]
struct BlocksInEnded(Blocks);

impl RetryStrategy for BlocksInEnded {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, _result: TryResult) {
        self.0.blocks();
    }
}

/// The run wakes the request on its own thread, and the strategy blocks that one right after. The other thread is free (decision 0133, point 1).
#[test]
fn a_request_goes_on_while_the_strategy_blocks_the_thread_that_woke_it() {
    let runtime = two_threads();
    let (blocks, lets_go) = Blocks::new();
    let credential = Scripted::doing(&[Way::Fails]);
    let keeper = keeper_asking(&credential, Arc::new(BlocksInEnded(blocks)));
    let got = asked_in(&runtime, &keeper);
    lets_go.send(()).unwrap();
    assert_eq!(got, Some(NO_TOKEN));
}

/// It opens the gate and blocks when it is asked about the second try. By then, one request has been sent the answer that its time is up.
#[derive(Debug)]
struct BlocksInWaitBefore(Blocks, Arc<Gate>);

impl RetryStrategy for BlocksInWaitBefore {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        if next.failed_tries > 0 {
            self.1.opens();
            self.0.blocks();
        }
        Some(Duration::ZERO)
    }
}

/// The answer to one of several goes out in the same step in which the strategy is asked again, and that blocks.
#[test]
fn one_whose_time_is_up_goes_on_while_the_strategy_blocks() {
    let runtime = two_threads();
    let (blocks, lets_go) = Blocks::new();
    let (gates, waits, is_blocked) = (Arc::default(), Arc::default(), Arc::default());
    let ways = [
        Way::Gives("old", 0),
        Way::Gives("old", 0),
        Way::WaitsAndFails(Arc::clone(&gates)),
        Way::Gives("new", 3_600),
    ];
    let credential = Scripted::doing(&ways);
    let strategy = BlocksInWaitBefore(blocks, Arc::clone(&is_blocked));
    let keeper = keeper_asking(&credential, Arc::new(strategy));
    // The hub has had a token then, so a failed try is followed by another.
    asked_in(&runtime, &keeper).unwrap().unwrap();
    let long = runtime.spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 600).await }
    });
    runtime.block_on(gates[0].is_open());
    let short = runtime.spawn({
        let (keeper, waits) = (Arc::clone(&keeper), Arc::clone(&waits));
        async move {
            let mut asks = pin!(ask(&keeper, 1));
            // It waits for the same fetch now, and its second has begun.
            assert!(is_waiting(asks.as_mut()));
            Gate::opens(&waits);
            asks.await
        }
    });
    runtime.block_on(waits.is_open());
    // So its time is up when the run looks at the limits, before it asks about the second try.
    runtime.block_on(async { time::sleep(SECOND).await });
    gates[1].opens();
    let short = runtime.block_on(async { time::timeout(LONG_ENOUGH, short).await });
    runtime.block_on(is_blocked.is_open());
    lets_go.send(()).unwrap();
    assert_eq!(short.unwrap().unwrap(), Err(EndReason::TimeIsUp));
    let long = runtime.block_on(long).unwrap();
    assert_eq!(long, Ok("Bearer new".to_owned()));
}

/// The run looks at the time just before the 30 seconds end, and it is past them by the time when it goes back to sleep. Nothing else wakes it.
#[tokio::test(start_paused = true)]
async fn a_look_right_before_the_thirty_seconds_end_is_not_the_last_one() {
    thread_local! {
        /// The time goes on by so much right after the next look at it.
        static GOES_ON: Cell<Option<Duration>> = const { Cell::new(None) };
    }

    fn clock() -> Duration {
        let now = machine();
        if let Some(by) = GOES_ON.take() {
            goes_on(by);
        }
        now
    }

    starts_the_machine();
    let credential = Scripted::doing(&[
        Way::Gives("old", 230),
        Way::GivesAfter(1_000 * SECOND, "late"),
    ]);
    let keeper = TokenKeeper::new(credential, Arc::new(Listens), Arc::default(), clock);
    ask(&keeper, 60).await.unwrap();
    // The pause after the first token is over then.
    time::advance(LONGEST_ATTEMPT).await;
    let mut without_limit = Box::pin(token_from(&keeper, TimeLimit::starting_now(None)));
    let mut other = Box::pin(ask(&keeper, 600));
    assert!(is_waiting(without_limit.as_mut()) && is_waiting(other.as_mut()));
    for _ in 0..20 {
        yield_now().await;
    }
    goes_on(LONGEST_ATTEMPT.checked_sub(MILLISECOND).unwrap());
    GOES_ON.set(Some(2 * MILLISECOND));
    // That wakes the run.
    drop(other);
    let got = time::timeout(100 * SECOND, without_limit).await;
    assert_eq!(GOES_ON.get(), None, "nobody has looked at the time");
    let Ok(got) = got else {
        panic!("it waits for the credential")
    };
    assert_eq!(got.unwrap().header().to_str().unwrap(), "Bearer old");
}

/// The strategy panics, and the request that gets the panic has still time then. By the time when it looks, its limit is over. So it ends with that, and lets go
/// of the panic, whose value blocks.
#[tokio::test(start_paused = true)]
async fn a_request_that_is_too_late_for_a_panic_ends_though_that_blocks_as_it_goes() {
    struct Goes(Blocks);

    impl Drop for Goes {
        fn drop(&mut self) {
            self.0.blocks();
        }
    }

    struct Panics {
        with: Mutex<Option<Goes>>,
        now: Arc<Gate>,
    }

    impl RetryStrategy for Panics {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            // Who waits there is woken before the request is.
            self.now.opens();
            let with = self.with.lock().unwrap().take().unwrap();
            panic::resume_unwind(Box::new(with));
        }
    }

    starts_the_machine();
    let (blocks, lets_go) = Blocks::new();
    let now = Arc::<Gate>::default();
    let strategy = Arc::new(Panics {
        with: Mutex::new(Some(Goes(blocks))),
        now: Arc::clone(&now),
    });
    let keeper = keeper_asking(&Scripted::doing(&[Way::Fails]), strategy);
    let lets_time_pass = tokio::spawn(async move {
        now.is_open().await;
        goes_on(2 * SECOND);
    });
    yield_now().await;
    let asks = tokio::spawn(async move { ask(&keeper, 1).await });
    lets_time_pass.await.unwrap();
    assert_eq!(asks.await.unwrap(), Err(EndReason::TimeIsUp));
    // It has not gone yet.
    lets_go.send(()).unwrap();
}

/// The credential wakes another task of the program's, and then it blocks the thread. The other thread is free, so the other task goes on.
#[test]
fn a_task_that_the_credential_has_woken_goes_on_while_it_blocks() {
    struct WakesAndBlocks {
        other: Arc<Notify>,
        blocks: Blocks,
        in_the_call: bool,
    }

    impl WakesAndBlocks {
        fn does(&self) {
            self.other.notify_one();
            self.blocks.blocks();
        }
    }

    impl fmt::Debug for WakesAndBlocks {
        fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
            formatter.write_str("WakesAndBlocks")
        }
    }

    impl TokenCredential for WakesAndBlocks {
        fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
            &'this self,
            _scopes: &'scopes [&'scope str],
            _options: Option<TokenRequestOptions<'options>>,
        ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
        where
            Self: 'answer,
            'this: 'answer,
            'scopes: 'answer,
            'scope: 'answer,
            'options: 'answer,
        {
            if self.in_the_call {
                self.does();
            }
            Box::pin(async {
                if !self.in_the_call {
                    self.does();
                }
                panic::resume_unwind(Box::new("of the credential"))
            })
        }
    }

    for in_the_call in [true, false] {
        let runtime = two_threads();
        let other = Arc::<Notify>::default();
        let waits_now = Arc::<Notify>::default();
        let waits = runtime.spawn({
            let (other, waits_now) = (Arc::clone(&other), Arc::clone(&waits_now));
            async move {
                let mut notified = pin!(other.notified());
                future::poll_fn(|context| {
                    let polled = notified.as_mut().poll(context);
                    if polled.is_pending() {
                        waits_now.notify_one();
                    }
                    polled
                })
                .await;
            }
        });
        // It waits, and its thread has time to go to sleep.
        runtime.block_on(async {
            waits_now.notified().await;
            time::sleep(SECOND / 5).await;
        });
        let (blocks, lets_go) = Blocks::new();
        let credential = WakesAndBlocks {
            other,
            blocks,
            in_the_call,
        };
        let credential = Shared::of(Arc::new(credential) as _);
        let asked = AskedCredential::asking(runtime.handle(), credential, |_| {});
        let goes_on = runtime.block_on(async { time::timeout(LONG_ENOUGH, waits).await });
        lets_go.send(()).unwrap();
        drop(asked);
        assert!(matches!(goes_on, Ok(Ok(()))), "in the call: {in_the_call}");
    }
}
