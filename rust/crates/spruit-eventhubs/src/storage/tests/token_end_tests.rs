//! Every way in which the fetch of a shared token ends, as far as a test can play it: what each of two requests gets, what the strategy hears, and
//! what the next request finds. The expected results are worked out from the decision records (0093, 0107, 0124, 0126) and not from the code.
//!
//! Each case has a letter for the old token. *E:* it is still good when the fetch ends. *L:* it was good when the fetch began, and runs out
//! before the end. *N:* there was no good one when it began.

use std::collections::VecDeque;
use std::panic;
use std::sync::mpsc::{Receiver, SyncSender, sync_channel};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use tokio::runtime::Builder;
use tokio::time::{self, Instant};

use super::asking::{Tries, request_with};
use super::early_token_tests::page_of;
use super::machine::{goes_on, machine, starts_the_machine};
use super::server::{Server, answer, one_file};
use super::token_keeper_tests::{Scripted, Way, ask, keeper_asking};
use crate::retry::run::RequestError;
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RetryContext, TryResult};
use crate::storage::token_keeper::TokenKeeper;

const SECOND: Duration = Duration::from_secs(1);
const HOUR: i64 = 3_600;

/// The old token when the fetch begins.
#[derive(Debug, Clone, Copy)]
enum Old {
    /// It has 200 seconds left, and no pause holds.
    Good,
    /// It has 10 seconds left, and no pause holds.
    AlmostOver,
    /// It has run out.
    Over,
    /// The hub has never had one.
    Never,
}

/// What the strategy says to one question.
#[derive(Debug, Clone, Copy)]
enum Says {
    /// This wait, or that the try may go out.
    Yes(Duration),
    No,
    /// The same as [`Says::No`], after 20 seconds.
    NoAtLast,
    Panics,
}

const AT_ONCE: Says = Says::Yes(Duration::ZERO);
const FIVE: Says = Says::Yes(Duration::from_secs(5));

/// It says one after the other, and then lets everything go.
#[derive(Debug, Default)]
struct Planned {
    waits: Mutex<VecDeque<Says>>,
    sends: Mutex<VecDeque<Says>>,
    panics_at: Mutex<Option<TryResult>>,
    heard: Mutex<Vec<TryResult>>,
}

/// What it says next, if that is planned. The lock is free before anything is done with it.
fn next_of(plan: &Mutex<VecDeque<Says>>) -> Option<Duration> {
    let says = plan.lock().unwrap().pop_front();
    match says.unwrap_or(AT_ONCE) {
        Says::Yes(wait) => Some(wait),
        Says::No => None,
        Says::NoAtLast => {
            goes_on(20 * SECOND);
            None
        }
        Says::Panics => panic::resume_unwind(Box::new("of the strategy")),
    }
}

impl RetryStrategy for Planned {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        next_of(&self.waits)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        next_of(&self.sends).is_some()
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.heard.lock().unwrap().push(result);
        let panics = self
            .panics_at
            .lock()
            .unwrap()
            .take_if(|at| *at == result)
            .is_some();
        if panics {
            panic::resume_unwind(Box::new("of the strategy"));
        }
    }
}

/// What one request gets.
type Got = Result<&'static str, EndReason>;

/// What the next request finds.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Next {
    /// It has this one at once, and nobody is asked: a fresh one is there, or a pause holds.
    Has(&'static str),
    /// It fetches one.
    Fetches,
}

struct Case {
    /// The row, the letter, and what happens.
    name: &'static str,
    old: Old,
    /// How many seconds each of the two has.
    limits: [u64; 2],
    ways: Vec<Way>,
    waits: &'static [Says],
    sends: &'static [Says],
    panics_at: Option<TryResult>,
    /// If one of them passes a panic on, it can be either.
    get: [Got; 2],
    heard: &'static [TryResult],
    next: Next,
}

const TIME_IS_UP: Got = Err(EndReason::TimeIsUp);
const PANIC: Got = Err(EndReason::StrategyPanicked);

const fn no_token(why: WhyNoToken) -> Got {
    Err(EndReason::NoToken(why))
}

/// One passes the panic on, and the other one fails.
const A_PANIC: [Got; 2] = [PANIC, no_token(WhyNoToken::StrategyPanicked)];

impl Case {
    /// The strategy lets everything go, and each request has a minute.
    fn new(name: &'static str, old: Old, ways: &[Way], get: [Got; 2]) -> Self {
        Self {
            name,
            old,
            limits: [60, 60],
            ways: ways.to_vec(),
            waits: &[],
            sends: &[],
            panics_at: None,
            get,
            heard: &[],
            next: Next::Fetches,
        }
    }

    fn with_limits(self, limits: [u64; 2]) -> Self {
        Self { limits, ..self }
    }

    fn waiting(self, waits: &'static [Says]) -> Self {
        Self { waits, ..self }
    }

    fn sending(self, sends: &'static [Says]) -> Self {
        Self { sends, ..self }
    }

    fn panicking_at(self, result: TryResult) -> Self {
        let panics_at = Some(result);
        Self { panics_at, ..self }
    }

    fn heard(self, heard: &'static [TryResult]) -> Self {
        Self { heard, ..self }
    }

    fn then_has(self, token: &'static str) -> Self {
        let next = Next::Has(token);
        Self { next, ..self }
    }

    async fn plays(self) {
        let name = self.name;
        let first = match self.old {
            Old::Good | Old::AlmostOver => vec![Way::Gives("old", 230)],
            // One look fetches twice then.
            Old::Over => vec![Way::Gives("old", 0); 2],
            Old::Never => Vec::new(),
        };
        let last = Way::Gives("next", 2 * HOUR);
        let ways: Vec<_> = first
            .iter()
            .cloned()
            .chain(self.ways)
            .chain([last])
            .collect();
        let credential = Scripted::doing(&ways);
        let strategy = Arc::<Planned>::default();
        starts_the_machine();
        let keeper = TokenKeeper::new(
            Arc::clone(&credential) as _,
            Arc::clone(&strategy) as _,
            Arc::default(),
            machine,
        );
        if !first.is_empty() {
            assert_eq!(
                ask(&keeper, 60).await,
                Ok("Bearer old".to_owned()),
                "{name}"
            );
        }
        match self.old {
            Old::Good => time::advance(30 * SECOND).await,
            Old::AlmostOver => time::advance(220 * SECOND).await,
            Old::Over | Old::Never => {}
        }
        strategy.heard.lock().unwrap().clear();
        *strategy.waits.lock().unwrap() = self.waits.iter().copied().collect();
        *strategy.sends.lock().unwrap() = self.sends.iter().copied().collect();
        *strategy.panics_at.lock().unwrap() = self.panics_at;

        let [first, second] = self.limits.map(|limit| asks_until(&keeper, limit));
        let (first, second) = tokio::join!(first, second);
        let mut got = [first, second];
        if self.get == A_PANIC {
            got.sort_by_key(|got| *got != Err(EndReason::StrategyPanicked));
        }
        let expected = self
            .get
            .map(|got| got.map(|token| format!("Bearer {token}")));
        assert_eq!(got, expected, "{name}");
        assert_eq!(*strategy.heard.lock().unwrap(), self.heard, "{name}");
        let is_through = |plan: &Mutex<VecDeque<Says>>| plan.lock().unwrap().is_empty();
        assert!(
            is_through(&strategy.waits) && is_through(&strategy.sends),
            "{name}: the strategy was asked as planned"
        );

        let calls = credential.calls();
        let token = ask(&keeper, 60).await.unwrap();
        let is_asked = credential.calls() > calls;
        let (expected, fetches) = match self.next {
            Next::Has(token) => (token, false),
            Next::Fetches => ("next", true),
        };
        assert_eq!(
            (&*token, is_asked),
            (&*format!("Bearer {expected}"), fetches),
            "{name}, the next one"
        );
    }
}

/// As a request does: it stops waiting when its limit is over. The fetch sees that first, if this was the last one.
async fn asks_until(keeper: &TokenKeeper, seconds: u64) -> Result<String, EndReason> {
    let limit = Duration::from_secs(seconds) + Duration::from_millis(1);
    let got = time::timeout(limit, ask(keeper, seconds)).await;
    got.unwrap_or(Err(EndReason::TimeIsUp))
}

fn after(seconds: u32, token: &'static str) -> Way {
    Way::GivesAfter(seconds * SECOND, token)
}

/// Rows 1 to 4: a token comes.
fn a_token_comes() -> Vec<Case> {
    use TryResult::{Answered, Failed};
    let new = [Ok("new"); 2];
    let old = [Ok("old"); 2];
    let short = [Ok("short"); 2];
    vec![
        Case::new("1 E", Old::Good, &[after(5, "new")], new)
            .heard(&[Answered])
            .then_has("new"),
        Case::new("1 L", Old::AlmostOver, &[after(20, "new")], new)
            .heard(&[Answered])
            .then_has("new"),
        Case::new("1 N", Old::Over, &[after(20, "new")], new)
            .heard(&[Answered])
            .then_has("new"),
        // With 220 seconds left. The pause of 30 seconds holds then.
        Case::new("2 E", Old::Good, &[Way::Gives("short", 250)], short)
            .heard(&[Answered])
            .then_has("short"),
        Case::new("2 N", Old::Over, &[Way::Gives("short", 250)], short)
            .heard(&[Answered])
            .then_has("short"),
        Case::new("3 E", Old::Good, &[Way::Gives("dead", 0)], old)
            .heard(&[Answered])
            .then_has("old"),
        Case::new("4 E", Old::Good, &[after(31, "late")], old)
            .heard(&[Failed])
            .then_has("old"),
    ]
}

/// Rows 6 to 9: none comes.
fn no_token_comes() -> Vec<Case> {
    use TryResult::{Abandoned, Answered, Failed};
    let old = [Ok("old"); 2];
    let failed = [no_token(WhyNoToken::Failed); 2];
    let gave_up = [no_token(WhyNoToken::GivenUp); 2];
    let later = Way::FailsAfter(20 * SECOND);
    vec![
        Case::new("6 E", Old::Good, &[after(10_000, "late")], old)
            .heard(&[Failed])
            .then_has("old"),
        Case::new("7 E", Old::Good, &[Way::Fails], old)
            .heard(&[Failed])
            .then_has("old"),
        Case::new(
            "7 L, goes on",
            Old::AlmostOver,
            &[later.clone(), after(1, "new")],
            [Ok("new"); 2],
        )
        .heard(&[Failed, Answered])
        .then_has("new"),
        Case::new("7 and 14 L, gives up", Old::AlmostOver, &[later], gave_up)
            .waiting(&[AT_ONCE, Says::No])
            .heard(&[Failed]),
        Case::new("7 N, never had one", Old::Never, &[Way::Fails], failed).heard(&[Failed]),
        Case::new(
            "7 N, has had one",
            Old::Over,
            &[Way::Fails, after(1, "new")],
            [Ok("new"); 2],
        )
        .heard(&[Failed, Answered])
        .then_has("new"),
        Case::new(
            "8 N",
            Old::Over,
            &[after(20, "new")],
            [TIME_IS_UP, Ok("new")],
        )
        .with_limits([10, 60])
        .heard(&[Answered])
        .then_has("new"),
        Case::new(
            "8 L",
            Old::AlmostOver,
            &[after(40, "new")],
            [TIME_IS_UP, Ok("new")],
        )
        .with_limits([35, 60])
        .heard(&[Answered])
        .then_has("new"),
        Case::new("9 N", Old::Over, &[after(10_000, "late")], [TIME_IS_UP; 2])
            .with_limits([10, 20])
            .heard(&[Abandoned]),
        Case::new(
            "9 L",
            Old::AlmostOver,
            &[after(10_000, "late")],
            [TIME_IS_UP; 2],
        )
        .with_limits([35, 40])
        .heard(&[Abandoned]),
    ]
}

/// Rows 13 to 16: the strategy holds it back, or gives up.
fn the_strategy_says_no() -> Vec<Case> {
    use TryResult::{Abandoned, Answered, Failed};
    let old = [Ok("old"); 2];
    let new = [Ok("new"); 2];
    let refused = [no_token(WhyNoToken::Refused); 2];
    let gives = [after(1, "new")];
    vec![
        Case::new("13 E", Old::Good, &[], old).waiting(&[Says::No]),
        Case::new("13 N", Old::Over, &[], refused).waiting(&[Says::No]),
        // The old token runs out while the strategy thinks.
        Case::new("13 L", Old::AlmostOver, &[], refused).waiting(&[Says::NoAtLast]),
        Case::new(
            "14 N",
            Old::Over,
            &[Way::Fails],
            [no_token(WhyNoToken::GivenUp); 2],
        )
        .waiting(&[AT_ONCE, Says::No])
        .heard(&[Failed]),
        Case::new("15 E", Old::Good, &[], old)
            .waiting(&[FIVE])
            .heard(&[Abandoned]),
        Case::new("15 N", Old::Over, &gives, new)
            .waiting(&[FIVE])
            .heard(&[Answered])
            .then_has("new"),
        Case::new(
            "15 N, too long for one",
            Old::Over,
            &gives,
            [TIME_IS_UP, Ok("new")],
        )
        .with_limits([3, 60])
        .waiting(&[FIVE])
        .heard(&[Answered])
        .then_has("new"),
        Case::new("15 N, too long for all", Old::Over, &[], [TIME_IS_UP; 2])
            .with_limits([3, 4])
            .waiting(&[FIVE])
            .heard(&[Abandoned]),
        Case::new("16 E", Old::Good, &[], old)
            .sending(&[Says::No])
            .heard(&[Abandoned]),
        Case::new("16 N", Old::Over, &gives, new)
            .sending(&[Says::No])
            .heard(&[Abandoned, Answered])
            .then_has("new"),
        Case::new("16 L", Old::AlmostOver, &gives, new)
            .sending(&[Says::NoAtLast])
            .heard(&[Abandoned, Answered])
            .then_has("new"),
    ]
}

/// Rows 17 to 21: the strategy panics.
fn the_strategy_panics() -> Vec<Case> {
    use TryResult::{Abandoned, Answered, Failed};
    let old = [Ok("old"); 2];
    let new = [after(1, "new")];
    let short = [Way::Gives("short", 250)];
    vec![
        Case::new("17 E", Old::Good, &[], A_PANIC).waiting(&[Says::Panics]),
        Case::new("17 N", Old::Over, &[], A_PANIC).waiting(&[Says::Panics]),
        Case::new("18 E", Old::Good, &[], A_PANIC)
            .sending(&[Says::Panics])
            .heard(&[Abandoned]),
        Case::new("18 N, twice", Old::Over, &[], A_PANIC)
            .sending(&[Says::Panics])
            .panicking_at(Abandoned)
            .heard(&[Abandoned]),
        Case::new("19 E", Old::Good, &new, A_PANIC)
            .panicking_at(Answered)
            .heard(&[Answered])
            .then_has("old"),
        // The token isn't used, whatever time it had. The pause holds all the same, and the old one is still there.
        Case::new("19 E, little time", Old::Good, &short, A_PANIC)
            .panicking_at(Answered)
            .heard(&[Answered])
            .then_has("old"),
        Case::new("19 N", Old::Over, &new, A_PANIC)
            .panicking_at(Answered)
            .heard(&[Answered]),
        Case::new("20 E", Old::Good, &[Way::Fails], old)
            .panicking_at(Failed)
            .heard(&[Failed])
            .then_has("old"),
        Case::new(
            "20 L",
            Old::AlmostOver,
            &[Way::FailsAfter(20 * SECOND)],
            A_PANIC,
        )
        .panicking_at(Failed)
        .heard(&[Failed]),
        // Nothing is settled yet, since another try is allowed. So the mistake comes out, and no other try goes out with this strategy.
        Case::new("20 N, has had one", Old::Over, &[Way::Fails], A_PANIC)
            .panicking_at(Failed)
            .heard(&[Failed]),
        Case::new(
            "20 N, never had one",
            Old::Never,
            &[Way::Fails],
            [no_token(WhyNoToken::Failed); 2],
        )
        .panicking_at(Failed)
        .heard(&[Failed]),
        Case::new(
            "21 N, after the limits",
            Old::Over,
            &[after(10_000, "late")],
            [TIME_IS_UP; 2],
        )
        .with_limits([10, 20])
        .panicking_at(Abandoned)
        .heard(&[Abandoned]),
        // The old one is good and stays in use, so the mistake ends no read.
        Case::new("21 E, after a no", Old::Good, &[], old)
            .sending(&[Says::No])
            .panicking_at(Abandoned)
            .heard(&[Abandoned]),
        Case::new("21 E, after a wait", Old::Good, &[], old)
            .waiting(&[FIVE])
            .panicking_at(Abandoned)
            .heard(&[Abandoned]),
        Case::new("21 L, after a no", Old::AlmostOver, &[], A_PANIC)
            .sending(&[Says::NoAtLast])
            .panicking_at(Abandoned)
            .heard(&[Abandoned]),
        Case::new("21 N, after a no", Old::Over, &[], A_PANIC)
            .sending(&[Says::No])
            .panicking_at(Abandoned)
            .heard(&[Abandoned]),
    ]
}

#[tokio::test(start_paused = true)]
async fn a_fetch_ends_as_the_records_say_if_a_token_comes() {
    for case in a_token_comes() {
        case.plays().await;
    }
}

#[tokio::test(start_paused = true)]
async fn a_fetch_ends_as_the_records_say_if_none_comes() {
    for case in no_token_comes() {
        case.plays().await;
    }
}

#[tokio::test(start_paused = true)]
async fn a_fetch_ends_as_the_records_say_if_the_strategy_says_no() {
    for case in the_strategy_says_no() {
        case.plays().await;
    }
}

#[tokio::test(start_paused = true)]
async fn a_fetch_ends_as_the_records_say_if_the_strategy_panics() {
    for case in the_strategy_panics() {
        case.plays().await;
    }
}

/// Row 3, N: the first token has run out when it comes, and so has the second one. Who has waited from the start sends that one. A request that
/// joined only at the second fetch has had no second chance yet, so there is one more fetch for it (decision 0132, point 2).
#[tokio::test(start_paused = true)]
async fn one_that_joins_at_the_second_fetch_has_a_second_chance_too() {
    let ways = [
        Way::Gives("first", 0),
        Way::GivesOldAfter(5 * SECOND, "second"),
        Way::Gives("third", 2 * HOUR),
    ];
    let credential = Scripted::doing(&ways);
    let keeper = keeper_asking(&credential, Arc::<Planned>::default());
    // Each has a server of its own, so that it shows who has sent which token.
    let of_early = Server::always(answer("200 OK", &one_file())).await;
    let of_late = Server::always(answer("200 OK", &one_file())).await;
    let tries = Tries::at_most_on_a_still_clock(1);
    let hub = Arc::clone(keeper.hub());
    let asks = |server: &Server| {
        let sender = page_of(server, Arc::clone(&keeper));
        request_with(Some(60 * SECOND), &hub, sender, &tries)
    };
    let mut early = asks(&of_early);
    time::sleep(SECOND).await;
    assert_eq!(credential.calls(), 2, "the second fetch is under way");
    let mut late = asks(&of_late);
    early.outcome().await.unwrap().unwrap();
    late.outcome().await.unwrap().unwrap();
    let sent = [of_early, of_late].map(|server| {
        let all = server.requests().iter().map(|of| token_of(of)).collect();
        <[String; 1]>::try_from(Vec::from_iter::<Vec<String>>(all)).unwrap()
    });
    assert_eq!(sent, [["Bearer second"], ["Bearer third"]]);
    assert_eq!(credential.calls(), 3);
}

fn token_of(request: &str) -> String {
    let mut lines = request.lines();
    let line = lines.find(|line| line.to_ascii_lowercase().starts_with("authorization: "));
    line.unwrap().split_once(": ").unwrap().1.to_owned()
}

/// It says that it is asked, and answers only once the test lets it.
#[derive(Debug)]
struct Blocks {
    is_asked: SyncSender<()>,
    may_answer: Mutex<Receiver<()>>,
}

impl RetryStrategy for Blocks {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        self.is_asked.send(()).unwrap();
        // It ends also if the test has failed, and nobody is left who could let it.
        self.may_answer.lock().unwrap().recv().ok()?;
        None
    }
}

/// Row 22, N: the strategy is still asked when the limits end. The fetch runs on a thread of its own, so another one is free for the two requests,
/// and each of them ends on time (decision 0126, point 10).
#[tokio::test(start_paused = true)]
async fn while_the_strategy_blocks_its_thread_each_request_ends_on_time() {
    let (is_asked, asked) = sync_channel(1);
    let (lets_answer, may_answer) = sync_channel(1);
    let strategy = Arc::new(Blocks {
        is_asked,
        may_answer: Mutex::new(may_answer),
    });
    let credential = Scripted::doing(&[Way::Fails]);
    let keeper = keeper_asking(&credential, strategy);
    let begins = thread::spawn({
        let keeper = Arc::clone(&keeper);
        move || {
            let runtime = Builder::new_current_thread().enable_time().build();
            runtime.unwrap().block_on(ask(&keeper, 600))
        }
    });
    asked.recv().unwrap();

    let server = Server::always(answer("200 OK", &one_file())).await;
    let tries = Tries::at_most(1);
    let hub = Arc::clone(keeper.hub());
    let begun = Instant::now();
    let [mut first, mut second] = [10, 20].map(|limit| {
        let sender = page_of(&server, Arc::clone(&keeper));
        request_with(Some(limit * SECOND), &hub, sender, &tries)
    });
    for (request, seconds) in [(&mut first, 10), (&mut second, 20)] {
        let outcome = request.outcome().await;
        let Err(RequestError::Ended { end, .. }) = outcome else {
            panic!("{outcome:?}");
        };
        assert_eq!(end.reason, EndReason::TimeIsUp);
        assert_eq!(begun.elapsed(), seconds * SECOND);
    }
    assert!(!begins.is_finished(), "the strategy still blocks");
    assert_eq!(credential.calls(), 0);
    lets_answer.send(()).unwrap();
    let refused = Err(EndReason::NoToken(WhyNoToken::Refused));
    assert_eq!(begins.join().unwrap(), refused);
}
