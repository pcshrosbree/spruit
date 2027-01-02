//! Which token a try goes out with, and what a 401 says then: the one that is held counts, at each look and as the try goes out (decision 0133, point 8,
//! decision 0144 and decision 0146).

use std::collections::VecDeque;
use std::fmt::Debug;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::sync::oneshot;
use tokio::time;

use super::asking::{Answer, Tries, page_with_one_file, question, request_of};
use super::entry_tests::properties;
use super::file_part_tests::{answer_with, listed};
use super::machine::{
    is_waiting, machine, sets_the_machine_back, sets_the_machine_forward, starts_the_machine,
};
use super::server::{SECRET, Server, Step, answer, one_file};
use super::token_keeper_tests::{Scripted, Way, ask};
use super::token_place_tests::{holding, joins, look, token};
use super::token_tests::tokens;
use crate::date_clock::since_1970;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::Shared;
use crate::retry::run::{Request, RequestError, Sender, SharedPanic, caught, start};
use crate::retry::steps::{EndReason, WhyNoToken};
use crate::retry::strategy::RetryStrategy;
use crate::retry::{RequestKind, RetryContext, RetryFailure, TryResult};
use crate::storage::Unusable;
use crate::storage::container::{Container, KindSender, PageSender, PartSender};
use crate::storage::entry_address::EntryAddress;
use crate::storage::entry_kind::EntryKind;
use crate::storage::file_part::FilePart;
use crate::storage::held_place::HeldPlace;
use crate::storage::list_page::WhichPage;
use crate::storage::lookup::Lookup;
use crate::storage::progress::Progress;
use crate::storage::shared_desk::Way as WayBack;
use crate::storage::token::{Mark, Token};
use crate::storage::token_desk::{
    Answer as Told, Asked, Delivery, HowGone, Look, Need, Own, TokenDesk,
};
use crate::storage::token_keeper::TokenKeeper;

const MINUTE: Duration = Duration::from_secs(60);
const MILLISECOND: Duration = Duration::from_millis(1);

/// The machine's clock can jump, and a fetch may fail once.
fn keeper(ways: &[Way]) -> (Arc<TokenKeeper>, Arc<Scripted>) {
    starts_the_machine();
    let credential = Scripted::doing(ways);
    let keeper = TokenKeeper::new(
        Arc::clone(&credential) as _,
        Tries::at_most(1),
        Arc::default(),
        machine,
    );
    (Arc::new(keeper), credential)
}

fn container(server: &Server, keeper: &Arc<TokenKeeper>) -> Container {
    let lookup = Lookup::of_the_system(Arc::default());
    Container::with(server.container(), Arc::clone(keeper), lookup, since_1970).unwrap()
}

/// Storage takes no token but those from this request on.
async fn refusing_until(number: usize, then: Vec<u8>) -> Server {
    Server::with(move |request| {
        let refusal = answer("401 Unauthorized", b"");
        let step = if request < number {
            refusal
        } else {
            then.clone()
        };
        vec![Step::Send(step)]
    })
    .await
}

fn held(keeper: &TokenKeeper) -> Token {
    let held = keeper.desk().step_without_date(|desk, _| desk.held_token());
    held.unwrap()
}

/// What happens to the token while the strategy decides whether the try may go out.
#[derive(Debug, Clone, Copy)]
enum Meanwhile {
    Nothing,
    RunsOut,
    /// Storage refuses it to another request.
    IsRefused,
}

/// How a try has ended, and the failure and the status that the strategy was told before it.
type Heard = (TryResult, Option<RetryFailure>, Option<u16>);

struct Decides {
    keeper: Arc<TokenKeeper>,
    meanwhile: Mutex<VecDeque<Meanwhile>>,
    heard: Mutex<Vec<Heard>>,
}

impl RetryStrategy for Decides {
    fn wait_before(&self, next: &RetryContext) -> Option<Duration> {
        (next.failed_tries < 5).then_some(Duration::ZERO)
    }

    fn may_send(&self, _next: &RetryContext) -> bool {
        let meanwhile = self.meanwhile.lock().unwrap().pop_front();
        match meanwhile.unwrap() {
            Meanwhile::Nothing => {}
            Meanwhile::RunsOut => sets_the_machine_forward(11 * MINUTE),
            Meanwhile::IsRefused => held(&self.keeper).was_refused(),
        }
        true
    }

    fn ended(&self, what: &RetryContext, result: TryResult) {
        let mut heard = self.heard.lock().unwrap();
        heard.push((result, what.last_failure, what.http_status));
    }
}

/// The request's outcome, and what its strategy has heard of each try: the result, and the failure before it.
async fn decided<S: Sender>(
    keeper: &Arc<TokenKeeper>,
    kind: RequestKind,
    sender: S,
    meanwhile: &[Meanwhile],
) -> (Result<S::Answer, RequestError>, Vec<Heard>) {
    let strategy = Arc::new(Decides {
        keeper: Arc::clone(keeper),
        meanwhile: Mutex::new(meanwhile.iter().copied().collect()),
        heard: Mutex::default(),
    });
    let request = Request {
        number: 1,
        kind,
        limit: None,
    };
    let shared: Arc<dyn RetryStrategy> = Arc::<Decides>::clone(&strategy);
    let hub = Arc::clone(keeper.hub());
    let outcome = start(request, Shared::of(shared), hub, sender)
        .unwrap()
        .outcome()
        .await;
    let heard = strategy.heard.lock().unwrap().clone();
    (outcome, heard)
}

const FAILED: Heard = (TryResult::Failed, None, None);
const THEN_ANSWERED: Heard = (TryResult::Answered, Some(RetryFailure::NoToken), None);

/// The token is good before `may_send`. If it is still good as the try goes out, a 401 ends the request. If it has run out by then, or storage has refused it
/// to another request, the try has failed with "no token", and the next one goes out with a new token.
#[tokio::test]
async fn a_401_ends_a_request_only_if_the_token_was_good_as_the_try_went_out() {
    for meanwhile in [Meanwhile::Nothing, Meanwhile::RunsOut, Meanwhile::IsRefused] {
        let server = refusing_until(1, answer("200 OK", &one_file())).await;
        let (keeper, credential) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 7_200)]);
        ask(&keeper, 60).await.unwrap();
        let sender = PageSender::asking(container(&server, &keeper), WhichPage::default());
        let kind = RequestKind::ListFiles;
        let (outcome, heard) =
            decided(&keeper, kind, sender, &[meanwhile, Meanwhile::Nothing]).await;
        let page: Answer = outcome.unwrap();
        if matches!(meanwhile, Meanwhile::Nothing) {
            assert_eq!(page.unwrap_err().why, Unusable::Refused);
            assert_eq!(heard, [(TryResult::Answered, None, None)]);
            assert_eq!(tokens(&server), ["Bearer x"]);
            assert_eq!(credential.calls(), 1);
        } else {
            assert_eq!(page, Ok(page_with_one_file()), "{meanwhile:?}");
            assert_eq!(heard, [FAILED, THEN_ANSWERED], "{meanwhile:?}");
            assert_eq!(tokens(&server), ["Bearer x", "Bearer y"]);
            assert_eq!(credential.calls(), 2);
        }
    }
}

/// The one more try is for both reasons together.
#[tokio::test]
async fn a_request_has_one_more_chance_and_no_second_one() {
    use Meanwhile::{IsRefused, RunsOut};
    for meanwhile in [
        [RunsOut, RunsOut],
        [IsRefused, RunsOut],
        [RunsOut, IsRefused],
    ] {
        let server = Server::always(answer("401 Unauthorized", b"")).await;
        let (keeper, credential) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 1_200)]);
        ask(&keeper, 60).await.unwrap();
        let sender = PageSender::asking(container(&server, &keeper), WhichPage::default());
        let (outcome, heard) = decided(&keeper, RequestKind::ListFiles, sender, &meanwhile).await;
        let error = outcome.unwrap().unwrap_err();
        assert_eq!(error.why, Unusable::Refused, "{meanwhile:?}");
        assert_eq!(heard, [FAILED, THEN_ANSWERED]);
        assert_eq!(tokens(&server), ["Bearer x", "Bearer y"]);
        assert_eq!(credential.calls(), 2);
    }
}

/// The fetch for the one more try brings none. The error still says how storage has refused the last one.
#[tokio::test]
async fn without_a_token_for_the_one_more_try_the_error_names_the_refusal() {
    let server = Server::always(answer("401 Unauthorized", b"")).await;
    let (keeper, _) = keeper(&[Way::Gives("x", 600), Way::Fails]);
    ask(&keeper, 60).await.unwrap();
    let sender = PageSender::asking(container(&server, &keeper), WhichPage::default());
    let meanwhile = [Meanwhile::RunsOut];
    let (outcome, heard) = decided(&keeper, RequestKind::ListFiles, sender, &meanwhile).await;
    let Err(RequestError::Ended { end, head }) = outcome else {
        panic!("{outcome:?}");
    };
    assert_eq!(end.reason, EndReason::NoToken(WhyNoToken::GivenUp));
    assert_eq!(end.last_failure, Some(RetryFailure::NoToken));
    assert_eq!(head.unwrap().status, 401);
    assert_eq!(heard, [FAILED]);
}

/// Another refusal than a 401 says nothing of the token, and neither does a failure that can pass.
#[tokio::test]
async fn only_a_401_is_about_the_token() {
    for status in ["403 Forbidden", "503 Busy"] {
        let server = Server::always(answer(status, b"")).await;
        let (keeper, credential) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 7_200)]);
        ask(&keeper, 60).await.unwrap();
        let sender = PageSender::asking(container(&server, &keeper), WhichPage::default());
        let meanwhile = [Meanwhile::IsRefused; 5];
        let (outcome, heard) = decided(&keeper, RequestKind::ListFiles, sender, &meanwhile).await;
        let failures: Vec<_> = heard.iter().map(|heard| heard.1).collect();
        if status.starts_with("403") {
            assert_eq!(outcome.unwrap().unwrap_err().why, Unusable::Refused);
            assert_eq!(failures, [None]);
            assert_eq!(credential.calls(), 1);
        } else {
            assert!(outcome.is_err());
            assert!(
                !failures.contains(&Some(RetryFailure::NoToken)),
                "{failures:?}"
            );
        }
    }
}

/// The first try goes out with a token that was refused, and storage is busy. The second one has a good token. If that is refused, the request ends: what was
/// known of the first token says nothing of this one.
#[tokio::test]
async fn each_try_counts_with_the_token_that_it_went_out_with() {
    let server = Server::with(|number| {
        let status = if number == 0 {
            "503 Busy"
        } else {
            "401 Unauthorized"
        };
        vec![Step::Send(answer(status, b""))]
    })
    .await;
    let (keeper, credential) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 7_200)]);
    ask(&keeper, 60).await.unwrap();
    let sender = PageSender::asking(container(&server, &keeper), WhichPage::default());
    let meanwhile = [Meanwhile::IsRefused, Meanwhile::Nothing, Meanwhile::Nothing];
    let (outcome, heard) = decided(&keeper, RequestKind::ListFiles, sender, &meanwhile).await;
    assert_eq!(outcome.unwrap().unwrap_err().why, Unusable::Refused);
    let results: Vec<_> = heard.iter().map(|heard| heard.0).collect();
    assert_eq!(results, [TryResult::Failed, TryResult::Answered]);
    assert_eq!(tokens(&server), ["Bearer x", "Bearer y"]);
    assert_eq!(credential.calls(), 2);
}

/// The question about one entry has a sender of its own.
#[tokio::test]
async fn a_question_about_an_entry_has_its_one_more_chance_too() {
    let server = refusing_until(1, properties("200 OK", "")).await;
    let (keeper, _) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 7_200)]);
    ask(&keeper, 60).await.unwrap();
    let address = EntryAddress::of("a/b").unwrap();
    let sender = KindSender::asking(container(&server, &keeper), address);
    let meanwhile = [Meanwhile::RunsOut, Meanwhile::Nothing];
    let (outcome, heard) = decided(&keeper, RequestKind::ReadFile, sender, &meanwhile).await;
    assert!(matches!(outcome.unwrap(), Ok(EntryKind::File(_))));
    assert_eq!(heard, [FAILED, THEN_ANSWERED]);
    assert_eq!(tokens(&server), ["Bearer x", "Bearer y"]);
}

/// So has the request for a file.
#[tokio::test]
async fn a_request_for_a_file_has_its_one_more_chance_too() {
    let server = refusing_until(1, answer_with(b"file", "0x8D")).await;
    let (keeper, _) = keeper(&[Way::Gives("x", 600), Way::Gives("y", 7_200)]);
    ask(&keeper, 60).await.unwrap();
    let part = FilePart::whole(&listed(Some(4))).unwrap();
    let sender = PartSender::asking(container(&server, &keeper), part, Progress::default());
    let meanwhile = [Meanwhile::RunsOut, Meanwhile::Nothing];
    let (outcome, heard) = decided(&keeper, RequestKind::ReadFile, sender, &meanwhile).await;
    assert_eq!(outcome.unwrap(), Ok(b"file".to_vec()));
    assert_eq!(heard, [FAILED, THEN_ANSWERED]);
    assert_eq!(tokens(&server), ["Bearer x", "Bearer y"]);
}

/// Another request has brought a newer one after the last look. It goes out, also if storage has refused it by then, or if it has run out.
#[tokio::test(start_paused = true)]
async fn a_try_goes_out_with_the_token_that_is_held_then() {
    let mut desk = holding();
    let old = desk.held_token().unwrap();
    let (_ear, member) = joins(&mut desk, None);
    let newer = token(2 * MINUTE);
    desk.token_is_stored(member.fetch, &newer, look(), &mut Delivery::default());
    let run_out = crate::storage::token_desk::Look {
        since_1970: 2 * MINUTE,
        ..look()
    };
    assert!(!old.is(&newer.mark()));
    for (look, is_good) in [(look(), true), (run_out, false)] {
        let out = desk.try_goes_out(look).unwrap();
        assert!(out.token.is(&newer.mark()));
        assert_eq!(out.is_good, is_good);
    }
    newer.was_refused();
    let out = desk.try_goes_out(look()).unwrap();
    assert!(out.token.is(&newer.mark()));
    assert!(!out.is_good);
}

/// During an early fetch, the old token runs out by the machine's clock, and then that is set back. If nobody has looked meanwhile, the fetch stays an early
/// one, and is cut off after 30 seconds. If somebody has, it is needed, and brings the new token (decision 0144, point 2).
#[tokio::test(start_paused = true)]
async fn a_token_that_runs_out_during_an_early_fetch_has_done_so_only_if_somebody_has_seen_it() {
    for is_seen in [false, true] {
        let ways = [Way::Gives("old", 240), Way::GivesAfter(MINUTE, "new")];
        let (keeper, credential) = keeper(&ways);
        assert_eq!(ask(&keeper, 60).await.unwrap(), "Bearer old");
        // The pause after the first fetch is over then.
        time::sleep(MINUTE / 2).await;
        let mut asks = Box::pin(ask(&keeper, 600));
        assert!(is_waiting(asks.as_mut()));
        time::sleep(MILLISECOND).await;
        assert_eq!(credential.calls(), 2);
        sets_the_machine_forward(5 * MINUTE);
        if is_seen {
            let good = keeper.desk().step(|desk, look, _| desk.good_one(look));
            assert!(good.is_none());
        }
        sets_the_machine_back(5 * MINUTE);
        let expected = if is_seen { "Bearer new" } else { "Bearer old" };
        assert_eq!(asks.await.unwrap(), expected);
    }
}

/// What the desk holds as a request goes on.
#[derive(Debug, Clone, Copy, PartialEq)]
enum Holds {
    AGoodOne,
    OneThatHasRunOut,
    OneThatWasRefused,
    None,
}

/// However a fetch has ended, a good token that is held as the request goes on is used. Without one, the request hears how the fetch has ended, or asks anew.
/// A limit that is over goes before a good token, and a panic of the strategy does too (decision 0144, point 1, and decision 0133, points 3 and 4).
#[tokio::test(start_paused = true)]
async fn what_a_request_does_goes_by_the_token_that_is_held_as_it_goes_on() {
    let panicked = |also_after_the_limit| {
        let panic = caught::<()>(|| panic!("of the strategy")).unwrap_err();
        Told::StrategyPanicked {
            panic: SharedPanic::of(panic),
            also_after_the_limit,
        }
    };
    let no_token = Told::NoToken(WhyNoToken::Failed);
    // What was told, what follows without a good token, whether a good one goes first, and what follows once the limit is over.
    let cases = [
        (Told::LookAtTheDesk, "AsksAgain", true, "TimeIsUp"),
        (Told::AskAgain, "AsksAgain", false, "TimeIsUp"),
        (Told::TimeIsUp, "Ends(TimeIsUp)", true, "TimeIsUp"),
        (no_token, "Ends(NoToken(Failed))", true, "NoToken(Failed)"),
        (Told::Lost, "WasLost", true, "TimeIsUp"),
        (
            Told::SpruitIsAtFault,
            "Ends(NoToken(SpruitIsAtFault))",
            true,
            "TimeIsUp",
        ),
        (panicked(false), "Ends(StrategyPanicked(", false, "TimeIsUp"),
        (
            panicked(true),
            "Ends(StrategyPanicked(",
            false,
            "StrategyPanicked(",
        ),
    ];
    for holds in [
        Holds::AGoodOne,
        Holds::OneThatHasRunOut,
        Holds::OneThatWasRefused,
        Holds::None,
    ] {
        let (keeper, _) = keeper(&[Way::Gives("held", 600)]);
        if holds != Holds::None {
            ask(&keeper, 60).await.unwrap();
        }
        match holds {
            Holds::OneThatHasRunOut => sets_the_machine_forward(11 * MINUTE),
            Holds::OneThatWasRefused => held(&keeper).was_refused(),
            Holds::AGoodOne | Holds::None => {}
        }
        let is_good = holds == Holds::AGoodOne;
        for (told, without, good_goes_first, once_over) in &cases {
            let in_time = TimeLimit::starting_now(None);
            let then = format!("{:?}", keeper.takes(told.clone(), in_time, false, false));
            let expected = if is_good && *good_goes_first {
                "Has(Mark)"
            } else {
                without
            };
            assert!(then.starts_with(expected), "{holds:?}, {told:?}: {then}");

            let is_over = TimeLimit::starting_now(Some(Duration::ZERO));
            let then = format!("{:?}", keeper.takes(told.clone(), is_over, false, false));
            let hears_no_token = matches!(told, Told::NoToken(_));
            let expected = if is_good && hears_no_token {
                "TimeIsUp"
            } else {
                once_over
            };
            let expected = format!("Ends({expected}");
            assert!(then.starts_with(&expected), "{holds:?}, {told:?}: {then}");
        }
    }
}

/// Before the request looks, storage has refused what came for it, and another request, which has left since, has brought a newer one that had run out. The
/// fetch that follows is no second one, so there can be another. If its own had run out when it came, that fetch is the second one.
#[tokio::test(start_paused = true)]
async fn a_newer_token_that_has_run_out_uses_up_no_second_fetch() {
    let with_a_refusal = [("x", 3_600), ("y", 0), ("z", 0), ("w", 0), ("more", 0)];
    let without = [("x", 0), ("y", 0), ("z", 0), ("more", 0)];
    for (ways, is_refused, sent) in [(&with_a_refusal[..], true, "w"), (&without[..], false, "z")] {
        let ways: Vec<_> = ways
            .iter()
            .map(|(text, seconds)| Way::Gives(text, *seconds))
            .collect();
        let (keeper, credential) = keeper(&ways);
        let no_limit = TimeLimit::starting_now(None);
        let (place, others) = (HeldPlace::default(), HeldPlace::default());
        let (mut own, mut none) = (None, None);
        let mut asks = Box::pin(keeper.gets(Need::Fresh, &mut own, no_limit, &place));
        assert!(is_waiting(asks.as_mut()));
        time::sleep(MILLISECOND).await;
        if is_refused {
            held(&keeper).was_refused();
        }
        let mut other = Box::pin(keeper.gets(Need::Fresh, &mut none, no_limit, &others));
        assert!(is_waiting(other.as_mut()));
        time::sleep(MILLISECOND).await;
        assert_eq!(credential.calls(), 2);
        drop(other);
        let got = asks.await.unwrap();
        assert_eq!(got.header().to_str().unwrap(), format!("Bearer {sent}"));
        assert_eq!(credential.calls(), if is_refused { 4 } else { 3 });
    }
}

/// Storage refuses everything, and many ask at once. Each request that fetches once more has another one's refusal behind it, so the credential is called no
/// more often than so many times for each request.
#[tokio::test]
async fn a_storage_that_refuses_every_token_costs_a_few_calls_for_each_request() {
    // A good token: one try. One that has run out when it comes: two fetches before each of the two tries.
    for (seconds, most) in [(3_600, 1), (0, 4)] {
        for count in [1, 2, 8, 32] {
            let server = Server::always(answer("401 Unauthorized", b"")).await;
            let (keeper, credential) = keeper(&[Way::Gives("refused", seconds)]);
            let container = container(&server, &keeper);
            let asking: Vec<_> = (0..count)
                .map(|_| {
                    let sender = PageSender::asking(container.clone(), WhichPage::default());
                    request_of(keeper.hub(), sender, &Tries::at_most(5))
                })
                .collect();
            for mut asking in asking {
                let outcome = asking.outcome().await.unwrap();
                assert_eq!(outcome.unwrap_err().why, Unusable::Refused);
            }
            let calls = credential.calls();
            assert!(calls <= most * count, "{count} requests, {calls} calls");
        }
    }
}

/// What those who wait are told goes from task to task. It says which token has come, and has nothing of it: a mark is a pointer to two notes.
#[tokio::test(start_paused = true)]
async fn nothing_that_a_request_is_told_or_remembers_holds_a_token() {
    fn shows(what: impl Debug) -> String {
        format!("{what:?}{what:#?}")
    }

    assert_eq!(size_of::<Mark>(), size_of::<usize>());
    let (keeper, _) = keeper(&[Way::Gives(SECRET, 600)]);
    let mut own = None;
    let place = HeldPlace::default();
    let no_limit = TimeLimit::starting_now(None);
    keeper
        .token(Need::Fresh, &mut own, no_limit, &place)
        .await
        .unwrap();
    let mark = held(&keeper).mark();
    let out = keeper.try_goes_out().unwrap();
    for text in [
        shows(Told::Came(mark.clone())),
        shows(keeper.takes(Told::Came(mark), no_limit, false, false)),
        shows(own),
        shows(out),
    ] {
        assert!(!text.is_empty() && !text.contains(SECRET), "{text}");
    }
}

/// A question that nobody holds back goes as before.
#[tokio::test]
async fn a_good_token_costs_nothing_more() {
    let server = Server::always(properties("200 OK", "")).await;
    let (keeper, credential) = keeper(&[Way::Gives("x", 600)]);
    for _ in 0..3 {
        let address = EntryAddress::of("a/b").unwrap();
        let sender = KindSender::asking(container(&server, &keeper), address);
        let kind = question(sender, &Tries::at_most(1)).outcome().await;
        assert!(matches!(kind.unwrap(), Ok(EntryKind::File(_))));
    }
    assert_eq!(credential.calls(), 1);
}

/// The number of the fetch that is under way, or of a new one.
fn fetch(desk: &mut TokenDesk<WayBack>, look: Look) -> u64 {
    let mut way = Some(oneshot::channel().0);
    let asked = desk.asks(
        Need::Fresh,
        None,
        TimeLimit::starting_now(None),
        &mut way,
        look,
    );
    match asked {
        Asked::Waits(member) | Asked::Begins(member) => member.fetch,
        Asked::Has { .. } | Asked::TimeIsUp => panic!("{asked:?}"),
    }
}

/// The runtime of its fetch has ended, and before the request goes on, another one's fetch brings a token that has run out. After a "no", such a one would do, but
/// after a loss, each fetches anew (decision 0132, point 3).
#[tokio::test(start_paused = true)]
async fn after_a_loss_a_request_fetches_although_another_token_has_come() {
    let (keeper, credential) = keeper(&[Way::Gives("new", 60)]);
    let old = token(MINUTE);
    let mut own = Some(Own {
        mark: token(MINUTE).mark(),
        had_run_out: false,
        heard_a_no: true,
        has_fetched_anew: false,
        needs_a_newer_one: false,
    });
    let (no_limit, place) = (TimeLimit::starting_now(None), HeldPlace::default());
    let mut asks = Box::pin(keeper.gets(Need::Fresh, &mut own, no_limit, &place));
    assert!(is_waiting(asks.as_mut()));
    keeper.desk().step(|desk, look, out| {
        let lost = fetch(desk, look);
        desk.is_gone(lost, HowGone::Lost, look.now, out);
    });
    keeper.desk().step(|desk, look, out| {
        let of_another = fetch(desk, look);
        desk.token_is_stored(of_another, &old, look, out);
    });
    let token = asks.await.unwrap();
    assert!(!token.is(&old.mark()));
    assert_eq!(
        (token.header(), credential.calls()),
        (&"Bearer new".parse().unwrap(), 1)
    );
}
