//! One token for all requests of a hub, and what a program's credential can do to them.

use std::collections::VecDeque;
use std::fmt;
use std::future::{self, Future};
use std::panic;
use std::pin::{Pin, pin};
use std::sync::{Arc, Condvar, Mutex};
use std::task::Poll;
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::error::ErrorKind;
use azure_core::time::OffsetDateTime;
use tokio::task::{JoinSet, yield_now};
use tokio::time::{self, Instant};

use super::asking::REAL_MINUTE;
use super::machine::goes_on;
use super::server::{Gate, SECRET};
use crate::retry::clock::TimeLimit;
use crate::retry::run::NotReady;
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RetryContext, StorageMemory, TryResult};
use crate::storage::held_place::HeldPlace;
use crate::storage::token::Token;
use crate::storage::token_desk::Need;
use crate::storage::token_keeper::TokenKeeper;

const SECOND: Duration = Duration::from_secs(1);
/// The time since 1970, on the clock that the keeper gets here.
pub(super) const NOW: u64 = 1_000_000;

/// What the credential does when it is asked.
#[derive(Debug, Clone)]
pub(super) enum Way {
    /// It gives a token with this text, which is good for so many seconds more, or has run out so long ago.
    Gives(&'static str, i64),
    /// The same for a shorter time than a second can tell.
    GivesFor(&'static str, Duration),
    /// It gives one that is good for an hour, after this time.
    GivesAfter(Duration, &'static str),
    /// It gives one that has run out, after this time.
    GivesOldAfter(Duration, &'static str),
    Fails,
    FailsAfter(Duration),
    Panics,
    /// It panics, and what it panics with does so again when it is dropped.
    PanicsTwice,
    /// It opens the first gate, and waits for the second one.
    Waits(Arc<[Gate; 2]>),
    /// The same, and it fails then.
    WaitsAndFails(Arc<[Gate; 2]>),
    /// It opens the gate, blocks its thread until the test lets it go, and gives a token then.
    Blocks(Arc<Gate>, Arc<(Mutex<bool>, Condvar)>),
}

pub(super) struct PanicsWhenDropped;

impl Drop for PanicsWhenDropped {
    fn drop(&mut self) {
        panic::resume_unwind(Box::new(SECRET));
    }
}

/// A credential that does one after the other, and the last one again and again.
#[derive(Debug)]
pub(super) struct Scripted {
    ways: Mutex<VecDeque<Way>>,
    /// The scopes of each call.
    asked: Mutex<Vec<Vec<String>>>,
}

impl Scripted {
    pub(super) fn doing(ways: &[Way]) -> Arc<Self> {
        Arc::new(Self {
            ways: Mutex::new(ways.iter().cloned().collect()),
            asked: Mutex::default(),
        })
    }

    pub(super) fn calls(&self) -> usize {
        self.asked.lock().unwrap().len()
    }

    async fn goes(way: Way) -> azure_core::Result<AccessToken> {
        let good_for = |text: &'static str, seconds: i64| {
            let until = i64::try_from(NOW).unwrap() + seconds;
            AccessToken::new(text, OffsetDateTime::from_unix_timestamp(until).unwrap())
        };
        let failed = || azure_core::Error::with_message(ErrorKind::Credential, SECRET);
        match way {
            Way::Gives(text, seconds) => Ok(good_for(text, seconds)),
            Way::GivesFor(text, time) => {
                let start =
                    OffsetDateTime::from_unix_timestamp(i64::try_from(NOW).unwrap()).unwrap();
                Ok(AccessToken::new(text, start + time))
            }
            Way::GivesAfter(time, text) => {
                time::sleep(time).await;
                Ok(good_for(text, 3_600))
            }
            Way::GivesOldAfter(time, text) => {
                time::sleep(time).await;
                Ok(good_for(text, 0))
            }
            Way::Fails => Err(failed()),
            Way::FailsAfter(time) => {
                time::sleep(time).await;
                Err(failed())
            }
            Way::Panics => panic::resume_unwind(Box::new(SECRET)),
            Way::PanicsTwice => panic::resume_unwind(Box::new(PanicsWhenDropped)),
            Way::Waits(gates) => {
                gates[0].opens();
                gates[1].is_open().await;
                Ok(good_for("late", 3_600))
            }
            Way::WaitsAndFails(gates) => {
                gates[0].opens();
                gates[1].is_open().await;
                Err(failed())
            }
            Way::Blocks(gate, goes_on) => {
                gate.opens();
                let mut may = goes_on.0.lock().unwrap();
                while !*may {
                    may = goes_on.1.wait(may).unwrap();
                }
                Ok(good_for("late", 3_600))
            }
        }
    }
}

/// The library writes this trait with the macro of `async-trait`. This is what the macro makes of `async fn get_token`.
impl TokenCredential for Scripted {
    fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
        &'this self,
        scopes: &'scopes [&'scope str],
        _options: Option<TokenRequestOptions<'options>>,
    ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
    where
        Self: 'answer,
        'this: 'answer,
        'scopes: 'answer,
        'scope: 'answer,
        'options: 'answer,
    {
        let scopes = scopes.iter().map(|scope| (*scope).to_owned()).collect();
        self.asked.lock().unwrap().push(scopes);
        let mut ways = self.ways.lock().unwrap();
        let way = ways.pop_front().unwrap();
        if ways.is_empty() {
            ways.push_back(way.clone());
        }
        Box::pin(Self::goes(way))
    }
}

/// Grants a wait of ten seconds after each failure, and none before the first try. After three failures, it gives up.
#[derive(Debug, Default)]
pub(super) struct TenSeconds {
    heard: Mutex<Vec<TryResult>>,
}

impl RetryStrategy for TenSeconds {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        match next.failed_tries {
            0 => Some(Duration::ZERO),
            1 | 2 => Some(10 * SECOND),
            _ => None,
        }
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
    }
}

/// Asks as a request does before its first try.
pub(super) async fn token_from(keeper: &TokenKeeper, limit: TimeLimit) -> Result<Token, NotReady> {
    let place = HeldPlace::default();
    keeper.gets(Need::Fresh, &mut None, limit, &place).await
}

/// For the tests of requests: the token is the secret that no error may show, and it is always good.
pub(super) fn keeper_with_the_secret(hub: Arc<StorageMemory>) -> Arc<TokenKeeper> {
    let credential = Scripted::doing(&[Way::Gives(SECRET, 3_600)]);
    let strategy = Arc::<TenSeconds>::default();
    let keeper = TokenKeeper::new(credential, strategy, hub, || Duration::from_secs(NOW));
    Arc::new(keeper)
}

pub(super) fn keeper(credential: &Arc<Scripted>) -> (Arc<TokenKeeper>, Arc<TenSeconds>) {
    let strategy = Arc::<TenSeconds>::default();
    (
        keeper_asking(credential, Arc::clone(&strategy) as _),
        strategy,
    )
}

pub(super) fn keeper_asking(
    credential: &Arc<impl TokenCredential + 'static>,
    strategy: Arc<dyn RetryStrategy>,
) -> Arc<TokenKeeper> {
    let since_1970 = || Duration::from_secs(NOW);
    let credential = Arc::clone(credential) as _;
    Arc::new(TokenKeeper::new(
        credential,
        strategy,
        Arc::default(),
        since_1970,
    ))
}

#[derive(Debug)]
pub(super) enum Odd {
    Refuses,
    Panics,
    /// It lets each try go out, and panics when it hears of its end.
    PanicsAtTheEnd,
}

impl RetryStrategy for Odd {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        match self {
            Self::Refuses => None,
            Self::Panics => panic::resume_unwind(Box::new("of the strategy")),
            Self::PanicsAtTheEnd => Some(Duration::ZERO),
        }
    }

    fn ended(&self, _what: &RetryContext, _result: TryResult) {
        panic::resume_unwind(Box::new("of the strategy"));
    }
}

/// A request with so many seconds left asks for a token.
pub(super) async fn ask(keeper: &TokenKeeper, seconds: u64) -> Result<String, EndReason> {
    let limit = TimeLimit::starting_now(Some(Duration::from_secs(seconds)));
    let text = |token: Token| token.header().to_str().unwrap().to_owned();
    let reason = |why| match why {
        NotReady::NoToken(why) => EndReason::NoToken(why),
        NotReady::StrategyPanicked(panic) => match panic.take() {
            Some(_) => EndReason::StrategyPanicked,
            None => EndReason::NoToken(WhyNoToken::StrategyPanicked),
        },
        NotReady::TimeIsUp => EndReason::TimeIsUp,
    };
    token_from(keeper, limit).await.map(text).map_err(reason)
}

/// Polls it once.
async fn is_pending<T>(mut waiting: Pin<&mut (impl Future<Output = T> + ?Sized)>) -> bool {
    future::poll_fn(|context| Poll::Ready(waiting.as_mut().poll(context).is_pending())).await
}

#[tokio::test(start_paused = true)]
async fn all_that_wait_share_one_fetch() {
    let credential = Scripted::doing(&[Way::GivesAfter(SECOND, "one"), Way::Fails]);
    let (keeper, strategy) = keeper(&credential);
    let mut asking = JoinSet::new();
    for _ in 0..10 {
        let keeper = Arc::clone(&keeper);
        asking.spawn(async move { ask(&keeper, 60).await });
    }
    for token in asking.join_all().await {
        assert_eq!(token.unwrap(), "Bearer one");
    }
    // And one that comes later uses the token that is there.
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer one");
    let asked = credential.asked.lock().unwrap().clone();
    assert_eq!(asked, [["https://storage.azure.com/.default"]]);
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Answered]);
}

#[tokio::test]
async fn a_token_that_has_run_out_is_fetched_once_more_and_taken_as_it_comes() {
    let ways = [
        Way::Gives("old", 0),
        Way::Gives("older", -1),
        Way::Gives("good", 1),
    ];
    let credential = Scripted::doing(&ways);
    let (keeper, _) = keeper(&credential);
    for expected in ["Bearer older", "Bearer good", "Bearer good"] {
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected);
    }
    assert_eq!(credential.calls(), 3);
}

/// The first one that waits sees to the outcome. If it leaves, another one does.
#[tokio::test(start_paused = true)]
async fn one_that_leaves_changes_nothing_for_the_others() {
    let credential = Scripted::doing(&[Way::GivesAfter(10 * SECOND, "one")]);
    let (keeper, _) = keeper(&credential);
    let mut first = Box::pin(ask(&keeper, 240));
    let mut second = Box::pin(ask(&keeper, 60));
    let both = async { tokio::join!(&mut first, &mut second) };
    assert!(time::timeout(SECOND, both).await.is_err());
    drop(first);
    let begun = Instant::now();
    assert_eq!(second.await.unwrap(), "Bearer one");
    assert_eq!(begun.elapsed(), 9 * SECOND);
    assert_eq!(credential.calls(), 1);
}

#[tokio::test]
async fn when_the_last_one_leaves_the_fetch_ends() {
    let gates = Arc::<[Gate; 2]>::default();
    let ways = [Way::Waits(Arc::clone(&gates)), Way::Gives("new", 60)];
    let credential = Scripted::doing(&ways);
    let (keeper, strategy) = keeper(&credential);
    tokio::select! {
        _ = ask(&keeper, 60) => panic!("a token came"),
        () = gates[0].is_open() => {}
    }
    // The credential's future held a share. By itself, it would give up after a minute.
    let is_dropped = async {
        while Arc::strong_count(&gates) > 2 {
            yield_now().await;
        }
    };
    time::timeout(REAL_MINUTE / 2, is_dropped).await.unwrap();
    drop(ways);
    while strategy.heard.lock().unwrap().is_empty() {
        yield_now().await;
    }
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Abandoned]);
    // Nothing of it is left for the next one.
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
}

#[tokio::test(start_paused = true)]
async fn a_wait_that_is_too_long_for_one_ends_only_that_one() {
    let old = Way::Gives("old", 0);
    let ways = [old.clone(), old, Way::Fails, Way::Gives("new", 60)];
    let credential = Scripted::doing(&ways);
    let (keeper, _) = keeper(&credential);
    // The hub has had a token once. So another try is allowed after a failure.
    ask(&keeper, 60).await.unwrap();
    let begun = Instant::now();
    let long = async {
        let token = ask(&keeper, 240).await;
        (token, begun.elapsed())
    };
    let short = async {
        let token = ask(&keeper, 5).await;
        (token, begun.elapsed())
    };
    let (long, short) = tokio::join!(long, short);
    assert_eq!(short, (Err(EndReason::TimeIsUp), Duration::ZERO));
    assert_eq!(long, (Ok("Bearer new".to_owned()), 10 * SECOND));
}

/// It ends as if nobody else had waited: as at its limit, and not without a token.
#[tokio::test(start_paused = true)]
async fn a_wait_that_is_too_long_for_all_ends_each_of_them_at_once() {
    let ways = [Way::Gives("old", 0), Way::Gives("old", 0), Way::Fails];
    let (keeper, _) = keeper(&Scripted::doing(&ways));
    ask(&keeper, 60).await.unwrap();
    let begun = Instant::now();
    let (first, second) = tokio::join!(ask(&keeper, 9), ask(&keeper, 5));
    assert_eq!(first, Err(EndReason::TimeIsUp));
    assert_eq!(second, Err(EndReason::TimeIsUp));
    assert_eq!(begun.elapsed(), Duration::ZERO);
}

/// The strategy's wait is too long for a request. Before that goes on, another one brings a good token, and its limit isn't over yet. So it uses the token,
/// whether the wait was too long for it alone or for all (decision 0144, point 1). Without such a token it would end, as above.
#[tokio::test(start_paused = true)]
async fn one_whose_wait_is_too_long_uses_a_good_token_that_comes_before_it_ends() {
    for is_alone in [true, false] {
        let old = Way::Gives("old", 0);
        let ways = [old.clone(), old, Way::Fails, Way::Gives("new", 60)];
        let (keeper, strategy) = keeper(&Scripted::doing(&ways));
        ask(&keeper, 60).await.unwrap();
        let mut long = Box::pin(ask(&keeper, if is_alone { 240 } else { 9 }));
        let mut short = Box::pin(ask(&keeper, 5));
        assert!(is_pending(long.as_mut()).await);
        assert!(is_pending(short.as_mut()).await);
        // The first fetch, and the wait of ten seconds after the failure. If it was too long for all, the strategy hears that it was abandoned.
        let whole = if is_alone { 3 } else { 4 };
        while strategy.heard.lock().unwrap().len() < whole {
            yield_now().await;
        }
        for _ in 0..10 {
            yield_now().await;
        }
        drop(long);
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
        assert_eq!(short.await.unwrap(), "Bearer new", "{is_alone}");
    }
}

/// The fetch has ended already, since the first one had too little time. It is only that nobody has looked yet.
#[tokio::test(start_paused = true)]
async fn one_that_joins_a_fetch_that_is_over_gets_a_new_one() {
    let old = Way::Gives("old", 0);
    let ways = [old.clone(), old, Way::Fails, Way::Gives("new", 60)];
    let (keeper, strategy) = keeper(&Scripted::doing(&ways));
    ask(&keeper, 60).await.unwrap();
    let mut first = Box::pin(ask(&keeper, 5));
    assert!(is_pending(first.as_mut()).await);
    let begun = Instant::now();
    // The two old tokens, the failure, and the wait that is too long: with that, the end is decided.
    let whole = [
        TryResult::Answered,
        TryResult::Answered,
        TryResult::Failed,
        TryResult::Abandoned,
    ];
    while *strategy.heard.lock().unwrap() != whole {
        yield_now().await;
    }
    let (second, first) = tokio::join!(ask(&keeper, 240), first);
    assert_eq!(second.unwrap(), "Bearer new");
    assert_eq!(first, Err(EndReason::TimeIsUp));
    assert_eq!(begun.elapsed(), Duration::ZERO);
}

/// One that still waits for the outcome of a fetch does not keep it alive for the next request. By the time when it goes on, that one has brought a good
/// token, and so it uses that (decision 0144, point 1).
#[tokio::test]
async fn after_a_fetch_that_failed_the_next_request_begins_a_new_one() {
    let credential = Scripted::doing(&[Way::Fails, Way::Gives("new", 60)]);
    let (keeper, strategy) = keeper(&credential);
    let failed = Err(EndReason::NoToken(WhyNoToken::Failed));
    let mut first = Box::pin(ask(&keeper, 60));
    let mut second = Box::pin(ask(&keeper, 60));
    assert!(is_pending(first.as_mut()).await);
    assert!(is_pending(second.as_mut()).await);
    while strategy.heard.lock().unwrap().is_empty() {
        yield_now().await;
    }
    assert_eq!(first.await, failed);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(second.await.unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 2);
}

/// The token has come, but the strategy has failed. So one request passes that on, and nobody uses the token.
#[tokio::test]
async fn a_token_whose_end_makes_the_strategy_panic_is_not_used() {
    let credential = Scripted::doing(&[Way::Gives("one", 60)]);
    let keeper = keeper_asking(&credential, Arc::new(Odd::PanicsAtTheEnd));
    let passes_it_on = Err(EndReason::StrategyPanicked);
    let other = Err(EndReason::NoToken(WhyNoToken::StrategyPanicked));
    for calls in [1, 2] {
        let (first, second) = tokio::join!(ask(&keeper, 60), ask(&keeper, 60));
        let mut both = [first, second];
        // Either of them can be the one.
        both.sort_by_key(|heard| *heard != passes_it_on);
        assert_eq!(both, [passes_it_on.clone(), other.clone()]);
        assert_eq!(credential.calls(), calls);
    }
}

/// The first one hears of the panic, but ends for another reason in the same moment, such as its limit. So the panic is still there.
#[tokio::test]
async fn a_panic_that_one_does_not_take_goes_to_the_next() {
    let credential = Scripted::doing(&[Way::Fails]);
    let keeper = keeper_asking(&credential, Arc::new(Odd::Panics));
    let mut first = Box::pin(token_from(&keeper, TimeLimit::starting_now(None)));
    let mut second = Box::pin(ask(&keeper, 60));
    assert!(is_pending(first.as_mut()).await);
    assert!(is_pending(second.as_mut()).await);
    assert!(matches!(first.await, Err(NotReady::StrategyPanicked(_))));
    assert_eq!(second.await, Err(EndReason::StrategyPanicked));
}

/// The first one has sent its request with the token already, and storage has refused it, when the second one hears that it came.
#[tokio::test]
async fn a_token_that_was_refused_before_one_hears_of_it_is_fetched_again() {
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Gives("two", 60)]);
    let (keeper, strategy) = keeper(&credential);
    let mut first = Box::pin(token_from(&keeper, TimeLimit::starting_now(None)));
    let mut second = Box::pin(ask(&keeper, 60));
    assert!(is_pending(first.as_mut()).await);
    assert!(is_pending(second.as_mut()).await);
    while strategy.heard.lock().unwrap().is_empty() {
        yield_now().await;
    }
    first.await.unwrap().was_refused();
    assert_eq!(second.await.unwrap(), "Bearer two");
    assert_eq!(credential.calls(), 2);
}

/// Storage has said no to the first token, and that says nothing about the credential's clock. So the second chance is still there.
#[tokio::test]
async fn a_token_that_was_refused_does_not_use_up_the_second_chance() {
    let ways = [("one", 60), ("two", 0), ("three", 60)].map(|(text, good)| Way::Gives(text, good));
    let credential = Scripted::doing(&ways);
    let (keeper, strategy) = keeper(&credential);
    let mut first = Box::pin(token_from(&keeper, TimeLimit::starting_now(None)));
    let mut second = Box::pin(ask(&keeper, 60));
    assert!(is_pending(first.as_mut()).await);
    assert!(is_pending(second.as_mut()).await);
    while strategy.heard.lock().unwrap().is_empty() {
        yield_now().await;
    }
    first.await.unwrap().was_refused();
    assert_eq!(second.await.unwrap(), "Bearer three");
    assert_eq!(credential.calls(), 3);
}

/// Its second token has run out too, and it would go out with that. But another request has brought a good one by the time when it looks.
#[tokio::test]
async fn a_good_token_of_another_one_goes_before_the_second_that_came_too_old() {
    let ways = [("one", 0), ("two", 0), ("three", 60)].map(|(text, good)| Way::Gives(text, good));
    let credential = Scripted::doing(&ways);
    let (keeper, strategy) = keeper(&credential);
    let mut slow = Box::pin(ask(&keeper, 60));
    while strategy.heard.lock().unwrap().len() < 2 {
        assert!(is_pending(slow.as_mut()).await);
        yield_now().await;
    }
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer three");
    assert_eq!(slow.await.unwrap(), "Bearer three");
    assert_eq!(credential.calls(), 3);
}

/// The strategy's question takes longer than the one that waits has time, and then it panics. Nobody else can pass the panic on, so this one does.
#[tokio::test(start_paused = true)]
async fn a_panic_that_nobody_else_can_take_goes_before_the_limit() {
    #[derive(Debug)]
    struct PanicsLate;

    impl RetryStrategy for PanicsLate {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            goes_on(90 * SECOND);
            panic::resume_unwind(Box::new("of the strategy"));
        }
    }

    let keeper = keeper_asking(&Scripted::doing(&[Way::Fails]), Arc::new(PanicsLate));
    assert_eq!(ask(&keeper, 60).await, Err(EndReason::StrategyPanicked));
}

/// Grants every try up to the third one. When it hears that the credential has answered, the only one that waits leaves.
#[derive(Debug, Default)]
struct LeavesAtTheEnd {
    asking: Mutex<Option<Asking>>,
    heard: Mutex<Vec<TryResult>>,
}

struct Asking(Pin<Box<dyn Future<Output = Result<String, EndReason>> + Send>>);

impl fmt::Debug for Asking {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Asking")
    }
}

impl RetryStrategy for LeavesAtTheEnd {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        (next.failed_tries < 3).then_some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
        drop(self.asking.lock().unwrap().take());
    }
}

/// Somebody still waited when the token came, and nobody is left once the strategy has heard of it. So it is not kept, but it was the hub's first
/// one: there are more tries after a failure.
#[tokio::test]
async fn a_token_is_the_first_one_also_if_who_waited_for_it_leaves() {
    let credential = Scripted::doing(&[Way::Gives("one", 60), Way::Fails]);
    let strategy = Arc::<LeavesAtTheEnd>::default();
    let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
    let shared = Arc::clone(&keeper);
    let mut asking = Asking(Box::pin(async move { ask(&shared, 60).await }));
    assert!(is_pending(asking.0.as_mut()).await);
    *strategy.asking.lock().unwrap() = Some(asking);
    while strategy.heard.lock().unwrap().is_empty() {
        yield_now().await;
    }
    // Without an earlier token, there would be no other try.
    let given_up = Err(EndReason::NoToken(WhyNoToken::GivenUp));
    assert_eq!(ask(&keeper, 60).await, given_up);
    assert_eq!(credential.calls(), 4);
    let heard = strategy.heard.lock().unwrap().clone();
    let failed = TryResult::Failed;
    assert_eq!(heard, [TryResult::Answered, failed, failed, failed]);
}

/// What has ended the fetch already counts, and not the panic when the strategy hears of it.
#[tokio::test(start_paused = true)]
async fn a_first_cause_goes_before_a_panic_at_the_end_of_a_fetch() {
    let gates = Arc::<[Gate; 2]>::default();
    for (way, reason) in [
        (Way::Fails, EndReason::NoToken(WhyNoToken::Failed)),
        (Way::Waits(gates), EndReason::TimeIsUp),
    ] {
        let credential = Scripted::doing(&[way]);
        let keeper = keeper_asking(&credential, Arc::new(Odd::PanicsAtTheEnd));
        // Less than the minute after which the gate gives up.
        let both = tokio::join!(ask(&keeper, 30), ask(&keeper, 30));
        assert_eq!(both, (Err(reason), Err(reason)));
        assert_eq!(credential.calls(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn each_one_hears_who_gave_up() {
    let ways = [Way::Gives("old", 0), Way::Gives("old", 0), Way::Fails];
    let credential = Scripted::doing(&ways);
    let (keeper, _) = keeper(&credential);
    ask(&keeper, 60).await.unwrap();
    let given_up = Err(EndReason::NoToken(WhyNoToken::GivenUp));
    let both = tokio::join!(ask(&keeper, 60), ask(&keeper, 60));
    assert_eq!(both, (given_up.clone(), given_up));
    assert_eq!(credential.calls(), 5);

    let refusing = keeper_asking(&credential, Arc::new(Odd::Refuses));
    let refused = Err(EndReason::NoToken(WhyNoToken::Refused));
    let both = tokio::join!(ask(&refusing, 60), ask(&refusing, 60));
    assert_eq!(both, (refused.clone(), refused));
    assert_eq!(credential.calls(), 5);
}

#[tokio::test(start_paused = true)]
async fn without_a_first_token_there_is_no_other_try() {
    let bad = Way::Gives("two\nlines", 60);
    for way in [Way::Fails, Way::Panics, Way::PanicsTwice, bad] {
        let credential = Scripted::doing(&[way]);
        let (keeper, strategy) = keeper(&credential);
        let begun = Instant::now();
        assert_eq!(
            ask(&keeper, 60).await,
            Err(EndReason::NoToken(WhyNoToken::Failed))
        );
        assert_eq!(begun.elapsed(), Duration::ZERO);
        assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Failed]);
        // The next request begins a fetch of its own.
        assert_eq!(
            ask(&keeper, 60).await,
            Err(EndReason::NoToken(WhyNoToken::Failed))
        );
        assert_eq!(credential.calls(), 2);
    }
}

/// Lets the credential go on in every case. If the test fails before, the runtime could not end otherwise.
struct LetsGo(Arc<(Mutex<bool>, Condvar)>);

impl Drop for LetsGo {
    fn drop(&mut self) {
        *self.0.0.lock().unwrap() = true;
        self.0.1.notify_all();
    }
}

/// A program can write its credential so that it blocks its thread. Who waits for it can still leave, and what comes then is not used.
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_credential_that_blocks_its_thread_holds_nobody() {
    let begins = Arc::new(Gate::default());
    let goes_on = Arc::<(Mutex<bool>, Condvar)>::default();
    let ways = [
        Way::Blocks(Arc::clone(&begins), Arc::clone(&goes_on)),
        Way::Fails,
    ];
    let lets_go = LetsGo(Arc::clone(&goes_on));
    let credential = Scripted::doing(&ways);
    let (keeper, strategy) = keeper(&credential);
    {
        let mut asking = pin!(ask(&keeper, 60));
        tokio::select! {
            _ = &mut asking => panic!("a token came"),
            () = begins.is_open() => {}
        }
    }
    let has_heard = async |results: usize| {
        let hears = async {
            while strategy.heard.lock().unwrap().len() < results {
                yield_now().await;
            }
        };
        time::timeout(REAL_MINUTE, hears).await.unwrap();
    };
    has_heard(1).await;
    assert_eq!(*strategy.heard.lock().unwrap(), [TryResult::Abandoned]);
    drop(lets_go);
    drop(ways);
    while Arc::strong_count(&goes_on) > 1 {
        yield_now().await;
    }
    // The late token does not count: neither as one that is held, nor as the first one of the hub, which would allow more tries.
    assert_eq!(
        ask(&keeper, 60).await,
        Err(EndReason::NoToken(WhyNoToken::Failed))
    );
    assert_eq!(credential.calls(), 2);
    // Who waits goes on before the strategy hears of the end, and here on another thread.
    has_heard(2).await;
    let heard = strategy.heard.lock().unwrap().clone();
    assert_eq!(heard, [TryResult::Abandoned, TryResult::Failed]);
}

#[tokio::test]
async fn only_the_refused_token_is_dropped() {
    let ways = [
        Way::Gives("old", 60),
        Way::Gives("new", 60),
        Way::Gives("newest", 60),
    ];
    let credential = Scripted::doing(&ways);
    let (keeper, _) = keeper(&credential);
    let limit = TimeLimit::starting_now(None);
    let old = token_from(&keeper, limit).await.unwrap();
    old.was_refused();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    // Another request went out with the old one, and hears of it only now.
    old.was_refused();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
}

#[test]
fn nothing_prints_a_token() {
    let token = AccessToken::new(SECRET, OffsetDateTime::UNIX_EPOCH);
    let token = Token::of(&token).unwrap();
    assert_eq!(token.header().to_str().unwrap(), format!("Bearer {SECRET}"));
    assert!(token.header().is_sensitive());
    let shown = format!("{token:?} {:?}", token.header());
    assert!(!shown.contains(SECRET), "{shown}");
}

#[test]
fn a_token_is_good_until_the_very_moment_at_which_it_runs_out() {
    let until = OffsetDateTime::from_unix_timestamp(100).unwrap() + Duration::from_millis(900);
    let token = Token::of(&AccessToken::new("one", until)).unwrap();
    assert!(token.is_good(Duration::from_millis(100_899)));
    assert!(!token.is_good(Duration::from_millis(100_900)));
    // Storage can refuse it before that. Then it is no good, but it hasn't run out.
    token.was_refused();
    assert!(!token.is_good(Duration::from_millis(100_899)));
    assert!(!token.has_run_out(Duration::from_millis(100_899)));
    let long_ago = OffsetDateTime::from_unix_timestamp(-1).unwrap();
    let token = Token::of(&AccessToken::new("one", long_ago)).unwrap();
    assert!(!token.is_good(Duration::ZERO));
}
