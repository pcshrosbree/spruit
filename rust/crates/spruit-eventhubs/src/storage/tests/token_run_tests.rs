//! The fetch of a token where its parts meet: the tasks, the locks, the program's own code, and a strategy that says no.

use std::cell::Cell;
use std::future::Future;
use std::panic;
use std::pin::{Pin, pin};
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{Receiver, SyncSender, sync_channel};
use std::sync::{Arc, Mutex, OnceLock};
use std::task::{Context, Wake, Waker};
use std::time::Duration;

use azure_core::credentials::{AccessToken, TokenCredential, TokenRequestOptions};
use azure_core::http::Url;
use tokio::runtime::{Builder, Handle};
use tokio::time::{self, Instant};

use super::early_token_tests::paused_runtime;
use super::machine::{
    goes_on, is_waiting, machine, sets_the_machine_back, sets_the_machine_forward,
    starts_the_machine,
};
use super::token_keeper_tests::{Scripted, Way, ask, keeper_asking};
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::outermost::{Promise, Promised};
use crate::retry::programs_own::Shared;
use crate::retry::run::{Request, RequestError, RunningRequest, SharedPanic, caught, start};
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, StorageMemory, TryResult};
use crate::storage::container::{Container, PageSender};
use crate::storage::held_place::{AskedHere, HeldPlace};
use crate::storage::list_page::{ListPage, WhichPage};
use crate::storage::lookup::Lookup;
use crate::storage::shared_desk::SharedDesk;
use crate::storage::token_desk::{
    Answer, Asked, Came, Delivery, HowGone, Look, Need, Outcome, Own, Reply, TokenDesk,
};
use crate::storage::token_keeper::TokenKeeper;
use crate::storage::token_run::{RunPromise, SharedRun, TokenRun};
use crate::storage::token_sender::{AskedCredential, FOR_STORAGE};

const SECOND: Duration = Duration::from_secs(1);
const MILLISECOND: Duration = Duration::from_millis(1);

/// Waits of zero, and a yes to each fetch of a token. It says no to every other request.
#[derive(Debug, Default)]
struct HoldsRequestsBack(AtomicUsize);

impl RetryStrategy for HoldsRequestsBack {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        let is_for_a_token = next.kind == RequestKind::GetToken;
        self.0
            .fetch_add(usize::from(!is_for_a_token), Ordering::Relaxed);
        is_for_a_token
    }
}

/// Asks for a page. The address leads nowhere, and nothing is sent to it here.
fn asks_for_a_page(
    keeper: &Arc<TokenKeeper>,
    strategy: Arc<dyn RetryStrategy>,
    limit: Duration,
) -> RunningRequest<Result<ListPage, crate::storage::answer_error::AnswerError>> {
    let request = Request {
        number: 0,
        kind: RequestKind::ListFiles,
        limit: Some(limit),
    };
    let container = Container::with(
        Url::parse("http://127.0.0.1:9/files").unwrap(),
        Arc::clone(keeper),
        Lookup::of_the_system(Arc::default()),
        machine,
    )
    .unwrap();
    let sender = PageSender::asking(container, WhichPage::default());
    start(request, Shared::of(strategy), Arc::default(), sender).unwrap()
}

/// A circuit breaker holds requests back for a minute, and each token has run out when it comes. Each request fetches one, and one more for its second
/// chance. That is all: a "no" is no reason for another, and neither is a token that another request has fetched since.
#[tokio::test(start_paused = true)]
async fn requests_that_are_held_back_do_not_keep_each_other_fetching() {
    for count in 1..=3 {
        starts_the_machine();
        let strategy = Arc::<HoldsRequestsBack>::default();
        let credential = Scripted::doing(&[Way::Gives("old", 0)]);
        let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
        let mut asking = Vec::new();
        for _ in 0..count {
            let own = Arc::clone(&strategy) as _;
            asking.push(asks_for_a_page(&keeper, own, 60 * SECOND));
            // So that each has its own tokens, and finds that of another one in its place.
            time::sleep(30 * MILLISECOND).await;
        }
        for mut asking in asking {
            let outcome = asking.outcome().await;
            let Err(RequestError::Ended { end, .. }) = outcome else {
                panic!("{outcome:?}");
            };
            assert_eq!(end.reason, EndReason::TimeIsUp);
        }
        assert_eq!(credential.calls(), 2 * count, "{count} requests");
        // One every hundred milliseconds, for each.
        let noes = strategy.0.load(Ordering::Relaxed);
        assert_eq!(noes, 600 * count, "{count} requests");
    }
}

/// Says no to every request too, and gives a fetch up after one failure.
#[derive(Debug)]
struct HoldsBackAndGivesUp;

impl RetryStrategy for HoldsBackAndGivesUp {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        (next.failed_tries == 0).then_some(Duration::ZERO)
    }

    fn may_send(&self, next: &RetryContext) -> bool {
        next.kind == RequestKind::GetToken
    }
}

/// With a clock that can jump.
fn keeper_by_the_machine(credential: &Arc<Scripted>) -> Arc<TokenKeeper> {
    starts_the_machine();
    let credential = Arc::clone(credential) as _;
    let strategy = Arc::new(HoldsBackAndGivesUp);
    Arc::new(TokenKeeper::new(
        credential,
        strategy,
        Arc::default(),
        machine,
    ))
}

/// So many requests that are held back, each begun so long after the one before.
async fn held_back(
    keeper: &Arc<TokenKeeper>,
    count: usize,
    apart: Duration,
) -> Vec<RunningRequest<Result<ListPage, crate::storage::answer_error::AnswerError>>> {
    let mut asking = Vec::new();
    for _ in 0..count {
        let strategy = Arc::new(HoldsBackAndGivesUp);
        asking.push(asks_for_a_page(keeper, strategy, 60 * SECOND));
        time::sleep(apart).await;
    }
    time::sleep(SECOND).await;
    asking
}

async fn why_it_ended<A: std::fmt::Debug>(asking: &mut RunningRequest<A>) -> EndReason {
    match asking.outcome().await {
        Err(RequestError::Ended { end, .. }) => end.reason,
        other => panic!("{other:?}"),
    }
}

/// While requests are held back, the good token runs out, or storage refuses it to another one. What comes then has run out, and the credential can give
/// the very same text again. One of them fetches, and once more for its second chance. The others go on with what that has brought.
#[tokio::test(start_paused = true)]
async fn a_good_token_that_goes_bad_costs_two_calls_for_all_that_are_held_back() {
    for count in 1..=3 {
        for is_refused in [false, true] {
            let then = if is_refused { 0 } else { 3_600 };
            let ways = [Way::Gives("same", 3_600), Way::Gives("same", then)];
            let credential = Scripted::doing(&ways);
            let keeper = keeper_by_the_machine(&credential);
            let asking = held_back(&keeper, count, 30 * MILLISECOND).await;
            assert_eq!(credential.calls(), 1);
            if is_refused {
                let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
                let held = keeper.gets(Need::Good, &mut None, limit, &place).await;
                held.unwrap().was_refused();
            } else {
                sets_the_machine_forward(7_200 * SECOND);
            }
            for mut asking in asking {
                assert_eq!(why_it_ended(&mut asking).await, EndReason::TimeIsUp);
            }
            assert_eq!(credential.calls(), 3, "{count}, {is_refused}");
        }
    }
}

/// The same, and the credential fails. Those who wait together share one fetch and end with it. Of those who come one after the other, each makes one at
/// most.
#[tokio::test(start_paused = true)]
async fn a_fetch_that_fails_costs_each_that_is_held_back_one_call_at_most() {
    for count in 1..=3 {
        for (apart, calls) in [(Duration::ZERO, 1), (30 * MILLISECOND, count)] {
            let credential = Scripted::doing(&[Way::Gives("good", 3_600), Way::Fails]);
            let keeper = keeper_by_the_machine(&credential);
            let asking = held_back(&keeper, count, apart).await;
            sets_the_machine_forward(7_200 * SECOND);
            for mut asking in asking {
                let given_up = EndReason::NoToken(WhyNoToken::GivenUp);
                assert_eq!(why_it_ended(&mut asking).await, given_up);
            }
            assert_eq!(credential.calls(), 1 + calls, "{count}, {apart:?}");
        }
    }
}

/// A try has one second chance for a token that came too old, however often the strategy says no to it.
#[tokio::test(start_paused = true)]
async fn a_second_chance_that_was_used_before_a_no_does_not_come_again() {
    let (old, good) = (Way::Gives("old", 0), Way::Gives("good", 3_600));
    let used = vec![old.clone(), old.clone(), good.clone(), old.clone()];
    for (ways, before, looks_between, after) in [
        // Its own was good when it came.
        (vec![good, old], 1, false, 2),
        // Its own had run out twice, and then another request has brought the good one.
        (used.clone(), 3, false, 1),
        // The same, and the try has taken that one after its wait. That look needed no chance.
        (used, 3, true, 1),
    ] {
        let credential = Scripted::doing(&ways);
        let keeper = keeper_by_the_machine(&credential);
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let mut own: Option<Own> = None;
        let first = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
        first.unwrap();
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer good");
        if looks_between {
            let token = keeper.gets(Need::Good, &mut own, limit, &place).await;
            assert_eq!(token.unwrap().header(), "Bearer good");
        }
        assert_eq!(credential.calls(), before);
        sets_the_machine_forward(7_200 * SECOND);
        for _ in 0..2 {
            own.as_mut().unwrap().heard_a_no = true;
            let token = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
            assert_eq!(token.unwrap().header(), "Bearer old");
            // The next look has nothing to ask for.
            assert_eq!(credential.calls(), before + after);
        }
    }
}

/// Of two tokens that have run out, the newer one is less likely to be refused.
#[tokio::test(start_paused = true)]
async fn after_a_no_a_request_takes_over_a_newer_token_that_has_run_out_too() {
    let ways = ["one", "two", "three", "four", "five", "six"].map(|text| Way::Gives(text, 0));
    let credential = Scripted::doing(&ways);
    let keeper = keeper_asking(&credential, Arc::<HoldsRequestsBack>::default());
    let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
    let mut own: Option<Own> = None;
    let token = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
    assert_eq!(token.unwrap().header(), "Bearer two");
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer four");
    own.as_mut().unwrap().heard_a_no = true;
    let token = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
    assert_eq!(token.unwrap().header(), "Bearer four");
    // The "no" still counts at the look after the wait.
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer six");
    let token = keeper.gets(Need::Good, &mut own, limit, &place).await;
    assert_eq!(token.unwrap().header(), "Bearer six");
    assert_eq!(credential.calls(), 6);
}

/// A token that ran out has been fetched anew, and that one had run out when it came. A second fetch would follow. But before the request goes on, another
/// one has brought a newer token, which had run out too. After a "no", that one is taken over (decision 0133, point 7). Before that, only a good one is.
#[tokio::test(start_paused = true)]
async fn after_a_no_a_newer_token_goes_before_the_second_fetch() {
    for (heard_a_no, another_brings_one, expected, calls) in [
        (true, true, "Bearer three", 4),
        (true, false, "Bearer two", 3),
        (false, true, "Bearer four", 5),
    ] {
        let texts = ["one", "two", "three", "four"].map(|text| Way::Gives(text, 0));
        let ways = [&[Way::Gives("good", 3_600)], texts.as_slice()].concat();
        let credential = Scripted::doing(&ways);
        let keeper = keeper_by_the_machine(&credential);
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let mut own: Option<Own> = None;
        let first = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
        first.unwrap();
        sets_the_machine_forward(7_200 * SECOND);
        own.as_mut().unwrap().heard_a_no = heard_a_no;
        let mut asks = Box::pin(keeper.gets(Need::Fresh, &mut own, limit, &place));
        assert!(is_waiting(asks.as_mut()));
        // The answer is there by then, and the request has not looked at it.
        time::sleep(MILLISECOND).await;
        assert_eq!(credential.calls(), 2);
        if another_brings_one {
            // It has had both of its fetches.
            assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer three");
        }
        assert_eq!(asks.await.unwrap().header(), expected);
        assert_eq!(credential.calls(), calls);
    }
}

/// After a "no", the second fetch has been used too. What came has run out, and before the request takes it, another one has brought a newer token. The one
/// that is held decides (decision 0133, point 7): a newer one goes out though it had run out when it came, and one that was good and has run out since is
/// fetched anew (decision 0142, point 1). If what came is still held, it goes out as it is, whoever has found it good: the request has had its second fetch.
#[tokio::test(start_paused = true)]
async fn after_a_no_the_token_that_is_held_decides_also_if_the_answer_is_taken_late() {
    let never_good = [("two", 0), ("three", 0), ("four", 0)];
    let good_once = [("new", 10_800), ("three", 0), ("four", 0)];
    for (own_until, newer, brought, expected, calls) in [
        (0, never_good, "Bearer three", "Bearer three", 4),
        (0, good_once, "Bearer new", "Bearer three", 4),
        // It is the one that came, and the other request has found it good.
        (10_800, never_good, "Bearer one", "Bearer one", 2),
    ] {
        let first = [("good", 3_600), ("one", own_until)];
        let ways = [first.as_slice(), &newer].concat();
        let ways: Vec<_> = ways
            .into_iter()
            .map(|(text, until)| Way::Gives(text, until))
            .collect();
        let credential = Scripted::doing(&ways);
        let keeper = keeper_by_the_machine(&credential);
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let mut own: Option<Own> = None;
        let good = keeper.gets(Need::Fresh, &mut own, limit, &place).await;
        good.unwrap();
        sets_the_machine_forward(7_200 * SECOND);
        let mine = own.as_mut().unwrap();
        (mine.heard_a_no, mine.has_fetched_anew) = (true, true);
        let mut asks = Box::pin(keeper.gets(Need::Fresh, &mut own, limit, &place));
        assert!(is_waiting(asks.as_mut()));
        time::sleep(MILLISECOND).await;
        assert_eq!(credential.calls(), 2);
        assert_eq!(ask(&keeper, 60).await.unwrap(), brought);
        // By now, each of them has run out.
        sets_the_machine_forward(7_200 * SECOND);
        assert_eq!(asks.await.unwrap().header(), expected);
        assert_eq!(credential.calls(), calls);
    }
}

/// Before any "no", a request that has had its second fetch goes out with a token that has run out. That is the one that is held, also if another request
/// has brought it meanwhile (decision 0144, point 3).
#[tokio::test(start_paused = true)]
async fn before_a_no_the_one_that_is_held_goes_out_after_the_second_fetch() {
    let texts = ["one", "two", "three", "four"].map(|text| Way::Gives(text, 0));
    let credential = Scripted::doing(&texts);
    let keeper = keeper_by_the_machine(&credential);
    let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
    let mut own: Option<Own> = None;
    let mut asks = Box::pin(keeper.gets(Need::Fresh, &mut own, limit, &place));
    // It takes the first one, and lets the others run before it asks again.
    for calls in [1, 1, 2] {
        assert!(is_waiting(asks.as_mut()));
        time::sleep(MILLISECOND).await;
        assert_eq!(credential.calls(), calls);
    }
    assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer four");
    assert_eq!(asks.await.unwrap().header(), "Bearer four");
    assert_eq!(credential.calls(), 4);
}

/// The credential keeps its thread for 45 seconds, and the runtime has no other one. The attempt ends when the run is free to look, and the pause
/// counts from then (decision 0126, point 6).
#[tokio::test(start_paused = true)]
async fn an_attempt_that_blocks_the_only_thread_ends_when_that_is_free() {
    #[derive(Debug, Default)]
    struct Blocks(AtomicUsize);

    impl TokenCredential for Blocks {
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
            Box::pin(async {
                let call = self.0.fetch_add(1, Ordering::Relaxed);
                if call == 1 {
                    goes_on(45 * SECOND);
                }
                // If the late one were taken, the next requests would go out with it.
                let (text, seconds) = if call == 1 {
                    ("late", 3_600)
                } else {
                    ("old", 230)
                };
                let until = Duration::from_secs(super::token_keeper_tests::NOW + seconds);
                let until = azure_core::time::OffsetDateTime::UNIX_EPOCH + until;
                Ok(AccessToken::new(text, until))
            })
        }
    }

    starts_the_machine();
    let credential = Arc::<Blocks>::default();
    let keeper = Arc::new(TokenKeeper::new(
        Arc::clone(&credential) as _,
        Arc::<HoldsRequestsBack>::default(),
        Arc::default(),
        machine,
    ));
    ask(&keeper, 60).await.unwrap();
    time::advance(30 * SECOND).await;
    let begun = Instant::now();
    assert_eq!(ask(&keeper, 100).await.unwrap(), "Bearer old");
    assert_eq!(begun.elapsed(), 45 * SECOND);
    time::advance(30 * SECOND - MILLISECOND).await;
    ask(&keeper, 100).await.unwrap();
    assert_eq!(credential.0.load(Ordering::Relaxed), 2);
    time::advance(MILLISECOND).await;
    ask(&keeper, 100).await.unwrap();
    assert_eq!(credential.0.load(Ordering::Relaxed), 3);
}

/// The runtime of the credential's task ends, and the run goes on in another one. The credential has not failed.
#[test]
fn a_credential_whose_task_is_dropped_is_lost() {
    let (ends, stays) = (paused_runtime(), paused_runtime());
    let credential = Scripted::doing(&[Way::GivesAfter(SECOND, "late")]);
    let mut asked = AskedCredential::asking(ends.handle(), Shared::of(credential), |_| {});
    // One that has begun, and one that has not.
    ends.block_on(async { time::sleep(MILLISECOND).await });
    let not_begun = Scripted::doing(&[Way::Fails]);
    let mut not_begun = AskedCredential::asking(ends.handle(), Shared::of(not_begun), |_| {});
    ends.shutdown_background();
    stays.block_on(async {
        for asked in [&mut asked, &mut not_begun] {
            let came = (&mut asked.came).await.unwrap();
            assert!(matches!(came.what, Outcome::Lost), "{came:?}");
        }
    });
}

#[tokio::test]
async fn a_mistake_in_the_credentials_task_is_spruits() {
    let credential = Scripted::doing(&[Way::Gives("new", 60)]);
    let breaks = |_: &Came| panic::resume_unwind(Box::new("of Spruit"));
    let mut asked = AskedCredential::asking(&Handle::current(), Shared::of(credential), breaks);
    let came = (&mut asked.came).await.unwrap();
    assert!(matches!(came.what, Outcome::SpruitIsAtFault), "{came:?}");
}

/// Tasks can no longer be started there. The request fetches once more, and then it has no token, and does not go round for ever.
#[tokio::test(start_paused = true)]
async fn in_a_runtime_that_has_ended_a_request_has_no_token() {
    let ended = paused_runtime();
    let handle = ended.handle().clone();
    ended.shutdown_background();
    let credential = Scripted::doing(&[Way::Gives("new", 60)]);
    let keeper = keeper_asking(&credential, Arc::<HoldsRequestsBack>::default());
    let mut asks = Box::pin(ask(&keeper, 60));
    let mut polls = 0;
    let got = std::future::poll_fn(|context| {
        polls += 1;
        assert!(polls < 10);
        let _there = handle.enter();
        asks.as_mut().poll(context)
    })
    .await;
    assert_eq!(got, Err(EndReason::NoToken(WhyNoToken::Failed)));
    assert_eq!(credential.calls(), 0);
}

/// The desk's lock and the program's waker: it is called only when that is free, since it can do anything.
#[tokio::test(start_paused = true)]
async fn the_programs_waker_is_never_called_under_a_lock() {
    struct Looks {
        keeper: Arc<TokenKeeper>,
        calls: AtomicUsize,
        was_locked: AtomicBool,
    }

    impl Wake for Looks {
        fn wake(self: Arc<Self>) {
            self.calls.fetch_add(1, Ordering::Relaxed);
            if self.keeper.desk().is_locked() {
                self.was_locked.store(true, Ordering::Relaxed);
            }
        }
    }

    starts_the_machine();
    let credential = Scripted::doing(&[Way::GivesAfter(SECOND, "new"), Way::Fails]);
    let strategy = Arc::<HoldsRequestsBack>::default();
    let keeper = keeper_asking(&credential, Arc::clone(&strategy) as _);
    let looks = Arc::new(Looks {
        keeper: Arc::clone(&keeper),
        calls: AtomicUsize::default(),
        was_locked: AtomicBool::default(),
    });
    let mut asking = asks_for_a_page(&keeper, strategy, 5 * SECOND);
    let waker = Waker::from(Arc::clone(&looks));
    let mut context = Context::from_waker(&waker);
    while asking.poll_outcome(&mut context).is_pending() {
        time::sleep(100 * MILLISECOND).await;
    }
    assert!(looks.calls.load(Ordering::Relaxed) > 0);
    assert!(!looks.was_locked.load(Ordering::Relaxed));
}

/// An answer can wake somebody and drop something, so it goes out when the desk is free, also if the step breaks after it has settled that.
#[tokio::test(start_paused = true)]
async fn no_answer_goes_out_under_the_desks_lock() {
    struct Looks {
        desk: Arc<SharedDesk>,
        was_locked: OnceLock<bool>,
    }

    impl Wake for Looks {
        fn wake(self: Arc<Self>) {
            self.was_locked.set(self.desk.is_locked()).unwrap();
        }
    }

    for breaks in [false, true] {
        let desk = Arc::new(SharedDesk::new(machine));
        let run = SharedRun::new(TokenRun::new(
            Arc::clone(&desk),
            Arc::default(),
            Shared::of(Arc::<HoldsRequestsBack>::default()),
            Shared::of(Scripted::doing(&[Way::Fails])),
            FOR_STORAGE,
        ));
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
        let AskedHere::Waits { mut answer, .. } = asked else {
            panic!("no fetch")
        };
        let looks = Arc::new(Looks {
            desk: Arc::clone(&desk),
            was_locked: OnceLock::new(),
        });
        let waker = Waker::from(Arc::clone(&looks));
        let mut context = Context::from_waker(&waker);
        assert!(Pin::new(&mut answer).poll(&mut context).is_pending());
        let step = caught(|| {
            desk.step_without_date(|desk, out| {
                desk.is_gone(run.fetch(), HowGone::Lost, Instant::now(), out);
                if breaks {
                    panic::resume_unwind(Box::new("of Spruit"));
                }
            });
        });
        assert_eq!(step.is_err(), breaks);
        assert_eq!(looks.was_locked.get(), Some(&false), "{breaks}");
        assert!(matches!(answer.await, Ok(Answer::Lost)));
    }
}

/// The place of a request that leaves is the other end of its answer. As that goes, it wakes whoever waits for the answer, so both locks have to be free by
/// then: the desk's and the request's own.
#[tokio::test(start_paused = true)]
async fn nobody_is_woken_under_a_lock_as_a_request_leaves() {
    struct Looks {
        desk: Arc<SharedDesk>,
        place: HeldPlace,
        were_locked: OnceLock<(bool, bool)>,
    }

    impl Wake for Looks {
        fn wake(self: Arc<Self>) {
            let locked = (self.desk.is_locked(), self.place.is_locked());
            self.were_locked.set(locked).unwrap();
        }
    }

    for is_dropped_by_the_program in [true, false] {
        let desk = Arc::new(SharedDesk::new(machine));
        let run = SharedRun::new(TokenRun::new(
            Arc::clone(&desk),
            Arc::default(),
            Shared::of(Arc::<HoldsRequestsBack>::default()),
            Shared::of(Scripted::doing(&[Way::Fails])),
            FOR_STORAGE,
        ));
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
        let AskedHere::Waits {
            mut answer,
            keeping,
            ..
        } = asked
        else {
            panic!("no fetch")
        };
        let looks = Arc::new(Looks {
            desk: Arc::clone(&desk),
            place: place.clone(),
            were_locked: OnceLock::new(),
        });
        let waker = Waker::from(Arc::clone(&looks));
        let mut context = Context::from_waker(&waker);
        assert!(Pin::new(&mut answer).poll(&mut context).is_pending());
        if is_dropped_by_the_program {
            place.request_is_dropped();
        } else {
            drop(keeping);
        }
        assert_eq!(looks.were_locked.get(), Some(&(false, false)));
        assert!(answer.await.is_err());
    }
}

/// What a strategy panics with. It looks at both locks as it goes, and counts that if they are free.
///
/// `is_locked` says yes whoever holds the lock. So the tests with this have no runtime: the payload goes on the spot, and nobody else is there. In a thread
/// of its own, it could find a lock that the test's thread takes just afterwards, or come too late for one that was held as it was let go.
struct LooksForLocks {
    desk: Arc<SharedDesk>,
    place: HeldPlace,
    drops: Arc<AtomicUsize>,
}

impl LooksForLocks {
    fn panics(desk: &Arc<SharedDesk>, place: &HeldPlace, drops: &Arc<AtomicUsize>) -> SharedPanic {
        let looks = Self {
            desk: Arc::clone(desk),
            place: place.clone(),
            drops: Arc::clone(drops),
        };
        let panics = || panic::resume_unwind(Box::new(looks));
        SharedPanic::of(caught::<()>(panics).unwrap_err())
    }
}

impl Drop for LooksForLocks {
    fn drop(&mut self) {
        assert!(!self.desk.is_locked() && !self.place.is_locked());
        self.drops.fetch_add(1, Ordering::Relaxed);
    }
}

fn run_at(desk: &Arc<SharedDesk>) -> Arc<SharedRun> {
    SharedRun::new(TokenRun::new(
        Arc::clone(desk),
        Arc::default(),
        Shared::of(Arc::<HoldsRequestsBack>::default()),
        Shared::of(Scripted::doing(&[Way::Fails])),
        FOR_STORAGE,
    ))
}

/// What the strategy has panicked with, and nobody takes. The last request leaves before that is handed out, or with the answer in its hand. Whoever has the
/// last share then lets go of it, and both locks are free.
#[test]
fn a_panic_that_nobody_takes_goes_when_both_locks_are_free() {
    for leaves_first in [true, false] {
        let desk = Arc::new(SharedDesk::new(machine));
        let run = run_at(&desk);
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
        let AskedHere::Waits {
            answer, keeping, ..
        } = asked
        else {
            panic!("no fetch")
        };
        let drops = Arc::<AtomicUsize>::default();
        let panic = LooksForLocks::panics(&desk, &place, &drops);
        let hands_out = |panic: SharedPanic| {
            let now = Instant::now();
            desk.step_without_date(|desk, out| {
                // The test keeps no share of its own beyond the step. If nobody waits, the last one is in `out` then.
                let panic = panic;
                desk.strategy_panicked(run.fetch(), &panic, now, now, out);
            });
        };
        let request_leaves = || {
            place.request_is_dropped();
            drop((answer, keeping));
        };
        if leaves_first {
            request_leaves();
            assert_eq!(drops.load(Ordering::Relaxed), 0);
            hands_out(panic);
        } else {
            hands_out(panic);
            assert_eq!(drops.load(Ordering::Relaxed), 0);
            request_leaves();
        }
        assert_eq!(drops.load(Ordering::Relaxed), 1);
    }
}

/// The only share of the panic is with the fetch, in the place of the request. As that leaves, the panic goes with it, and both locks are free.
#[test]
fn a_panic_in_the_place_of_a_request_goes_when_both_locks_are_free() {
    for is_dropped_by_the_program in [true, false] {
        let desk = Arc::new(SharedDesk::new(machine));
        let run = run_at(&desk);
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
        let AskedHere::Waits {
            answer, keeping, ..
        } = asked
        else {
            panic!("no fetch")
        };
        let drops = Arc::<AtomicUsize>::default();
        let kept = Answer::StrategyPanicked {
            panic: LooksForLocks::panics(&desk, &place, &drops),
            also_after_the_limit: false,
        };
        desk.step_without_date(|desk, _| desk.keeps_an_answer(kept));
        // Nobody takes it at the other end.
        drop(answer);
        assert_eq!(drops.load(Ordering::Relaxed), 0);
        if is_dropped_by_the_program {
            place.request_is_dropped();
        } else {
            drop(keeping);
        }
        assert_eq!(drops.load(Ordering::Relaxed), 1);
    }
}

/// Whoever is the last to hold them, and whenever that is.
#[tokio::test(start_paused = true)]
async fn a_strategy_and_a_credential_may_panic_as_they_go() {
    static DROPPED: AtomicUsize = AtomicUsize::new(0);

    #[derive(Debug)]
    struct Bad;

    impl Drop for Bad {
        fn drop(&mut self) {
            DROPPED.fetch_add(1, Ordering::Relaxed);
            panic::resume_unwind(Box::new("as it goes"));
        }
    }

    #[derive(Debug)]
    struct BadStrategy(Bad);

    impl RetryStrategy for BadStrategy {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }
    }

    #[derive(Debug)]
    struct BadCredential(Arc<Scripted>, Bad);

    impl TokenCredential for BadCredential {
        fn get_token<'this, 'scopes, 'scope, 'options, 'answer>(
            &'this self,
            scopes: &'scopes [&'scope str],
            options: Option<TokenRequestOptions<'options>>,
        ) -> Pin<Box<dyn Future<Output = azure_core::Result<AccessToken>> + Send + 'answer>>
        where
            Self: 'answer,
            'this: 'answer,
            'scopes: 'answer,
            'scope: 'answer,
            'options: 'answer,
        {
            self.0.get_token(scopes, options)
        }
    }

    // The request and the keeper go first, or the run of the fetch does.
    for (way, more) in [
        (Way::GivesAfter(SECOND, "new"), 2 * SECOND),
        (Way::Gives("new", 3_600), Duration::ZERO),
    ] {
        let credential = Arc::new(BadCredential(Scripted::doing(&[way]), Bad));
        let keeper = Arc::new(TokenKeeper::new(
            credential,
            Arc::new(BadStrategy(Bad)),
            Arc::default(),
            machine,
        ));
        if more.is_zero() {
            ask(&keeper, 60).await.unwrap();
        } else {
            let mut asks = Box::pin(ask(&keeper, 60));
            assert!(is_waiting(asks.as_mut()));
        }
        let before = DROPPED.load(Ordering::Relaxed);
        drop(keeper);
        time::sleep(more + SECOND).await;
        assert_eq!(DROPPED.load(Ordering::Relaxed) - before, 2);
    }
}

/// It stands still in `ended` until the test lets it go.
struct BlocksInEnded {
    /// What it does when it is asked whether the try may go.
    may_send: fn(),
    is_told: SyncSender<TryResult>,
    goes_on: Mutex<Receiver<()>>,
}

impl std::fmt::Debug for BlocksInEnded {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("BlocksInEnded")
    }
}

impl RetryStrategy for BlocksInEnded {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        (self.may_send)();
        true
    }

    fn ended(&self, _what: &RetryContext, result: TryResult) {
        self.is_told.send(result).unwrap();
        self.goes_on.lock().unwrap().recv().unwrap();
    }
}

fn blocks_in_ended(may_send: fn()) -> (Arc<BlocksInEnded>, Receiver<TryResult>, SyncSender<()>) {
    let (is_told, told) = sync_channel(1);
    let (lets_go, goes_on) = sync_channel(1);
    let strategy = BlocksInEnded {
        may_send,
        is_told,
        goes_on: Mutex::new(goes_on),
    };
    (Arc::new(strategy), told, lets_go)
}

/// Spruit's own code panics in the run, and the strategy then stands still as it hears of its wait. Those who wait have their answers before that: what
/// can block is kept where the panic doesn't reach it.
#[test]
fn a_strategy_that_blocks_after_a_mistake_of_spruits_holds_nobody_up() {
    static BREAKS: AtomicBool = AtomicBool::new(false);

    fn clock() -> Duration {
        if BREAKS.swap(false, Ordering::Relaxed) {
            panic::resume_unwind(Box::new("of Spruit"));
        }
        Duration::ZERO
    }

    let runtime = Builder::new_multi_thread()
        .worker_threads(2)
        .enable_time()
        .build()
        .unwrap();
    let (strategy, told, lets_go) = blocks_in_ended(|| BREAKS.store(true, Ordering::Relaxed));
    let credential = Scripted::doing(&[Way::Fails]);
    let keeper = Arc::new(TokenKeeper::new(
        Arc::clone(&credential) as _,
        strategy,
        Arc::default(),
        clock,
    ));
    let got = runtime.block_on(async { ask(&keeper, 60).await });
    let at_fault = Err(EndReason::NoToken(WhyNoToken::SpruitIsAtFault));
    assert_eq!(got, at_fault);
    assert_eq!(told.recv().unwrap(), TryResult::Abandoned);
    lets_go.send(()).unwrap();
    assert_eq!(credential.calls(), 0);
}

/// The same, if the runtime ends in the middle of the credential's call: the one that waits in another runtime goes on before the strategy is told.
#[test]
fn a_strategy_that_blocks_after_a_loss_holds_nobody_up() {
    let [ends, stays] = [(); 2].map(|()| {
        Builder::new_multi_thread()
            .worker_threads(1)
            .enable_time()
            .build()
            .unwrap()
    });
    let (strategy, told, lets_go) = blocks_in_ended(|| {});
    let gates = Arc::default();
    let ways = [Way::Waits(Arc::clone(&gates)), Way::Fails];
    let credential = Scripted::doing(&ways);
    let keeper = keeper_asking(&credential, strategy);
    let first = ends.spawn({
        let keeper = Arc::clone(&keeper);
        async move { ask(&keeper, 60).await }
    });
    stays.block_on(gates[0].is_open());
    let joined = Arc::<OnceLock<()>>::default();
    let second = stays.spawn({
        let (keeper, joined) = (Arc::clone(&keeper), Arc::clone(&joined));
        async move {
            let mut asks = pin!(ask(&keeper, 60));
            assert!(is_waiting(asks.as_mut()));
            joined.set(()).unwrap();
            asks.await
        }
    });
    while joined.get().is_none() {
        std::thread::yield_now();
    }
    ends.shutdown_background();
    // The strategy stands still for the one fetch, and hears of the other all the same. The second can be over before it hears of the first.
    let both = [(); 2].map(|()| told.recv().unwrap());
    assert!(both.contains(&TryResult::Abandoned), "{both:?}");
    assert!(both.contains(&TryResult::Failed), "{both:?}");
    lets_go.send(()).unwrap();
    lets_go.send(()).unwrap();
    let got = stays.block_on(second).unwrap();
    assert_eq!(got, Err(EndReason::NoToken(WhyNoToken::Failed)));
    drop(first);
}

/// The way to one that waits breaks at a look at it, once.
#[derive(Clone)]
struct Breaking {
    looks_left: Rc<Cell<Option<usize>>>,
    heard: Rc<Cell<usize>>,
}

impl Reply for Breaking {
    fn send(self, _answer: Answer) {
        self.heard.set(self.heard.get() + 1);
    }

    fn is_gone(&self) -> bool {
        match self.looks_left.take() {
            Some(0) => panic::resume_unwind(Box::new("in the middle of a step")),
            Some(more) => self.looks_left.set(Some(more - 1)),
            None => {}
        }
        false
    }
}

/// A step breaks in the middle, with the lock in its hand, at each look at a place. Then the outermost layer ends the fetch, as after every mistake.
/// Each of those who wait hears one answer, by the one or the other.
#[tokio::test(start_paused = true)]
async fn a_step_that_breaks_in_the_middle_costs_nobody_an_answer() {
    type Step = fn(&mut TokenDesk<Breaking>, u64, Look, &mut Delivery<Breaking>);
    let steps: [(&str, Step); 5] = [
        ("limits", |desk, fetch, look, out| {
            desk.limits_are_over(fetch, look, out);
        }),
        ("a wait", |desk, fetch, look, out| {
            let wait = GrantedWait::new(look.now, 90 * SECOND);
            desk.wait_is_granted(fetch, wait, look, out);
        }),
        ("a no", |desk, fetch, look, out| {
            desk.try_may_not_go(fetch, look, out);
        }),
        ("a try", |desk, fetch, look, out| {
            desk.try_begins(fetch, look, out);
        }),
        ("a look", |desk, fetch, look, out| {
            let hub = StorageMemory::default();
            desk.looks_at_the_try(fetch, look.now, None, &hub, look, out);
        }),
    ];
    for (name, step) in steps {
        let mut broke = 0;
        for looks in 0.. {
            let looks_left = Rc::new(Cell::new(None));
            let mut desk = TokenDesk::default();
            let mut fetch = 0;
            let ears = [Some(60 * SECOND), None, Some(120 * SECOND)].map(|limit| {
                let ear = Breaking {
                    looks_left: Rc::clone(&looks_left),
                    heard: Rc::default(),
                };
                let limit = TimeLimit::starting_now(limit);
                let look = Look {
                    now: Instant::now(),
                    since_1970: Duration::ZERO,
                };
                let asked = desk.asks(Need::Fresh, None, limit, &mut Some(ear.clone()), look);
                let (Asked::Waits(member) | Asked::Begins(member)) = asked else {
                    panic!("{asked:?}")
                };
                fetch = member.fetch;
                ear.heard
            });
            looks_left.set(Some(looks));
            let look = Look {
                now: Instant::now() + 60 * SECOND,
                since_1970: 60 * SECOND,
            };
            let broken = panic::catch_unwind(panic::AssertUnwindSafe(|| {
                let mut out = Delivery::default();
                step(&mut desk, fetch, look, &mut out);
            }));
            let is_through = looks_left.take().is_some();
            broke += usize::from(broken.is_err());
            desk.is_gone(
                fetch,
                HowGone::SpruitIsAtFault,
                look.now,
                &mut Delivery::default(),
            );
            for heard in ears {
                assert_eq!(heard.get(), 1, "{name}, broken at look {looks}");
            }
            if is_through {
                break;
            }
        }
        assert!(broke > 0, "{name}");
    }
}

/// The strategy has panicked, and Spruit makes a mistake before it has handed that out. The panic came first, so whoever waits gets it. The pause
/// follows as after every mistake.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_goes_before_a_mistake_that_follows_it() {
    starts_the_machine();
    let desk = Arc::new(SharedDesk::new(machine));
    let run = SharedRun::new(TokenRun::new(
        Arc::clone(&desk),
        Arc::default(),
        Shared::of(Arc::<HoldsRequestsBack>::default()),
        Shared::of(Scripted::doing(&[Way::Fails])),
        FOR_STORAGE,
    ));
    let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
    let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
    let AskedHere::Waits {
        answer,
        begins: true,
        ..
    } = asked
    else {
        panic!("no new fetch")
    };
    let panic = caught(|| panic::resume_unwind(Box::new("of the strategy")));
    run.has_in_hand(SharedPanic::of(panic.unwrap_err()));
    let promise = |desk: &Arc<SharedDesk>| RunPromise::new(Arc::clone(desk), Arc::clone(&run));
    let begun = Instant::now();
    promise(&desk).was_at_fault();
    let got = answer.await.unwrap();
    assert!(matches!(got, Answer::StrategyPanicked { .. }), "{got:?}");
    // The second one finds no fetch, so it changes nothing.
    time::advance(SECOND).await;
    promise(&desk).was_at_fault();
    let (_, pause, _) = desk.step(|desk, look, _| {
        let (held, pause, is_there) = desk.shown(look);
        (held.is_some(), pause, is_there)
    });
    assert_eq!(pause, Some(begun + 30 * SECOND));
}

/// The credential has answered, and the runtime ends before the run has read that. The strategy hears how the try ended (decision 0132, point 4). For a request that
/// waits, the answer is lost with the fetch (point 3).
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_of_an_answer_that_nobody_has_read_if_the_runtime_ends() {
    #[derive(Debug, Default)]
    struct Hears(Mutex<Vec<TryResult>>);

    impl RetryStrategy for Hears {
        fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
            Some(Duration::ZERO)
        }

        fn ended(&self, _what: &RetryContext, result: TryResult) {
            self.0.lock().unwrap().push(result);
        }
    }

    for (way, result) in [
        (Way::Fails, TryResult::Failed),
        (Way::Gives("new", 60), TryResult::Answered),
    ] {
        starts_the_machine();
        let desk = Arc::new(SharedDesk::new(machine));
        let strategy = Arc::<Hears>::default();
        let run = SharedRun::new(TokenRun::new(
            Arc::clone(&desk),
            Arc::default(),
            Shared::of(Arc::clone(&strategy) as _),
            Shared::of(Scripted::doing(&[way])),
            FOR_STORAGE,
        ));
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let asked = place.asks(&desk, Need::Fresh, None, limit, &run).unwrap();
        let AskedHere::Waits {
            answer,
            keeping: _keeping,
            ..
        } = asked
        else {
            panic!("no fetch")
        };
        let promise = RunPromise::new(Arc::clone(&desk), Arc::clone(&run));
        let mut task = Box::pin(Promised::new(promise).around(run.is_carried_out()));
        // The credential's task runs then, and this one isn't polled again.
        assert!(is_waiting(task.as_mut()));
        time::sleep(SECOND).await;
        assert!(strategy.0.lock().unwrap().is_empty());
        drop(task);
        let answer = answer.await.unwrap();
        assert!(matches!(answer, Answer::Lost), "{answer:?}");
        assert_eq!(*strategy.0.lock().unwrap(), [result]);
    }
}

/// What happens to the time while the strategy hears of the token that has come, before the request that waits for it has looked at it.
#[derive(Debug)]
struct TakesItsTime {
    /// Done when the last of the tokens has come.
    then: fn(),
    tokens_before: AtomicUsize,
}

impl RetryStrategy for TakesItsTime {
    fn wait_before(&self, _next: &RetryContext) -> Option<Duration> {
        Some(Duration::ZERO)
    }

    fn ended(&self, _what: &RetryContext, _result: TryResult) {
        if self.tokens_before.fetch_sub(1, Ordering::Relaxed) == 0 {
            (self.then)();
        }
    }
}

/// After a "no", it counts what Spruit's looks at the token have found, and not whether it was good as the credential gave it (decision 0133, point 7).
#[tokio::test(start_paused = true)]
async fn after_a_no_the_looks_at_a_token_count_and_not_the_moment_when_it_came() {
    let runs_out_meanwhile: (&[Way], fn(), usize, usize) = (
        &[Way::Gives("first", 0), Way::Gives("second", 1)],
        || goes_on(2 * SECOND),
        1,
        2,
    );
    // The machine's clock was fast as the token came, and is right by the first look. Then the token does run out.
    let clock_is_set_back: (&[Way], fn(), usize, usize) = (
        &[Way::Gives("first", 0), Way::Gives("second", 3_600)],
        || sets_the_machine_back(100 * SECOND),
        0,
        2,
    );
    for (ways, then, tokens_before, calls) in [runs_out_meanwhile, clock_is_set_back] {
        starts_the_machine();
        // It has been looked at, so that it can be set back.
        machine();
        let credential = Scripted::doing(ways);
        let strategy = Arc::new(TakesItsTime {
            then,
            tokens_before: AtomicUsize::new(tokens_before),
        });
        let keeper = TokenKeeper::new(
            Arc::clone(&credential) as _,
            strategy,
            Arc::default(),
            machine,
        );
        let (limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
        let mut own = None;
        keeper
            .token(Need::Fresh, &mut own, limit, &place)
            .await
            .unwrap();
        own.as_mut().unwrap().heard_a_no = true;
        time::advance(200 * SECOND).await;
        let got = keeper
            .gets(Need::Good, &mut own, limit, &place)
            .await
            .unwrap();
        assert_eq!(got.header().to_str().unwrap(), "Bearer second");
        assert_eq!(credential.calls(), calls);
    }
}
