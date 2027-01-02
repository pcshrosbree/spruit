//! A new token is fetched before the old one runs out (decision 0107), through the keeper and with a program's credential.
//!
//! Tokio's clock is paused, and the machine's clock goes with it. Each test has a thread of its own, and so has each of its clocks.

use std::cell::{Cell, RefCell};
use std::collections::VecDeque;
use std::future::Future;
use std::panic;
use std::pin::{Pin, pin};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex, OnceLock, Weak};
use std::thread;
use std::time::Duration;

use azure_core::http::Url;
use tokio::runtime::Handle;
use tokio::task::yield_now;
use tokio::time::{self, Instant};

use super::asking::{Answer, StillClock, Tries, page_with_one_file, request_with};
use super::file_part_tests::listed;
use super::machine::{goes_on, is_waiting, machine, sets_the_machine_back, starts_the_machine};
use super::server::{Gate, Server, answer, one_file};
use super::token_keeper_tests::{Scripted, Way, ask};
use crate::date_clock::DateClock;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{NotReady, Request, RunningRequest, Sender, start};
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, TryResult};
use crate::storage::container::{Container, KindSender, PageSender, PartSender};
use crate::storage::entry_address::EntryAddress;
use crate::storage::file_part::FilePart;
use crate::storage::held_place::HeldPlace;
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::progress::Progress;
use crate::storage::token::Token;
use crate::storage::token_desk::Need;
use crate::storage::token_keeper::TokenKeeper;

const SECOND: Duration = Duration::from_secs(1);
const MILLISECOND: Duration = Duration::from_millis(1);

thread_local! {
    static LOOKS: Cell<u32> = const { Cell::new(0) };
}

/// One look of a request that has no token yet.
async fn token_for(
    keeper: &TokenKeeper,
    need: Need,
    limit: TimeLimit,
    place: &HeldPlace,
) -> Result<Token, NotReady> {
    keeper.gets(need, &mut None, limit, place).await
}

async fn token(keeper: &TokenKeeper, need: Need, limit: TimeLimit) -> Result<Token, NotReady> {
    token_for(keeper, need, limit, &HeldPlace::default()).await
}

/// One that is a millisecond further at each look.
fn machine_that_never_stands_still() -> Duration {
    LOOKS.set(LOOKS.get() + 1);
    machine() + LOOKS.get() * MILLISECOND
}

/// Grants these waits one after the other, and then none. It notes what it hears.
#[derive(Debug, Default)]
struct Noting {
    waits: Mutex<VecDeque<Duration>>,
    /// At each question for a wait, and at each one after it.
    left: Mutex<Vec<Option<u64>>>,
    heard: Mutex<Vec<TryResult>>,
    /// The number of the request at each question for a wait.
    numbers: Mutex<Vec<u64>>,
    /// How long it takes to hear of an end.
    ended_takes: Duration,
    /// How long it takes to let a try go.
    may_send_takes: Duration,
}

impl Noting {
    fn granting(waits: &[Duration]) -> Arc<Self> {
        Arc::new(Self {
            waits: Mutex::new(waits.iter().copied().collect()),
            ..Self::default()
        })
    }

    /// It never holds anything back.
    fn willing() -> Arc<Self> {
        Self::granting(&[Duration::ZERO; 20])
    }

    fn heard(&self) -> Vec<TryResult> {
        self.heard.lock().unwrap().clone()
    }

    fn notes(&self, next: &RetryContext) {
        let left = next.time_left.map(|left| left.as_secs());
        self.left.lock().unwrap().push(left);
    }
}

impl RetryStrategy for Noting {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        self.notes(next);
        self.numbers.lock().unwrap().push(next.request_number);
        self.waits.lock().unwrap().pop_front()
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        self.notes(next);
        if !self.may_send_takes.is_zero() {
            goes_on(self.may_send_takes);
        }
        true
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
        if !self.ended_takes.is_zero() {
            goes_on(self.ended_takes);
        }
    }
}

fn keeper(
    credential: &Arc<Scripted>,
    strategy: &Arc<impl RetryStrategy + 'static>,
) -> Arc<TokenKeeper> {
    keeper_by(credential, strategy, machine)
}

fn keeper_by(
    credential: &Arc<Scripted>,
    strategy: &Arc<impl RetryStrategy + 'static>,
    machine: DateClock,
) -> Arc<TokenKeeper> {
    starts_the_machine();
    LOOKS.set(0);
    let credential = Arc::clone(credential) as _;
    let strategy = Arc::clone(strategy) as _;
    Arc::new(TokenKeeper::new(
        credential,
        strategy,
        Arc::default(),
        machine,
    ))
}

/// It holds a token for 200 seconds more. The pause after that one is over, and no more than this has happened.
async fn keeper_with_an_old_token(
    then: &[Way],
    strategy: &Arc<impl RetryStrategy + 'static>,
) -> (Arc<TokenKeeper>, Arc<Scripted>) {
    let ways: Vec<_> = [&[Way::Gives("old", 230)], then].concat();
    let credential = Scripted::doing(&ways);
    let keeper = keeper(&credential, strategy);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    time::advance(30 * SECOND).await;
    (keeper, credential)
}

/// For the strategy, each fetch is a request of its own.
#[tokio::test(start_paused = true)]
async fn each_fetch_has_a_number_of_its_own() {
    let strategy = Noting::willing();
    let ways = [
        Way::Gives("older", 0),
        Way::Gives("old", 0),
        Way::Fails,
        Way::Gives("new", 3_600),
    ];
    let keeper = keeper(&Scripted::doing(&ways), &strategy);
    for expected in ["Bearer old", "Bearer new"] {
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected);
    }
    // The third one had two tries.
    let numbers = strategy.numbers.lock().unwrap().clone();
    let [first, second, third, again] = numbers[..] else {
        panic!("{numbers:?}");
    };
    assert_ne!(first, second);
    assert_ne!(second, third);
    assert_eq!(third, again);
}

/// Longer than anybody waits here.
fn never() -> Way {
    Way::GivesAfter(10_000 * SECOND, "late")
}

#[tokio::test(start_paused = true)]
async fn an_attempt_brings_a_new_token_while_the_old_one_is_good() {
    let strategy = Noting::willing();
    let (keeper, credential) =
        keeper_with_an_old_token(&[Way::GivesAfter(SECOND, "new")], &strategy).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 2);
    // It has an hour. Nobody asks for another one.
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 2);
}

/// A credential with a store of its own can give the same token until its last minutes. That is an answer, and no failure: a circuit breaker must not
/// open because of it. The next attempt comes 30 seconds later.
#[tokio::test(start_paused = true)]
async fn the_same_token_again_is_an_answer() {
    let strategy = Noting::willing();
    let same = Way::Gives("old", 230);
    let ways = [same.clone(), same, Way::Gives("new", 3_600)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    for calls in [2, 3] {
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
        // The pause holds.
        time::advance(30 * SECOND - MILLISECOND).await;
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
        assert_eq!(credential.calls(), calls);
        time::advance(MILLISECOND).await;
    }
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(strategy.heard(), [TryResult::Answered; 4]);
}

#[tokio::test(start_paused = true)]
async fn an_attempt_is_cut_off_after_thirty_seconds() {
    let strategy = Noting::willing();
    let (keeper, credential) = keeper_with_an_old_token(&[never()], &strategy).await;
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(begun.elapsed(), 30 * SECOND);
    assert_eq!(strategy.heard(), [TryResult::Answered, TryResult::Failed]);
    // The next attempt begins 30 seconds later at the earliest, and nobody waits until then.
    time::advance(30 * SECOND - MILLISECOND).await;
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(begun.elapsed(), Duration::ZERO);
    assert_eq!(credential.calls(), 2);
    time::advance(MILLISECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(credential.calls(), 3);
}

/// The strategy would grant more tries. One has to do.
#[tokio::test(start_paused = true)]
async fn one_failure_is_enough_while_the_old_token_is_good() {
    let strategy = Noting::willing();
    let (keeper, credential) = keeper_with_an_old_token(&[Way::Fails], &strategy).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(credential.calls(), 2);
    assert_eq!(strategy.heard(), [TryResult::Answered, TryResult::Failed]);
}

/// Everything stood still, and when somebody looks, the limit is over too. The attempt has failed all the same, and the pause begins.
#[tokio::test(start_paused = true)]
async fn an_attempt_has_failed_also_if_the_limit_is_over_by_then() {
    let strategy = Noting::willing();
    let ways = [Way::FailsAfter(20 * SECOND)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 40).await }
    });
    while credential.calls() < 2 {
        yield_now().await;
    }
    goes_on(45 * SECOND);
    assert!(asking.await.unwrap().is_err());
    assert_eq!(strategy.heard(), [TryResult::Answered, TryResult::Failed]);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(credential.calls(), 2);
}

/// Nobody has acted on the end of the 30 seconds by then, however late that is. So the attempt was given up, and no pause begins.
#[tokio::test(start_paused = true)]
async fn a_cancellation_that_is_acted_on_first_counts() {
    let late = [(30 * SECOND, true), (45 * SECOND, true)];
    // The timer has fired, and the fetch has not run since.
    let in_time = [(30 * SECOND, false)];
    for (after, timer_is_late) in late.into_iter().chain(in_time) {
        let strategy = Noting::willing();
        let ways = [never(), Way::Gives("new", 3_600)];
        let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
        let mut asking = Box::pin(ask(&keeper, 60));
        while credential.calls() < 2 {
            tokio::select! {
                biased;
                _ = &mut asking => panic!("nothing has come"),
                () = yield_now() => {}
            }
        }
        if timer_is_late {
            goes_on(after);
        } else {
            time::advance(after).await;
        }
        drop(asking);
        time::sleep(MILLISECOND).await;
        let heard = [TryResult::Answered, TryResult::Abandoned];
        assert_eq!(strategy.heard(), heard, "{after:?} {timer_is_late}");
        assert_eq!(
            ask(&keeper, 60).await.unwrap(),
            "Bearer new",
            "{after:?} {timer_is_late}"
        );
    }
}

/// The 30 seconds and the limit are both over when somebody looks. What ended first counts for the strategy, and the pause goes with it.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_of_what_ended_first() {
    // The limit ends 40 or 25 seconds after the try has gone out.
    for (may_send_takes, result, then) in [
        (Duration::ZERO, TryResult::Failed, "Bearer old"),
        (15 * SECOND, TryResult::Abandoned, "Bearer new"),
        // Both at once.
        (10 * SECOND, TryResult::Abandoned, "Bearer new"),
    ] {
        let strategy = Arc::new(Noting {
            waits: Mutex::new([Duration::ZERO; 20].into()),
            may_send_takes,
            ..Noting::default()
        });
        let ways = [never(), Way::Gives("new", 3_600)];
        let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
        let asking = tokio::spawn({
            let keeper = Arc::clone(&keeper);
            async move { ask(&keeper, 40).await }
        });
        while credential.calls() < 2 {
            yield_now().await;
        }
        goes_on(45 * SECOND);
        let outcome = asking.await.unwrap();
        assert_eq!(outcome, Err(EndReason::TimeIsUp), "{result:?}");
        assert_eq!(strategy.heard(), [TryResult::Answered, result]);
        assert_eq!(ask(&keeper, 60).await.unwrap(), then, "{result:?}");
    }
}

/// The limit ended first, then the 30 seconds, and what the credential says comes after both. It is seen before anything else, and counts for
/// nothing: no answer, no failure and no pause.
#[tokio::test(start_paused = true)]
async fn what_comes_after_the_limit_and_the_thirty_seconds_counts_for_nothing() {
    for fails in [false, true] {
        let gates = Arc::<[Gate; 2]>::default();
        let strategy = Arc::new(Noting {
            waits: Mutex::new([Duration::ZERO; 20].into()),
            may_send_takes: 15 * SECOND,
            ..Noting::default()
        });
        let waits = if fails {
            Way::WaitsAndFails(Arc::clone(&gates))
        } else {
            Way::Waits(Arc::clone(&gates))
        };
        let ways = [waits, Way::Gives("new", 3_600)];
        let (keeper, _) = keeper_with_an_old_token(&ways, &strategy).await;
        let asking = tokio::spawn({
            let keeper = Arc::clone(&keeper);
            async move { ask(&keeper, 40).await }
        });
        gates[0].is_open().await;
        gates[1].opens();
        // The limit was over after 25 of them.
        goes_on(32 * SECOND);
        let outcome = asking.await.unwrap();
        assert_eq!(outcome, Err(EndReason::TimeIsUp), "{fails}");
        let heard = [TryResult::Answered, TryResult::Abandoned];
        assert_eq!(strategy.heard(), heard, "{fails}");
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new", "{fails}");
    }
}

/// Nobody has acted on the end of the limit when the token comes. For the strategy, the credential has answered, and the next request has the
/// token. It doesn't save the one whose time is up (decision 0126, point 7).
#[tokio::test(start_paused = true)]
async fn a_token_that_comes_after_the_limit_is_there_for_the_next_one() {
    let gates = Arc::<[Gate; 2]>::default();
    let strategy = Noting::willing();
    let credential = Scripted::doing(&[Way::Waits(Arc::clone(&gates))]);
    let keeper = keeper(&credential, &strategy);
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 10).await }
    });
    gates[0].is_open().await;
    gates[1].opens();
    goes_on(11 * SECOND);
    assert_eq!(asking.await.unwrap(), Err(EndReason::TimeIsUp));
    assert_eq!(strategy.heard(), [TryResult::Answered]);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer late");
    assert_eq!(credential.calls(), 1);
}

/// The last one leaves while the strategy is asked whether the try may go. Nobody asks the credential for nothing.
#[tokio::test(start_paused = true)]
async fn no_try_goes_out_if_the_last_one_leaves_while_the_strategy_is_asked() {
    type Asking = Pin<Box<dyn Future<Output = ()> + Send>>;

    #[derive(Default)]
    struct Leaving {
        asking: Mutex<Option<Asking>>,
        heard: Mutex<Vec<TryResult>>,
    }
    impl std::fmt::Debug for Leaving {
        fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            formatter.write_str("Leaving")
        }
    }
    impl RetryStrategy for Leaving {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, _next: &RetryContext) -> bool {
            let asking = self.asking.lock().unwrap().take();
            drop(asking);
            true
        }

        fn ended(&self, _what: &RetryContext, result: TryResult) {
            self.heard.lock().unwrap().push(result);
        }
    }

    let strategy = Arc::new(Leaving::default());
    let credential = Scripted::doing(&[never()]);
    let keeper = keeper(&credential, &strategy);
    let mut asking: Asking = Box::pin(async move {
        drop(ask(&keeper, 60).await);
    });
    assert!(is_waiting(asking.as_mut()));
    *strategy.asking.lock().unwrap() = Some(asking);
    time::sleep(MILLISECOND).await;
    assert!(strategy.asking.lock().unwrap().is_none());
    let heard = strategy.heard.lock().unwrap().clone();
    assert_eq!(heard, [TryResult::Abandoned]);
    assert_eq!(credential.calls(), 0);
}

/// A wait of a second is held back, although it would fit. Nothing has gone out, so there is no pause.
#[tokio::test(start_paused = true)]
async fn a_strategy_that_wants_to_wait_gets_no_attempt() {
    let strategy = Noting::granting(&[Duration::ZERO, SECOND, SECOND]);
    let (keeper, credential) = keeper_with_an_old_token(&[Way::Fails], &strategy).await;
    for _ in 0..2 {
        let begun = Instant::now();
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
        assert_eq!(begun.elapsed(), Duration::ZERO);
    }
    assert_eq!(credential.calls(), 1);
    assert_eq!(
        strategy.heard(),
        [
            TryResult::Answered,
            TryResult::Abandoned,
            TryResult::Abandoned
        ]
    );
}

/// From then on, the old one is no way out. The same call goes on, past the 30 seconds.
#[tokio::test(start_paused = true)]
async fn an_attempt_goes_on_if_the_old_token_runs_out_or_is_refused() {
    for is_refused in [false, true] {
        let strategy = Noting::willing();
        let (keeper, credential) =
            keeper_with_an_old_token(&[Way::GivesAfter(40 * SECOND, "new")], &strategy).await;
        let limit = TimeLimit::starting_now(None);
        let old = token(&keeper, Need::Good, limit).await.unwrap();
        if !is_refused {
            time::advance(175 * SECOND).await;
        }
        let begun = Instant::now();
        let asking = ask(&keeper, 60);
        let refusing = async {
            time::sleep(20 * SECOND).await;
            if is_refused {
                old.was_refused();
            }
        };
        let (token, ()) = tokio::join!(asking, refusing);
        assert_eq!(token.unwrap(), "Bearer new");
        assert_eq!(begun.elapsed(), 40 * SECOND);
        assert_eq!(credential.calls(), 2);
        assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
    }
}

/// The old token runs out at the very tick at which the attempt would be cut off, or one later.
#[tokio::test(start_paused = true)]
async fn an_attempt_goes_on_if_the_old_token_runs_out_with_it() {
    for (more, expected) in [(Duration::ZERO, "Bearer new"), (MILLISECOND, "Bearer old")] {
        let strategy = Noting::willing();
        let (keeper, _) =
            keeper_with_an_old_token(&[Way::GivesAfter(31 * SECOND, "new")], &strategy).await;
        time::advance(170 * SECOND - more).await;
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected, "{more:?}");
    }
}

/// It has become a fetch like any other: a failure is the first failed try, and the strategy decides about the next one.
#[tokio::test(start_paused = true)]
async fn an_attempt_that_is_needed_by_now_is_tried_again() {
    let strategy = Noting::granting(&[Duration::ZERO, Duration::ZERO, 10 * SECOND]);
    let ways = [Way::FailsAfter(20 * SECOND), Way::Gives("new", 3_600)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    time::advance(190 * SECOND).await;
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(begun.elapsed(), 30 * SECOND);
    assert_eq!(credential.calls(), 3);
    assert_eq!(
        strategy.heard(),
        [TryResult::Answered, TryResult::Failed, TryResult::Answered]
    );
}

#[tokio::test(start_paused = true)]
async fn a_token_that_comes_after_thirty_seconds_changes_nothing() {
    for (after, expected) in [
        (30 * SECOND - MILLISECOND, "Bearer new"),
        (30 * SECOND + MILLISECOND, "Bearer old"),
    ] {
        let strategy = Noting::willing();
        let (keeper, _) =
            keeper_with_an_old_token(&[Way::GivesAfter(after, "new")], &strategy).await;
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected, "{after:?}");
        // What came of the call that was given up changes nothing.
        time::advance(SECOND).await;
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected, "{after:?}");
    }
}

/// The fetch runs again only after the 30 seconds, but the token had come before their end.
#[tokio::test(start_paused = true)]
async fn a_token_that_came_in_time_counts_however_late_it_is_seen() {
    let gates = Arc::<[Gate; 2]>::default();
    let strategy = Noting::willing();
    let ways = [Way::Waits(Arc::clone(&gates))];
    let (keeper, _) = keeper_with_an_old_token(&ways, &strategy).await;
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 60).await }
    });
    gates[0].is_open().await;
    time::advance(29 * SECOND).await;
    // The credential's task runs first, then this one, and then the fetch.
    gates[1].opens();
    tokio::spawn(async { goes_on(2 * SECOND) });
    assert_eq!(asking.await.unwrap().unwrap(), "Bearer late");
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
}

/// The token and the timer are both there when the fetch runs again. The token came in time, so it counts.
#[tokio::test(start_paused = true)]
async fn a_token_that_came_in_time_goes_before_the_timer() {
    let strategy = Noting::willing();
    let ways = [Way::GivesAfter(30 * SECOND - MILLISECOND, "new")];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 60).await }
    });
    while credential.calls() < 2 {
        yield_now().await;
    }
    // Both timers fire before any task runs, the credential's first.
    time::advance(30 * SECOND).await;
    assert_eq!(asking.await.unwrap().unwrap(), "Bearer new");
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
}

/// The first try saw the old token run out. The machine's clock is set back before the second one, by which the old one would be good again. The
/// second try is needed all the same, and has more than 30 seconds.
#[tokio::test(start_paused = true)]
async fn a_second_try_is_not_cut_off_if_the_machines_clock_is_set_back() {
    let strategy = Noting::granting(&[Duration::ZERO, Duration::ZERO, 10 * SECOND]);
    let ways = [
        Way::FailsAfter(20 * SECOND),
        Way::GivesAfter(40 * SECOND, "new"),
    ];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    time::advance(190 * SECOND).await;
    let begun = Instant::now();
    let setting = async {
        time::sleep(25 * SECOND).await;
        sets_the_machine_back(120 * SECOND);
    };
    let (token, ()) = tokio::join!(ask(&keeper, 120), setting);
    assert_eq!(token.unwrap(), "Bearer new");
    assert_eq!(begun.elapsed(), 70 * SECOND);
    assert_eq!(credential.calls(), 3);
    assert_eq!(
        strategy.heard(),
        [TryResult::Answered, TryResult::Failed, TryResult::Answered]
    );
}

/// The same, but the second try fails too, and the strategy gives up. The old token is used, and nothing is fetched until 30 seconds after that try.
#[tokio::test(start_paused = true)]
async fn a_token_that_is_good_again_is_used_and_a_pause_follows() {
    let strategy = Noting::granting(&[Duration::ZERO, Duration::ZERO, 10 * SECOND]);
    let ways = [Way::FailsAfter(20 * SECOND), Way::FailsAfter(5 * SECOND)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    time::advance(190 * SECOND).await;
    let begun = Instant::now();
    let setting = async {
        time::sleep(25 * SECOND).await;
        sets_the_machine_back(120 * SECOND);
    };
    let (token, ()) = tokio::join!(ask(&keeper, 120), setting);
    assert_eq!(token.unwrap(), "Bearer old");
    assert_eq!(begun.elapsed(), 35 * SECOND);
    let asked = || strategy.numbers.lock().unwrap().len();
    assert_eq!(asked(), 4);
    time::advance(30 * SECOND - MILLISECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(asked(), 4);
    time::advance(MILLISECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
    assert_eq!(asked(), 5);
    assert_eq!(credential.calls(), 3);
}

/// The same during the first try: a request that joins sees the old token run out, and then the machine's clock is set back. The try is needed since
/// then, so it isn't cut off after 30 seconds.
#[tokio::test(start_paused = true)]
async fn a_needed_try_is_not_cut_off_if_the_machines_clock_is_set_back() {
    let strategy = Noting::willing();
    let ways = [Way::GivesAfter(40 * SECOND, "new")];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    time::advance(185 * SECOND).await;
    let begun = Instant::now();
    let joins = async {
        time::sleep(16 * SECOND).await;
        ask(&keeper, 120).await
    };
    let setting = async {
        time::sleep(20 * SECOND).await;
        sets_the_machine_back(60 * SECOND);
    };
    let (first, second, ()) = tokio::join!(ask(&keeper, 120), joins, setting);
    assert_eq!([first.unwrap(), second.unwrap()], ["Bearer new"; 2]);
    assert_eq!(begun.elapsed(), 40 * SECOND);
    assert_eq!(credential.calls(), 2);
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
}

/// The program's threads stood still, so the token is seen before the timer. What counts is when it came.
#[tokio::test(start_paused = true)]
async fn a_token_that_came_too_late_is_late_also_if_it_is_seen_first() {
    for (after, expected, result) in [
        (30 * SECOND, "Bearer late", TryResult::Answered),
        (30 * SECOND + MILLISECOND, "Bearer old", TryResult::Failed),
    ] {
        let gates = Arc::<[Gate; 2]>::default();
        let strategy = Noting::willing();
        let ways = [Way::Waits(Arc::clone(&gates))];
        let (keeper, _) = keeper_with_an_old_token(&ways, &strategy).await;
        let asking = tokio::spawn({
            let keeper = Arc::clone(&keeper);
            async move { ask(&keeper, 60).await }
        });
        gates[0].is_open().await;
        // The credential's task is woken first, and then the clock goes on. It runs before the timer can tell anybody.
        gates[1].opens();
        goes_on(after);
        assert_eq!(asking.await.unwrap().unwrap(), expected, "{after:?}");
        assert_eq!(strategy.heard(), [TryResult::Answered, result], "{after:?}");
    }
}

/// By the end of the 30 seconds, the old one had run out. So the attempt was needed, and it had no end there.
#[tokio::test(start_paused = true)]
async fn a_token_that_comes_late_counts_if_the_old_one_had_run_out_by_then() {
    let gates = Arc::<[Gate; 2]>::default();
    let strategy = Noting::willing();
    let ways = [Way::Waits(Arc::clone(&gates))];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    // The old one has 20 seconds left.
    time::advance(180 * SECOND).await;
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 60).await }
    });
    gates[0].is_open().await;
    gates[1].opens();
    goes_on(31 * SECOND);
    assert_eq!(asking.await.unwrap().unwrap(), "Bearer late");
    assert_eq!(credential.calls(), 2);
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
}

/// The old token was good for all of the 30 seconds, and has run out since. The timer is late, and so is everybody else. No good token is left to go on with,
/// so the attempt goes on, and what it brings after 33 seconds counts (decision 0152, point 3).
#[tokio::test(start_paused = true)]
async fn an_attempt_whose_timer_is_late_goes_on_if_the_old_token_has_run_out() {
    let strategy = Noting::willing();
    let ways = [Way::GivesAfter(33 * SECOND, "new")];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    // The old one has 30.5 seconds left.
    time::advance(169_500 * MILLISECOND).await;
    let asking = tokio::spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 60).await }
    });
    while credential.calls() < 2 {
        yield_now().await;
    }
    goes_on(31 * SECOND);
    assert_eq!(asking.await.unwrap().unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 2);
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);
}

/// The token has less than five minutes. The next attempt counts from when it came, and not from when the strategy had heard of it.
#[tokio::test(start_paused = true)]
async fn the_pause_counts_from_when_the_credential_gave_the_token() {
    let strategy = Arc::new(Noting {
        waits: Mutex::new([Duration::ZERO; 5].into()),
        ended_takes: 20 * SECOND,
        ..Noting::default()
    });
    let credential = Scripted::doing(&[Way::Gives("one", 200), Way::Gives("two", 3_600)]);
    let keeper = keeper(&credential, &strategy);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer one");
    time::advance(10 * SECOND - MILLISECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer one");
    time::advance(MILLISECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer two");
}

/// Decision 0107, point 7. The old token is good, and the program hears of its mistake all the same.
#[tokio::test(start_paused = true)]
async fn a_panic_about_an_attempt_comes_out() {
    #[derive(Debug, Default)]
    struct Second(Mutex<u32>);

    impl RetryStrategy for Second {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            let mut asked = self.0.lock().unwrap();
            *asked += 1;
            if *asked > 1 {
                drop(asked);
                panic::resume_unwind(Box::new("of the strategy"));
            }
            Some(Duration::ZERO)
        }
    }

    let strategy = Arc::<Second>::default();
    let (keeper, credential) = keeper_with_an_old_token(&[Way::Fails], &strategy).await;
    assert_eq!(ask(&keeper, 60).await, Err(EndReason::StrategyPanicked));
    assert_eq!(credential.calls(), 1);
}

/// What the strategy has panicked with, and nobody has taken, since the request leaves after it was told. When it is dropped, it asks the same keeper
/// for a token, so that must not happen under the lock of the desk, nor under that of the request.
///
/// Outside the runtime it goes on the spot, and only there it can tell who holds a lock. Inside, it goes in a thread of its own.
#[test]
fn what_a_panic_leaves_behind_may_ask_for_a_token() {
    struct Known {
        runtime: Handle,
        goes_on_the_spot: bool,
        keeper: OnceLock<Weak<TokenKeeper>>,
        /// Of the request that leaves last.
        place: HeldPlace,
        panics: Gate,
        drops: AtomicUsize,
    }

    struct Asks(Arc<Known>);

    impl Drop for Asks {
        fn drop(&mut self) {
            let keeper = self.0.keeper.get().unwrap().upgrade().unwrap();
            if self.0.goes_on_the_spot {
                assert!(!self.0.place.is_locked() && !keeper.desk().is_locked());
            }
            {
                let _there = self.0.runtime.enter();
                let mut asking = pin!(ask(&keeper, 60));
                assert!(is_waiting(asking.as_mut()));
            }
            self.0.drops.fetch_add(1, Ordering::SeqCst);
        }
    }

    struct Panics(Arc<Known>);

    impl std::fmt::Debug for Panics {
        fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            formatter.write_str("Panics")
        }
    }

    impl RetryStrategy for Panics {
        /// All tasks of the fetch wait for something when this is over.
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(SECOND)
        }

        fn may_send(&self, _next: &RetryContext) -> bool {
            self.0.panics.opens();
            panic::resume_unwind(Box::new(Asks(Arc::clone(&self.0))));
        }
    }

    for goes_on_the_spot in [true, false] {
        let runtime = paused_runtime();
        let known = Arc::new(Known {
            runtime: runtime.handle().clone(),
            goes_on_the_spot,
            keeper: OnceLock::new(),
            place: HeldPlace::default(),
            panics: Gate::default(),
            drops: AtomicUsize::default(),
        });
        let strategy = Arc::new(Panics(Arc::clone(&known)));
        let keeper = keeper(&Scripted::doing(&[Way::Fails]), &strategy);
        known.keeper.set(Arc::downgrade(&keeper)).unwrap();
        // By the runtime's clock.
        let limit = runtime.block_on(async { TimeLimit::starting_now(Some(60 * SECOND)) });
        let mut asking = Box::pin(token_for(&keeper, Need::Fresh, limit, &known.place));
        runtime.block_on(async {
            assert!(is_waiting(asking.as_mut()));
            known.panics.is_open().await;
        });
        assert_eq!(known.drops.load(Ordering::SeqCst), 0);
        if goes_on_the_spot {
            drop(asking);
        } else {
            let _there = runtime.enter();
            drop(asking);
            // The paused clock waits for the other thread.
            runtime.block_on(time::sleep(SECOND));
        }
        assert_eq!(known.drops.load(Ordering::SeqCst), 1);
    }
}

/// The strategy has panicked, and hears how its wait has ended. One that asks just then has nothing to do with that.
#[tokio::test(start_paused = true)]
async fn one_that_asks_while_the_strategy_hears_of_the_end_gets_a_new_fetch() {
    type Asking = Pin<Box<dyn Future<Output = Result<String, EndReason>> + Send>>;

    #[derive(Default)]
    struct PanicsOnce {
        has_panicked: OnceLock<()>,
        next: Mutex<Option<Asking>>,
    }

    impl std::fmt::Debug for PanicsOnce {
        fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
            formatter.write_str("PanicsOnce")
        }
    }

    impl RetryStrategy for PanicsOnce {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn may_send(&self, _next: &RetryContext) -> bool {
            if self.has_panicked.set(()).is_ok() {
                panic::resume_unwind(Box::new("once"));
            }
            true
        }

        fn ended(&self, _what: &RetryContext, result: TryResult) {
            if result == TryResult::Abandoned {
                let mut next = self.next.lock().unwrap();
                assert!(is_waiting(next.as_mut().unwrap().as_mut()));
            }
        }
    }

    let strategy = Arc::new(PanicsOnce::default());
    let keeper = keeper(&Scripted::doing(&[Way::Gives("new", 3_600)]), &strategy);
    let next = Arc::clone(&keeper);
    *strategy.next.lock().unwrap() = Some(Box::pin(async move { ask(&next, 60).await }));
    let first = ask(&keeper, 60).await;
    assert_eq!(first, Err(EndReason::StrategyPanicked));
    let next = strategy.next.lock().unwrap().take().unwrap();
    assert_eq!(next.await.unwrap(), "Bearer new");
}

/// While the longest wait goes on, the one with the most time leaves. The strategy hears the time of those that are left.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_the_longest_time_that_any_of_them_has_at_each_question() {
    let zero = Duration::ZERO;
    let strategy = Noting::granting(&[zero, zero, zero, 10 * SECOND, 10 * SECOND]);
    let ways = [
        Way::Gives("old", 0),
        Way::Gives("old", 0),
        Way::Fails,
        Way::Fails,
        Way::Gives("new", 3_600),
    ];
    let credential = Scripted::doing(&ways);
    let keeper = keeper(&credential, &strategy);
    ask(&keeper, 60).await.unwrap();
    let begun = Instant::now();
    let long = time::timeout(5 * SECOND, ask(&keeper, 240));
    let (long, short) = tokio::join!(long, ask(&keeper, 40));
    assert!(long.is_err());
    assert_eq!(short.unwrap(), "Bearer new");
    assert_eq!(begun.elapsed(), 20 * SECOND);
    let left = strategy.left.lock().unwrap().clone();
    let expected = [60, 60, 60, 60, 240, 240, 240, 30, 30, 20].map(Some);
    assert_eq!(left, expected);
}

/// Those that wait already have the time for it.
#[tokio::test(start_paused = true)]
async fn one_that_asks_in_a_wait_that_is_too_long_for_it_ends_at_once() {
    let zero = Duration::ZERO;
    let strategy = Noting::granting(&[zero, zero, zero, 10 * SECOND]);
    let old = Way::Gives("old", 0);
    let ways = [old.clone(), old, Way::Fails, Way::Gives("new", 3_600)];
    let credential = Scripted::doing(&ways);
    let keeper = keeper(&credential, &strategy);
    ask(&keeper, 60).await.unwrap();
    let short = async {
        time::sleep(SECOND).await;
        let begun = Instant::now();
        let limit = TimeLimit::starting_now(Some(5 * SECOND));
        let outcome = token(&keeper, Need::Fresh, limit).await;
        assert!(matches!(outcome, Err(NotReady::TimeIsUp)));
        assert_eq!(begun.elapsed(), Duration::ZERO);
    };
    let (long, ()) = tokio::join!(ask(&keeper, 60), short);
    assert_eq!(long.unwrap(), "Bearer new");
}

/// The limit of the only one that waits ends with the 30 seconds. The program's threads stand still, and a second later another request asks.
/// It wasn't there when the 30 seconds were over, so the attempt was given up. The late one gets an attempt of its own, and no pause.
#[tokio::test(start_paused = true)]
async fn one_that_asks_after_the_thirty_seconds_gets_an_attempt_of_its_own() {
    for limit in [Some(60 * SECOND), None] {
        let strategy = Noting::willing();
        let ways = [never(), Way::Gives("new", 3_600)];
        let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
        let asks = |left| Box::pin(token(&keeper, Need::Fresh, TimeLimit::starting_now(left)));
        let mut first = asks(Some(30 * SECOND + MILLISECOND));
        assert!(is_waiting(first.as_mut()));
        time::advance(MILLISECOND).await;
        while credential.calls() < 2 {
            yield_now().await;
        }
        goes_on(31 * SECOND);
        let begun = Instant::now();
        let late = asks(limit).await.unwrap();
        assert_eq!(late.header(), "Bearer new");
        assert_eq!(begun.elapsed(), Duration::ZERO);
        assert_eq!(credential.calls(), 3);
        assert_eq!(
            strategy.heard(),
            [
                TryResult::Answered,
                TryResult::Abandoned,
                TryResult::Answered
            ]
        );
        assert!(matches!(first.await, Err(NotReady::TimeIsUp)));
    }
}

/// The fetch has ended without a token, or the strategy has given up, while the request had time left. The program's threads stand still, and its limit
/// is over when it hears of that.
#[tokio::test(start_paused = true)]
async fn that_no_token_comes_goes_before_the_limit() {
    let cases = [
        (vec![Duration::ZERO], WhyNoToken::Failed),
        (vec![], WhyNoToken::Refused),
    ];
    for (waits, expected) in cases {
        let strategy = Noting::granting(&waits);
        let credential = Scripted::doing(&[Way::Fails]);
        let keeper = keeper(&credential, &strategy);
        let limit = TimeLimit::starting_now(Some(5 * SECOND));
        let mut asking = Box::pin(token(&keeper, Need::Fresh, limit));
        assert!(is_waiting(asking.as_mut()));
        time::advance(SECOND).await;
        while strategy.heard().len() < waits.len() || strategy.left.lock().unwrap().is_empty() {
            yield_now().await;
        }
        goes_on(5 * SECOND);
        let outcome = asking.await;
        let is_right = matches!(&outcome, Err(NotReady::NoToken(why)) if *why == expected);
        assert!(is_right, "{expected:?}: {outcome:?}");
    }
}

/// A request that waits for its token, as the program holds it. Nothing is sent before that comes, so the address leads nowhere.
fn asking(keeper: &Arc<TokenKeeper>, what: &str) -> Box<dyn Send> {
    fn starts<S: Sender>(sender: S) -> Box<dyn Send> {
        let request = Request {
            number: 0,
            kind: RequestKind::ReadFile,
            limit: Some(60 * SECOND),
        };
        Box::new(
            start(
                request,
                Shared::of(Noting::willing()),
                Arc::default(),
                sender,
            )
            .unwrap(),
        )
    }
    let container = Container::with(
        Url::parse("http://127.0.0.1:9/files").unwrap(),
        Arc::clone(keeper),
        Lookup::of_the_system(Arc::default()),
        machine,
    )
    .unwrap();
    match what {
        "page" => starts(PageSender::asking(container, WhichPage::default())),
        "kind" => starts(KindSender::asking(
            container,
            EntryAddress::of("a").unwrap(),
        )),
        "file" => {
            let part = FilePart::whole(&listed(Some(4))).unwrap();
            starts(PartSender::asking(container, part, Progress::default()))
        }
        _ => panic!("{what}"),
    }
}

/// The program drops the only request just before the fetch sees the end of the 30 seconds, and the request's own task hasn't run since. It
/// doesn't count any more all the same (decision 0126, point 7).
#[tokio::test(start_paused = true)]
async fn a_request_that_the_program_drops_counts_no_more_at_once() {
    for what in ["page", "kind", "file"] {
        let strategy = Noting::willing();
        let ways = [never(), Way::Gives("new", 3_600)];
        let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
        let running = asking(&keeper, what);
        while credential.calls() < 2 {
            yield_now().await;
        }
        // The timers run in their order: first this one, which wakes the request's task, and then the one of the fetch. That one's task is
        // in line before the request's.
        tokio::spawn(async move {
            time::sleep(30 * SECOND - MILLISECOND).await;
            drop(running);
        });
        yield_now().await;
        goes_on(30 * SECOND);
        time::sleep(MILLISECOND).await;
        let heard = [TryResult::Answered, TryResult::Abandoned];
        assert_eq!(strategy.heard(), heard, "{what}");
        // There is no pause.
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
        assert_eq!(credential.calls(), 3);
    }
}

/// Its task may just be on its way to the fetch.
#[tokio::test(start_paused = true)]
async fn a_request_that_the_program_has_dropped_gets_no_place() {
    let strategy = Noting::willing();
    let (keeper, credential) = keeper_with_an_old_token(&[never()], &strategy).await;
    let place = HeldPlace::default();
    place.request_is_dropped();
    let limit = TimeLimit::starting_now(None);
    let mut asks = pin!(token_for(&keeper, Need::Fresh, limit, &place));
    // Its task ends it, by the closed channel.
    assert!(is_waiting(asks.as_mut()));
    // Nor does it get the token that is held.
    let mut good = pin!(token_for(&keeper, Need::Good, limit, &place));
    assert!(is_waiting(good.as_mut()));
    time::sleep(MILLISECOND).await;
    assert_eq!(credential.calls(), 1);
    assert_eq!(strategy.heard(), [TryResult::Answered]);
}

thread_local! {
    /// What the next look at the machine's clock does first.
    static AT_A_LOOK: RefCell<Option<Box<dyn FnOnce()>>> = const { RefCell::new(None) };
}

fn machine_with_a_guest() -> Duration {
    if let Some(guest) = AT_A_LOOK.take() {
        guest();
    }
    machine()
}

/// Another thread of the program drops the request while that one takes its place at the fetch. The drop can't get in between: it comes before
/// or after. Here it comes after, and takes the place away. So the fetch asks nobody.
#[tokio::test(start_paused = true)]
async fn a_drop_never_comes_while_a_request_takes_its_place() {
    let strategy = Noting::willing();
    let credential = Scripted::doing(&[never()]);
    let keeper = keeper_by(&credential, &strategy, machine_with_a_guest);
    let place = HeldPlace::default();
    let drops = Arc::<OnceLock<thread::JoinHandle<()>>>::default();
    AT_A_LOOK.set(Some(Box::new({
        let (place, drops) = (place.clone(), Arc::clone(&drops));
        move || {
            assert!(place.is_locked());
            let dropping = thread::spawn(move || place.request_is_dropped());
            drops.set(dropping).unwrap();
        }
    })));
    let limit = TimeLimit::starting_now(None);
    let mut asks = pin!(token_for(&keeper, Need::Fresh, limit, &place));
    // By now it waits, or the other thread was quick and it has ended.
    let _is_waiting = is_waiting(asks.as_mut());
    Arc::into_inner(drops)
        .unwrap()
        .into_inner()
        .unwrap()
        .join()
        .unwrap();
    assert!(!place.has_a_place());
    time::sleep(MILLISECOND).await;
    assert_eq!(credential.calls(), 0);
    assert_eq!(strategy.heard(), []);
    assert_eq!(strategy.left.lock().unwrap().len(), 0);
}

/// A place is given back in one step, by the request itself or by the program's drop. Whoever finds it gone finds also that the fetch counts the
/// request no more. So the lock of the place is held while the desk looks.
#[tokio::test(start_paused = true)]
async fn a_place_is_never_gone_while_the_fetch_still_counts_it() {
    for is_the_programs_drop in [true, false] {
        let credential = Scripted::doing(&[never()]);
        let keeper = keeper(&credential, &Noting::willing());
        let place = HeldPlace::default();
        let limit = TimeLimit::starting_now(None);
        let mut asks = Box::pin({
            let (keeper, place) = (Arc::clone(&keeper), place.clone());
            async move { drop(token_for(&keeper, Need::Fresh, limit, &place).await) }
        });
        assert!(is_waiting(asks.as_mut()));
        let gives_back = {
            let place = place.clone();
            move || {
                if is_the_programs_drop {
                    place.request_is_dropped();
                } else {
                    drop(asks);
                }
            }
        };
        // The desk is held here. So the other thread stands still in the middle, with the place's lock in its hand.
        let giving = keeper.desk().step_without_date(|_, _| {
            let giving = thread::spawn(gives_back);
            while !place.is_locked() {
                // Without the lock, the other thread would be through at some time.
                assert!(!giving.is_finished(), "{is_the_programs_drop}");
                thread::yield_now();
            }
            giving
        });
        giving.join().unwrap();
        assert!(!place.has_a_place());
    }
}

/// The program can keep what it holds of a request for long after that has its token, or has given up the wait. The place is given back all the
/// same, and to drop the rest gives nothing back.
#[tokio::test(start_paused = true)]
async fn a_request_keeps_no_place_once_it_waits_no_more() {
    let strategy = Noting::willing();
    let ways = [Way::GivesAfter(SECOND, "short"), never()];
    let (keeper, _) = keeper_with_an_old_token(&ways[..1], &strategy).await;
    let place = HeldPlace::default();
    let limit = TimeLimit::starting_now(None);
    let mut asks = Box::pin(token_for(&keeper, Need::Fresh, limit, &place));
    assert!(is_waiting(asks.as_mut()));
    assert!(place.has_a_place());
    assert_eq!(asks.await.unwrap().header(), "Bearer short");
    assert!(!place.has_a_place());
    place.request_is_dropped();
    assert_eq!(strategy.heard(), [TryResult::Answered; 2]);

    let strategy = Noting::willing();
    let (keeper, _) = keeper_with_an_old_token(&ways[1..], &strategy).await;
    let place = HeldPlace::default();
    let limit = TimeLimit::starting_now(None);
    let waiting = token_for(&keeper, Need::Fresh, limit, &place);
    assert!(time::timeout(SECOND, waiting).await.is_err());
    assert!(!place.has_a_place());
    time::sleep(MILLISECOND).await;
    assert_eq!(
        strategy.heard(),
        [TryResult::Answered, TryResult::Abandoned]
    );
}

/// One without a limit waits for ever. When it leaves, the other one has had no time for long, and has not looked since.
#[tokio::test(start_paused = true)]
async fn a_fetch_ends_when_the_last_one_with_time_leaves() {
    let credential = Scripted::doing(&[never()]);
    let strategy = Noting::willing();
    let keeper = keeper(&credential, &strategy);
    let asks = |left| Box::pin(token(&keeper, Need::Fresh, TimeLimit::starting_now(left)));
    let mut unlimited = asks(None);
    let mut limited = asks(Some(50 * SECOND));
    assert!(is_waiting(unlimited.as_mut()) && is_waiting(limited.as_mut()));
    time::sleep(100 * SECOND).await;
    assert_eq!(strategy.heard(), []);
    drop(unlimited);
    time::sleep(MILLISECOND).await;
    assert_eq!(strategy.heard(), [TryResult::Abandoned]);
    assert_eq!(strategy.left.lock().unwrap().clone(), [None, None]);
    assert!(matches!(limited.await, Err(NotReady::TimeIsUp)));
}

/// Row 24, N: the program has two runtimes, and ends the one in which the fetch runs. Who waits in the other one fetches anew there, and the
/// strategy hears that the first try was abandoned. So nothing counts as a failure of the credential.
#[test]
fn one_that_waits_in_another_runtime_fetches_anew() {
    let (ends, stays) = (paused_runtime(), paused_runtime());
    let credential = Scripted::doing(&[never(), Way::Gives("new", 3_600)]);
    let strategy = Noting::willing();
    let keeper = keeper(&credential, &strategy);
    let asks = || Box::pin(token(&keeper, Need::Fresh, TimeLimit::starting_now(None)));
    let mut first = asks();
    let is_waiting = ends.block_on(async { time::timeout(SECOND, &mut first).await.is_err() });
    assert!(is_waiting);
    stays.block_on(async {
        let mut second = asks();
        assert!(time::timeout(SECOND, &mut second).await.is_err());
        ends.shutdown_background();
        let outcome = time::timeout(SECOND, second).await.unwrap();
        assert_eq!(outcome.unwrap().header(), "Bearer new");
    });
    assert_eq!(
        strategy.heard(),
        [TryResult::Abandoned, TryResult::Answered]
    );
    assert_eq!(credential.calls(), 2);
}

/// Row 24, N: it fetches anew once. If that fetch is lost too, there is no third one.
#[test]
fn one_whose_second_fetch_is_lost_too_has_no_token() {
    let [first_ends, second_ends, stays] = [(); 3].map(|()| paused_runtime());
    let credential = Scripted::doing(&[never()]);
    let strategy = Noting::willing();
    let keeper = keeper(&credential, &strategy);
    let asks = || Box::pin(token(&keeper, Need::Fresh, TimeLimit::starting_now(None)));
    // The one that waits all the time never begins a fetch: another one is always there first.
    let mut waits = asks();
    let mut others = [asks(), asks()];
    let still_waits = |runtime: &tokio::runtime::Runtime, waiting: &mut Pin<Box<_>>| {
        runtime.block_on(async { time::timeout(SECOND, waiting).await.is_err() })
    };
    assert!(still_waits(&first_ends, &mut others[0]));
    assert!(still_waits(&stays, &mut waits));
    first_ends.shutdown_background();
    assert!(still_waits(&second_ends, &mut others[1]));
    assert!(still_waits(&stays, &mut waits), "it has joined the new one");
    second_ends.shutdown_background();
    let outcome = stays.block_on(async { time::timeout(SECOND, waits).await.unwrap() });
    let is_none = matches!(outcome, Err(NotReady::NoToken(WhyNoToken::Failed)));
    assert!(is_none, "{outcome:?}");
    assert_eq!(credential.calls(), 2);
    assert_eq!(strategy.heard(), [TryResult::Abandoned; 2]);
}

/// Row 24, E and L: the same during an attempt. As long as the old token is good, the one that waits goes on with it (decision 0107, point 2). If
/// it has run out by the time at which the fetch is lost, it fetches anew.
#[test]
fn one_that_waits_in_another_runtime_goes_on_with_a_good_old_token() {
    for has_run_out in [false, true] {
        let (ends, stays) = (paused_runtime(), paused_runtime());
        // Each runtime has a clock of its own, so both go on by hand. The token has 20 seconds left then.
        let (keeper, _) = ends.block_on(async {
            let ways = [never(), Way::Gives("new", 3_600)];
            let kept = keeper_with_an_old_token(&ways, &Noting::willing()).await;
            time::advance(180 * SECOND).await;
            kept
        });
        stays.block_on(time::advance(210 * SECOND));
        let asks = || Box::pin(token(&keeper, Need::Fresh, TimeLimit::starting_now(None)));
        let (mut first, mut second) = (asks(), asks());
        for (runtime, waiting) in [(&ends, &mut first), (&stays, &mut second)] {
            let is_waiting = runtime.block_on(async {
                let is_waiting = time::timeout(SECOND, waiting).await.is_err();
                if has_run_out {
                    time::advance(25 * SECOND).await;
                }
                is_waiting
            });
            assert!(is_waiting);
        }
        ends.shutdown_background();
        let outcome = stays.block_on(async { time::timeout(SECOND, second).await.unwrap() });
        let expected = if has_run_out {
            "Bearer new"
        } else {
            "Bearer old"
        };
        assert_eq!(outcome.unwrap().header(), expected);
    }
}

pub(super) fn paused_runtime() -> tokio::runtime::Runtime {
    let mut builder = tokio::runtime::Builder::new_current_thread();
    builder.enable_time().start_paused(true).build().unwrap()
}

pub(super) fn page_of(server: &Server, keeper: Arc<TokenKeeper>) -> PageSender {
    let lookup = Lookup::of_the_system(Arc::default());
    let container = Container::with(
        server.container(),
        keeper,
        lookup,
        crate::date_clock::since_1970,
    )
    .unwrap();
    PageSender::asking(container, WhichPage::default())
}

/// The token that is sent, by the one request that the server got.
fn sent(server: &Server) -> String {
    let requests = server.requests();
    assert_eq!(requests.len(), 1);
    let mut lines = requests[0].lines();
    let line = lines.find(|line| line.to_ascii_lowercase().starts_with("authorization: "));
    line.unwrap().split_once(": ").unwrap().1.to_owned()
}

/// The held token is in its last moment: it is good when it is handed over, and each further look at the clock is a millisecond later. So it
/// didn't come too old. The one that comes next did, and there is one more fetch after it (decision 0124, point 4).
#[tokio::test(start_paused = true)]
async fn a_request_whose_held_token_runs_out_at_once_goes_out_with_a_good_one() {
    /// Of the request itself. It is asked for a wait after the held token was handed over, and before the next look.
    #[derive(Debug)]
    struct Between {
        credential: Arc<Scripted>,
        calls: Mutex<Vec<usize>>,
    }

    impl RetryStrategy for Between {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            self.calls.lock().unwrap().push(self.credential.calls());
            Some(Duration::ZERO)
        }
    }

    // Nothing but the looks moves the machine's clock.
    let _still = StillClock::new();
    let mut found = 0;
    for last in 1..60 {
        let server = Server::always(answer("200 OK", &one_file())).await;
        let ways = [
            Way::GivesFor("old", Duration::from_millis(last)),
            Way::Gives("expired", 0),
            Way::Gives("good", 3_600),
        ];
        let credential = Scripted::doing(&ways);
        let strategy = Noting::willing();
        let keeper = keeper_by(&credential, &strategy, machine_that_never_stands_still);
        // One request has been here before, so this one finds the token on the desk.
        let limit = TimeLimit::starting_now(None);
        drop(token(&keeper, Need::Fresh, limit).await.unwrap());
        let between = Arc::new(Between {
            credential: Arc::clone(&credential),
            calls: Mutex::default(),
        });
        let asked = Request {
            number: 1,
            kind: RequestKind::ListFiles,
            limit: None,
        };
        let hub = Arc::clone(keeper.hub());
        let own = Arc::clone(&between) as _;
        let mut running = start(asked, Shared::of(own), hub, page_of(&server, keeper)).unwrap();
        assert_eq!(running.outcome().await.unwrap(), Ok(page_with_one_file()));
        // It never sends the one that had run out when it came, with a good one to be had for one more call.
        assert_ne!(sent(&server), "Bearer expired", "{last}");
        // The held one was handed over, and had run out by the next look.
        let was_handed_over = *between.calls.lock().unwrap() == [1];
        if was_handed_over && credential.calls() > 1 {
            assert_eq!(sent(&server), "Bearer good", "{last}");
            assert_eq!(credential.calls(), 3, "{last}");
            found += 1;
        }
    }
    assert!(found > 0);
}

/// The token has run out by the first look at it, so it would be fetched once more. But the request has ended by then.
#[tokio::test(start_paused = true)]
async fn a_request_that_has_ended_fetches_no_second_token() {
    /// While it hears of the token, two hours pass, and the program may drop the request.
    #[derive(Debug, Default)]
    struct Slow {
        drops: Mutex<Option<RunningRequest<Answer>>>,
    }

    impl RetryStrategy for Slow {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn ended(&self, _what: &RetryContext, _result: TryResult) {
            drop(self.drops.lock().unwrap().take());
            goes_on(7_200 * SECOND);
        }
    }

    let hour = 3_600 * SECOND;
    for (limit, is_dropped, calls) in [
        (Some(hour), false, 1),
        (None, true, 1),
        // Nothing has ended this one.
        (None, false, 2),
    ] {
        // Only the last one sends something, and nothing but the test moves the clock then.
        let _still = (calls == 2).then(StillClock::new);
        let server = Server::always(answer("200 OK", &one_file())).await;
        let credential = Scripted::doing(&[Way::Gives("short", 3_600)]);
        let slow = Arc::new(Slow::default());
        let keeper = keeper(&credential, &slow);
        let tries = Tries::at_most(1);
        let hub = Arc::clone(keeper.hub());
        let mut running = request_with(limit, &hub, page_of(&server, keeper), &tries);
        if is_dropped {
            *slow.drops.lock().unwrap() = Some(running);
            time::sleep(3 * hour).await;
        } else {
            let outcome = running.outcome().await;
            assert_eq!(outcome.is_ok(), calls == 2, "{limit:?}");
        }
        assert_eq!(credential.calls(), calls, "{limit:?} {is_dropped}");
        // And its own strategy is not asked about a try that cannot be.
        assert_eq!(tries.heard().len(), calls - 1, "{limit:?} {is_dropped}");
    }
}

/// A credential can give a token that ends sooner than the one that is held, or with it. Who comes after the end of the shorter one still has a good
/// one then (decision 0133, point 9). The next attempt waits as after any token with little time.
#[tokio::test(start_paused = true)]
async fn a_token_that_ends_no_later_does_not_take_the_place_of_a_good_one() {
    for lasts in [40, 200] {
        starts_the_machine();
        let ways = [
            Way::Gives("old", 200),
            Way::Gives("other", lasts),
            Way::Fails,
        ];
        let credential = Scripted::doing(&ways);
        let keeper = keeper(&credential, &Noting::willing());
        ask(&keeper, 60).await.unwrap();
        for calls in [2, 3] {
            time::advance(30 * SECOND).await;
            for _ in 0..2 {
                assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old", "{lasts}");
                assert_eq!(credential.calls(), calls, "{lasts}");
            }
        }
    }
}

/// It has five minutes and ten seconds when it comes, so it is due for renewal soon after. That waits until 30 seconds after the attempt that brought
/// it (decision 0133, point 5).
#[tokio::test(start_paused = true)]
async fn a_token_with_just_over_five_minutes_is_not_asked_for_again_at_once() {
    let credential = Scripted::doing(&[Way::Gives("short", 310), Way::Gives("new", 3_600)]);
    let keeper = keeper(&credential, &Noting::willing());
    ask(&keeper, 60).await.unwrap();
    for (after, expected) in [
        (11 * SECOND, "Bearer short"),
        (19 * SECOND - MILLISECOND, "Bearer short"),
        (MILLISECOND, "Bearer new"),
    ] {
        time::advance(after).await;
        assert_eq!(ask(&keeper, 60).await.unwrap(), expected);
    }
}

/// The pause holds back early fetches alone.
#[tokio::test(start_paused = true)]
async fn a_pause_holds_nobody_back_once_storage_has_refused_the_token() {
    let ways = [Way::Fails, Way::Gives("new", 3_600)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &Noting::willing()).await;
    let limit = TimeLimit::starting_now(None);
    let old = token(&keeper, Need::Fresh, limit).await.unwrap();
    assert_eq!(old.header(), "Bearer old");
    assert_eq!(credential.calls(), 2);
    old.was_refused();
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(begun.elapsed(), Duration::ZERO);
    assert_eq!(credential.calls(), 3);
}

/// One second more is enough.
#[tokio::test(start_paused = true)]
async fn a_token_that_ends_later_takes_the_place_of_a_good_one() {
    let credential = Scripted::doing(&[Way::Gives("old", 200), Way::Gives("other", 201)]);
    let keeper = keeper(&credential, &Noting::willing());
    ask(&keeper, 60).await.unwrap();
    time::advance(30 * SECOND).await;
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer other");
}

/// Two requests wait for the same token, which has run out when it comes. One of them hears of it only after a later request has a good one.
#[tokio::test(start_paused = true)]
async fn one_that_hears_late_of_an_expired_token_takes_the_good_one_that_is_held() {
    let ways = [Way::Gives("expired", 0), Way::Gives("good", 3_600)];
    let credential = Scripted::doing(&ways);
    let strategy = Noting::willing();
    let keeper = keeper(&credential, &strategy);
    let limit = TimeLimit::starting_now(None);
    let mut late = Box::pin(token(&keeper, Need::Good, limit));
    assert!(is_waiting(late.as_mut()));
    let quick = token(&keeper, Need::Good, limit).await.unwrap();
    assert_eq!(quick.header(), "Bearer good");
    assert_eq!(late.await.unwrap().header(), "Bearer good");
    assert_eq!(credential.calls(), 2);
}

/// The old token is good, but it is refused while the attempt fails. So the request needs a new one, and no pause holds it back.
#[tokio::test(start_paused = true)]
async fn an_old_token_that_goes_bad_as_the_attempt_fails_is_not_used() {
    #[derive(Debug, Default)]
    struct Refuses(OnceLock<crate::storage::token::Token>);

    impl RetryStrategy for Refuses {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn ended(&self, _what: &RetryContext, result: TryResult) {
            if result == TryResult::Failed {
                self.0.get().unwrap().was_refused();
            }
        }
    }

    let strategy = Arc::<Refuses>::default();
    let ways = [Way::Fails, Way::Gives("new", 3_600)];
    let (keeper, credential) = keeper_with_an_old_token(&ways, &strategy).await;
    let old = token(&keeper, Need::Good, TimeLimit::starting_now(None)).await;
    strategy.0.set(old.unwrap()).unwrap();
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer new");
    assert_eq!(credential.calls(), 3);
}

/// Without a good old token, "no token" is what it was before.
#[tokio::test(start_paused = true)]
async fn without_an_old_token_a_silent_credential_has_all_the_time() {
    let credential = Scripted::doing(&[Way::GivesAfter(50 * SECOND, "one"), Way::Fails]);
    let strategy = Noting::willing();
    let keeper = keeper(&credential, &strategy);
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer one");
    assert_eq!(credential.calls(), 1);
    let failing = Scripted::doing(&[Way::Fails]);
    let keeper = keeper_by(&failing, &Noting::willing(), machine);
    assert_eq!(
        ask(&keeper, 60).await,
        Err(EndReason::NoToken(WhyNoToken::Failed))
    );
}
