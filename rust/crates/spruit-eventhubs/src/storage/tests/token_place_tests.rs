//! Places at the token desk where nobody listens any more, and how answers leave it. The model knows of neither.

use std::cell::{Cell, RefCell};
use std::rc::Rc;
use std::time::Duration;

use azure_core::credentials::AccessToken;
use azure_core::time::OffsetDateTime;
use tokio::sync::oneshot;
use tokio::time::{self, Instant};

use crate::retry::StorageMemory;
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::run::{SharedPanic, caught};
use crate::retry::steps::WhyNoToken;
use crate::storage::token::Token;
use crate::storage::token_desk::{
    Answer, Asked, Came, Delivery, Goes, HowGone, LONGEST_ATTEMPT, Look, Member, Need, Outcome,
    Own, Reply, TokenDesk, TryLook,
};

const HOUR: Duration = Duration::from_secs(3_600);

/// One that waits, as the test sees it.
#[derive(Debug, Clone, Default)]
pub(super) struct Ear {
    is_gone: Rc<Cell<bool>>,
    pub(super) heard: Rc<RefCell<Vec<Answer>>>,
}

impl Reply for Ear {
    fn send(self, answer: Answer) {
        self.heard.borrow_mut().push(answer);
    }

    fn is_gone(&self) -> bool {
        self.is_gone.get()
    }
}

impl Ear {
    pub(super) fn heard(&self) -> usize {
        self.heard.borrow().len()
    }

    /// Nobody listens any more, and the place isn't given back.
    pub(super) fn goes(&self) {
        self.is_gone.set(true);
    }
}

pub(super) fn look() -> Look {
    Look {
        now: Instant::now(),
        since_1970: Duration::ZERO,
    }
}

/// A place at the desk, with an hour or without a limit.
pub(super) fn joins(desk: &mut TokenDesk<Ear>, limit: Option<Duration>) -> (Ear, Member) {
    let ear = Ear::default();
    let mut reply = Some(ear.clone());
    let limit = TimeLimit::starting_now(limit);
    let asked = desk.asks(Need::Fresh, None, limit, &mut reply, look());
    let (Asked::Waits(member) | Asked::Begins(member)) = asked else {
        panic!("{asked:?}")
    };
    (ear, member)
}

pub(super) fn token(runs_out: Duration) -> Token {
    Token::of(&AccessToken::new(
        "text",
        OffsetDateTime::UNIX_EPOCH + runs_out,
    ))
    .unwrap()
}

/// A desk that holds a token with a minute left.
pub(super) fn holding() -> TokenDesk<Ear> {
    let mut desk = TokenDesk::default();
    let (_, member) = joins(&mut desk, None);
    let mut out = Delivery::default();
    let token = token(Duration::from_secs(60));
    desk.token_is_stored(member.fetch, &token, look(), &mut out);
    desk
}

#[tokio::test(start_paused = true)]
async fn a_fetch_ends_when_nobody_listens_though_no_place_was_given_back() {
    for step in 0..4 {
        let mut desk = TokenDesk::default();
        let (ear, member) = joins(&mut desk, None);
        ear.is_gone.set(true);
        let mut out = Delivery::default();
        let goes = match step {
            0 => desk.limits_are_over(member.fetch, look(), &mut out),
            1 => desk.try_begins(member.fetch, look(), &mut out),
            2 => {
                let wait = GrantedWait::new(Instant::now(), Duration::ZERO);
                desk.wait_is_granted(member.fetch, wait, look(), &mut out)
            }
            _ => desk.try_may_not_go(member.fetch, look(), &mut out),
        };
        assert_eq!(goes, Goes::Over, "{step}");
        assert!(desk.time(member.fetch, look()).is_none(), "{step}");
    }
}

/// A request lets go of its answer first, and gives its place back right after. The fetch can look in between.
#[test]
fn one_that_has_let_go_of_its_answer_is_gone() {
    let (way, answer) = oneshot::channel::<Answer>();
    assert!(!Reply::is_gone(&way));
    drop(answer);
    assert!(Reply::is_gone(&way));
}

#[tokio::test(start_paused = true)]
async fn the_strategy_hears_of_no_time_that_only_a_gone_one_has() {
    let mut desk = TokenDesk::default();
    let (ear, member) = joins(&mut desk, None);
    joins(&mut desk, Some(HOUR));
    ear.is_gone.set(true);
    assert_eq!(desk.time(member.fetch, look()).unwrap().left, Some(HOUR));
}

#[tokio::test(start_paused = true)]
async fn a_token_for_nobody_does_not_count_for_the_hub() {
    let mut desk = TokenDesk::default();
    let hub = StorageMemory::default();
    let (ear, member) = joins(&mut desk, None);
    ear.is_gone.set(true);
    let what = Outcome::Token(token(HOUR));
    let at = Instant::now();
    let came = Came { at, what };
    let mut out = Delivery::default();
    let said = desk.looks_at_the_try(member.fetch, at, Some(&came), &hub, look(), &mut out);
    assert_eq!(said, TryLook::EndedAbandoned);
    assert!(!hub.allows_another_try(crate::retry::RetryFailure::NoToken));
}

/// Spruit sees both at once. What the try has come to counts only if no other one is allowed.
#[tokio::test(start_paused = true)]
async fn a_last_failure_goes_before_the_end_of_all_limits() {
    for has_had_a_token in [false, true] {
        let mut desk = TokenDesk::default();
        let limit = Duration::from_secs(1);
        let (ear, member) = joins(&mut desk, Some(limit));
        let hub = StorageMemory::default();
        if has_had_a_token {
            hub.token_came();
        }
        let called = Instant::now();
        let look = Look {
            now: called + limit,
            since_1970: limit,
        };
        let what = Outcome::None;
        let came = Came { at: called, what };
        let mut out = Delivery::default();
        let said = desk.looks_at_the_try(member.fetch, called, Some(&came), &hub, look, &mut out);
        assert_eq!(said, TryLook::EndedFailed);
        drop(out);
        let heard = ear.heard.borrow();
        let is_right = if has_had_a_token {
            matches!(heard.as_slice(), [Answer::TimeIsUp])
        } else {
            matches!(heard.as_slice(), [Answer::NoToken(WhyNoToken::Failed)])
        };
        assert!(is_right, "{has_had_a_token}: {heard:?}");
    }
}

/// A "no" to a try isn't the end of the fetch, so the limit counts.
#[tokio::test(start_paused = true)]
async fn a_no_of_the_strategy_at_the_limit_is_the_end_of_the_time() {
    let mut desk = TokenDesk::default();
    let limit = Duration::from_secs(1);
    let (ear, member) = joins(&mut desk, Some(limit));
    let look = Look {
        now: Instant::now() + limit,
        since_1970: limit,
    };
    let mut out = Delivery::default();
    assert_eq!(
        desk.try_may_not_go(member.fetch, look, &mut out),
        Goes::Over
    );
    drop(out);
    let heard = ear.heard.borrow();
    assert!(matches!(heard.as_slice(), [Answer::TimeIsUp]), "{heard:?}");
}

/// A program that has left is no reason for a pause.
#[tokio::test(start_paused = true)]
async fn a_try_that_is_cut_off_for_nobody_was_abandoned() {
    let mut desk = holding();
    let (ear, member) = joins(&mut desk, None);
    let called = Instant::now();
    ear.is_gone.set(true);
    let look = Look {
        now: called + LONGEST_ATTEMPT,
        since_1970: LONGEST_ATTEMPT,
    };
    let mut out = Delivery::default();
    let hub = StorageMemory::default();
    let said = desk.looks_at_the_try(member.fetch, called, None, &hub, look, &mut out);
    assert_eq!(said, TryLook::EndedAbandoned);
    let (_, pause, _) = desk.shown(look);
    assert_eq!(pause, None);
}

/// Whoever waited has gone without giving the place back. The attempt is given up then, whatever it has brought, and no pause follows (decision 0133, point 5,
/// first exception).
#[tokio::test(start_paused = true)]
async fn an_attempt_that_everybody_has_left_brings_no_pause() {
    for what in [Some(Outcome::Token(token(HOUR))), Some(Outcome::None), None] {
        let mut desk = holding();
        let (ear, member) = joins(&mut desk, None);
        ear.is_gone.set(true);
        let now = Instant::now();
        let came = what.map(|what| Came { at: now, what });
        let hub = StorageMemory::default();
        let mut out = Delivery::default();
        let said = desk.looks_at_the_try(member.fetch, now, came.as_ref(), &hub, look(), &mut out);
        assert_eq!(said, TryLook::EndedAbandoned, "{came:?}");
        let (held, pause, has_fetch) = desk.shown(look());
        assert!(held.is_some() && !has_fetch);
        assert_eq!(pause, None, "{came:?}");
    }
}

/// Of the two that wait after the 30 seconds, one had time before that, but listens no more, and the other came only later. So the attempt was made for nobody
/// who is still there: it was given up, no pause follows, and the late one asks again.
#[tokio::test(start_paused = true)]
async fn an_attempt_that_only_a_late_one_still_waits_for_was_abandoned() {
    let mut desk = holding();
    let (gone, member) = joins(&mut desk, None);
    let called = Instant::now();
    time::advance(LONGEST_ATTEMPT + Duration::from_secs(1)).await;
    let (late, _) = joins(&mut desk, None);
    gone.goes();
    let hub = StorageMemory::default();
    let mut out = Delivery::default();
    let said = desk.looks_at_the_try(member.fetch, called, None, &hub, look(), &mut out);
    assert_eq!(said, TryLook::EndedAbandoned);
    drop(out);
    let heard = late.heard.borrow();
    assert!(matches!(heard.as_slice(), [Answer::AskAgain]), "{heard:?}");
    let (_, pause, _) = desk.shown(look());
    assert_eq!(pause, None);
}

/// How a fetch ends once its attempt is over.
#[derive(Debug, Clone, Copy)]
enum End {
    TheStrategyPanics,
    TheLastOneLeaves,
    AllLimitsAreOver,
}

/// The attempt was over twenty seconds before the fetch. The pause counts from the attempt's end, whatever that has brought and whatever comes after it
/// (decision 0133, point 5).
#[tokio::test(start_paused = true)]
async fn a_pause_follows_each_attempt_however_its_fetch_ends() {
    let twenty_seconds = Duration::from_secs(20);
    for brings_a_token in [false, true] {
        for end in [
            End::TheStrategyPanics,
            End::TheLastOneLeaves,
            End::AllLimitsAreOver,
        ] {
            let mut desk = holding();
            let (_ear, member) = joins(&mut desk, Some(2 * twenty_seconds));
            see_it_run_out_and_come_back(&mut desk);
            time::advance(twenty_seconds).await;
            let hub = StorageMemory::default();
            hub.token_came();
            let at = Instant::now();
            let what = if brings_a_token {
                Outcome::Token(token(HOUR))
            } else {
                Outcome::None
            };
            let came = Came { at, what };
            let mut out = Delivery::default();
            let fetch = member.fetch;
            // The look at it is late.
            time::advance(twenty_seconds / 2).await;
            let said = desk.looks_at_the_try(fetch, at, Some(&came), &hub, look(), &mut out);
            let expected = if brings_a_token {
                TryLook::TokenCame
            } else {
                TryLook::Failed
            };
            assert_eq!(said, expected);
            time::advance(twenty_seconds / 2).await;
            let (_, _, has_fetch) = desk.shown(look());
            assert!(has_fetch, "it goes on after the attempt");
            let goes = match end {
                End::TheStrategyPanics => {
                    let panic = SharedPanic::of(caught(|| panic!("made up")).unwrap_err());
                    let now = Instant::now();
                    desk.strategy_panicked(fetch, &panic, now, now, &mut out)
                }
                End::TheLastOneLeaves => desk.leaves(member, &mut out),
                End::AllLimitsAreOver => desk.limits_are_over(fetch, look(), &mut out),
            };
            assert_eq!(goes, Goes::Over, "{end:?}");
            let (held, pause, has_fetch) = desk.shown(look());
            assert!(held.is_some() && !has_fetch);
            let expected = Some(at + Duration::from_secs(30));
            assert_eq!(pause, expected, "{end:?}, {brings_a_token}");
        }
    }
}

/// A new token has come, and the strategy hangs as it hears of it. The pause is over by now. Whoever has a good token uses it. Whoever has none waits
/// for that fetch, also if storage has only just refused the old one (decision 0133, point 1).
#[tokio::test(start_paused = true)]
async fn one_with_a_good_token_does_not_wait_for_a_strategy_that_hangs() {
    let minute = Duration::from_secs(60);
    for (is_refused, since_1970, joins) in [
        (false, Duration::ZERO, false),
        (true, Duration::ZERO, true),
        (false, minute, true),
    ] {
        let mut desk = holding();
        let (_ear, member) = self::joins(&mut desk, None);
        let at = Instant::now();
        let what = Outcome::Token(token(HOUR));
        let came = Came { at, what };
        let hub = StorageMemory::default();
        let mut out = Delivery::default();
        desk.answer_is_received(member.fetch, &came, &hub);
        desk.looks_at_the_try(member.fetch, at, Some(&came), &hub, look(), &mut out);
        time::advance(minute).await;
        let look = Look {
            since_1970,
            ..look()
        };
        if is_refused {
            desk.good_token(look).unwrap().was_refused();
        }
        let mut reply = Some(Ear::default());
        let limit = TimeLimit::starting_now(None);
        let asked = desk.asks(Need::Fresh, None, limit, &mut reply, look);
        match asked {
            Asked::Has { mark, .. } => {
                assert!(!joins);
                assert!(desk.good_token(look).unwrap().is(&mark));
            }
            Asked::Waits(newcomer) => {
                assert!(joins);
                assert_eq!(newcomer.fetch, member.fetch);
            }
            Asked::Begins(_) | Asked::TimeIsUp => panic!("{asked:?}"),
        }
    }
}

/// Nobody waits any more, so the attempt was given up. A pause from an earlier attempt stays.
#[tokio::test(start_paused = true)]
async fn an_attempt_that_is_given_up_brings_no_pause() {
    for one_had_failed in [false, true] {
        let mut desk = holding();
        let (_ear, member) = joins(&mut desk, None);
        see_it_run_out_and_come_back(&mut desk);
        let hub = StorageMemory::default();
        hub.token_came();
        let mut out = Delivery::default();
        let at = Instant::now();
        if one_had_failed {
            let what = Outcome::None;
            let came = Came { at, what };
            desk.looks_at_the_try(member.fetch, at, Some(&came), &hub, look(), &mut out);
        }
        time::advance(Duration::from_secs(10)).await;
        desk.try_begins(member.fetch, look(), &mut out);
        assert_eq!(desk.leaves(member, &mut out), Goes::Over);
        let (_, pause, _) = desk.shown(look());
        assert_eq!(
            pause,
            one_had_failed.then_some(at + Duration::from_secs(30))
        );
    }
}

/// A fetch for a token that had run out, which is good again since the machine's clock was set back.
fn needed_until_the_clock_was_set_back() -> (TokenDesk<Ear>, Ear, Member) {
    let mut desk = holding();
    let (ear, member) = joins(&mut desk, None);
    see_it_run_out_and_come_back(&mut desk);
    (desk, ear, member)
}

/// From then on, the fetch is needed, and the token is good all the same.
fn see_it_run_out_and_come_back(desk: &mut TokenDesk<Ear>) {
    let run_out = Look {
        since_1970: Duration::from_secs(60),
        ..look()
    };
    assert!(desk.good_token(run_out).is_none());
    assert!(desk.good_token(look()).is_some());
}

/// The fetch was needed, and stays so. So whoever has waited hears why no token comes. Whether a good one is held is for its own look (decision 0144, point
/// 1). No attempt went out, so no pause follows.
#[tokio::test(start_paused = true)]
async fn a_token_that_is_good_again_does_not_hide_that_the_strategy_has_given_up() {
    let (mut desk, ear, member) = needed_until_the_clock_was_set_back();
    let mut out = Delivery::default();
    let goes = desk.strategy_gives_up(member.fetch, WhyNoToken::Refused, look(), &mut out);
    assert_eq!(goes, Goes::Over);
    drop(out);
    let heard = ear.heard.borrow();
    assert!(
        matches!(heard.as_slice(), [Answer::NoToken(WhyNoToken::Refused)]),
        "{heard:?}"
    );
    let (_, pause, _) = desk.shown(look());
    assert_eq!(pause, None);
}

/// The fetch goes on for the one that has the time. The other two have none for so long a wait, and one of them asks only now.
#[tokio::test(start_paused = true)]
async fn a_token_that_is_good_again_is_used_if_the_wait_is_too_long() {
    let minute = Duration::from_secs(60);
    for is_good_again in [true, false] {
        let mut desk = holding();
        let (patient, member) = joins(&mut desk, None);
        let (short, _) = joins(&mut desk, Some(minute));
        see_it_run_out_and_come_back(&mut desk);
        let since_1970 = if is_good_again {
            Duration::ZERO
        } else {
            minute
        };
        let look = Look {
            since_1970,
            ..look()
        };
        let mut out = Delivery::default();
        let wait = GrantedWait::new(look.now, 2 * minute);
        let goes = desk.wait_is_granted(member.fetch, wait, look, &mut out);
        assert_eq!(goes, Goes::On);
        drop(out);
        assert_eq!(patient.heard(), 0);
        let heard = short.heard.borrow();
        let mut reply = Some(Ear::default());
        let limit = TimeLimit::starting_now(Some(minute));
        let asked = desk.asks(Need::Fresh, None, limit, &mut reply, look);
        let is_right = if is_good_again {
            matches!(asked, Asked::Has { .. })
        } else {
            matches!(asked, Asked::TimeIsUp)
        };
        // The one that has waited looks for itself, just before it would end.
        let is_right = is_right && matches!(heard.as_slice(), [Answer::TimeIsUp]);
        assert!(is_right, "{is_good_again}: {heard:?}, {asked:?}");
    }
}

/// The strategy gives up ten seconds after the attempt.
#[tokio::test(start_paused = true)]
async fn the_pause_counts_from_the_last_attempt_if_the_strategy_gives_up() {
    let (mut desk, _, member) = needed_until_the_clock_was_set_back();
    let hub = StorageMemory::default();
    hub.token_came();
    let at = Instant::now();
    let what = Outcome::None;
    let came = Came { at, what };
    let mut out = Delivery::default();
    let said = desk.looks_at_the_try(member.fetch, at, Some(&came), &hub, look(), &mut out);
    assert_eq!(said, TryLook::Failed);
    time::advance(Duration::from_secs(10)).await;
    desk.strategy_gives_up(member.fetch, WhyNoToken::GivenUp, look(), &mut out);
    let (_, pause, _) = desk.shown(look());
    assert_eq!(pause, Some(at + Duration::from_secs(30)));
}

/// Whoever still has time gets the panic also beside a gone one, and nobody gets it in the place of a gone one.
#[tokio::test(start_paused = true)]
async fn a_gone_one_has_no_time_when_the_strategy_panics() {
    let mut desk = TokenDesk::default();
    let limit = Duration::from_secs(1);
    let (gone, member) = joins(&mut desk, None);
    let (late, _) = joins(&mut desk, Some(limit));
    gone.is_gone.set(true);
    let called = Instant::now();
    let look = Look {
        now: called + limit,
        since_1970: limit,
    };
    let panic = SharedPanic::of(caught(|| panic!("made up")).unwrap_err());
    let mut out = Delivery::default();
    desk.strategy_panicked(member.fetch, &panic, called, look.now, &mut out);
    drop(out);
    let heard = late.heard.borrow();
    let is_for_it = matches!(
        heard.as_slice(),
        [Answer::StrategyPanicked {
            also_after_the_limit: true,
            ..
        }]
    );
    assert!(is_for_it, "{heard:?}");
}

#[tokio::test(start_paused = true)]
async fn each_answer_goes_out_once_and_only_when_the_delivery_is_dropped() {
    let mut desk = TokenDesk::default();
    let (first, member) = joins(&mut desk, None);
    let (second, _) = joins(&mut desk, None);
    let mut out = Delivery::default();
    let now = Instant::now();
    let known = desk.is_gone(member.fetch, HowGone::Lost, now, &mut out);
    assert_eq!(known, None);
    assert_eq!((first.heard(), second.heard()), (0, 0));
    // The fetch has ended, so this changes nothing.
    desk.is_gone(member.fetch, HowGone::SpruitIsAtFault, now, &mut out);
    drop(out);
    for ear in [first, second] {
        let heard = ear.heard.borrow();
        assert!(matches!(heard.as_slice(), [Answer::Lost]), "{heard:?}");
    }
}

/// What a place holds is let go with the delivery, and never while the desk is locked.
#[tokio::test(start_paused = true)]
async fn a_place_that_is_given_back_leaves_with_the_delivery() {
    let mut desk = TokenDesk::default();
    let (ear, member) = joins(&mut desk, None);
    let mut out = Delivery::default();
    assert_eq!(desk.leaves(member, &mut out), Goes::Over);
    assert_eq!(Rc::strong_count(&ear.heard), 2);
    drop(out);
    assert_eq!(Rc::strong_count(&ear.heard), 1);
    assert_eq!(ear.heard(), 0);
}

/// A new token has a second more than the good old one. Nobody who waited for it looks at it before it has run out.
#[derive(Debug, Clone, Copy)]
enum Before {
    /// It comes beside the good old one.
    ItIsStored,
    /// The old one has run out before, and a request that didn't wait finds the new one good.
    AnotherLooks,
    /// The same, and the try of another request goes out with it.
    ATryGoesOut,
    Nothing,
}

/// The strategy says no to a request whose try has had its second fetch. If the token that is held was good and has run out since, Spruit fetches. If it had
/// run out when it came, the request goes on with it (decision 0133, point 7). It was good if Spruit has found it good once: as it took the place of a good
/// one, or at a look by any request.
#[tokio::test(start_paused = true)]
async fn what_settles_whether_a_token_had_run_out_when_it_came() {
    let at = |seconds| Look {
        now: Instant::now(),
        since_1970: Duration::from_secs(seconds),
    };
    let no_limit = TimeLimit::starting_now(None);
    for before in [
        Before::ItIsStored,
        Before::AnotherLooks,
        Before::ATryGoesOut,
        Before::Nothing,
    ] {
        let mut desk = holding();
        let (_ear, member) = joins(&mut desk, None);
        let new = token(Duration::from_secs(61));
        let is_stored_at = if matches!(before, Before::ItIsStored) {
            59
        } else {
            60
        };
        let mut out = Delivery::default();
        desk.token_is_stored(member.fetch, &new, at(is_stored_at), &mut out);
        drop(out);
        if matches!(before, Before::AnotherLooks) {
            let asked = desk.asks(Need::Good, None, no_limit, &mut None, at(60));
            assert!(matches!(asked, Asked::Has { had_run_out, .. } if !had_run_out));
        }
        if matches!(before, Before::ATryGoesOut) {
            assert!(desk.try_goes_out(at(60)).unwrap().is_good);
        }
        let own = Own {
            mark: new.mark(),
            had_run_out: true,
            heard_a_no: true,
            has_fetched_anew: true,
            needs_a_newer_one: false,
        };
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Good, Some(&own), no_limit, &mut reply, at(61));
        if matches!(before, Before::Nothing) {
            assert!(matches!(asked, Asked::Has { had_run_out, .. } if had_run_out));
            // Somebody sets the clock back, and a look finds it good. Then it was good, also once it has run out again.
            assert!(desk.good_token(at(60)).is_some());
            let asked = desk.asks(Need::Good, Some(&own), no_limit, &mut reply, at(61));
            assert!(matches!(asked, Asked::Begins(_)), "{asked:?}");
        } else {
            assert!(matches!(asked, Asked::Begins(_)), "{before:?}: {asked:?}");
        }
    }
}

/// When one that waits leaves: by giving its place back, or only by listening no more.
#[derive(Debug, Clone, Copy)]
enum Leaves {
    Before,
    After,
    ByVanishing,
}

/// What a step has come to, as far as anybody can see it.
type Seen = (String, bool, Option<Instant>, bool, bool, Vec<String>);

type Step = fn(&mut TokenDesk<Ear>, u64, &StorageMemory, &mut Delivery<Ear>) -> String;

fn answers(desk: &mut TokenDesk<Ear>, fetch: u64, what: &Outcome, hub: &StorageMemory) {
    let came = Came {
        at: Instant::now(),
        what: what.clone(),
    };
    desk.answer_is_received(fetch, &came, hub);
}
fn looks(
    desk: &mut TokenDesk<Ear>,
    fetch: u64,
    what: Outcome,
    hub: &StorageMemory,
    out: &mut Delivery<Ear>,
) -> String {
    let at = Instant::now();
    let came = Came { at, what };
    format!(
        "{:?}",
        desk.looks_at_the_try(fetch, at, Some(&came), hub, look(), out)
    )
}

/// Each step that the run, the credential's task or the outermost layer can make.
fn steps() -> [(&'static str, Step); 12] {
    [
        ("a wait", |desk, fetch, _, out| {
            let wait = GrantedWait::new(Instant::now(), Duration::ZERO);
            format!("{:?}", desk.wait_is_granted(fetch, wait, look(), out))
        }),
        ("gives up", |desk, fetch, _, out| {
            let why = WhyNoToken::Refused;
            format!("{:?}", desk.strategy_gives_up(fetch, why, look(), out))
        }),
        ("a no", |desk, fetch, _, out| {
            format!("{:?}", desk.try_may_not_go(fetch, look(), out))
        }),
        ("a try", |desk, fetch, _, out| {
            format!("{:?}", desk.try_begins(fetch, look(), out))
        }),
        ("the limits", |desk, fetch, _, out| {
            format!("{:?}", desk.limits_are_over(fetch, look(), out))
        }),
        ("a token is received", |desk, fetch, hub, _| {
            answers(desk, fetch, &Outcome::Token(token(HOUR)), hub);
            String::new()
        }),
        ("a look at a token", |desk, fetch, hub, out| {
            looks(desk, fetch, Outcome::Token(token(HOUR)), hub, out)
        }),
        ("a look at none", |desk, fetch, hub, out| {
            looks(desk, fetch, Outcome::None, hub, out)
        }),
        ("a look at a loss", |desk, fetch, hub, out| {
            looks(desk, fetch, Outcome::Lost, hub, out)
        }),
        ("the storing", |desk, fetch, _, out| {
            let new = token(HOUR);
            format!("{:?}", desk.token_is_stored(fetch, &new, look(), out))
        }),
        ("a loss", |desk, fetch, _, out| {
            let now = Instant::now();
            format!("{:?}", desk.is_gone(fetch, HowGone::Lost, now, out))
        }),
        ("a panic", |desk, fetch, _, out| {
            let panic = SharedPanic::of(caught(|| panic!("made up")).unwrap_err());
            let now = Instant::now();
            format!("{:?}", desk.strategy_panicked(fetch, &panic, now, now, out))
        }),
    ]
}

/// Somebody leaves, and this step comes. Gives what can be seen after both.
fn plays(step: Step, leaves: Leaves, another_stays: bool) -> Seen {
    let mut desk = holding();
    let hub = StorageMemory::default();
    let (ear, member) = joins(&mut desk, None);
    let stays = another_stays.then(|| joins(&mut desk, None).0);
    match leaves {
        Leaves::Before => drop(desk.leaves(member, &mut Delivery::default())),
        Leaves::ByVanishing => ear.goes(),
        Leaves::After => {}
    }
    let mut out = Delivery::default();
    let said = step(&mut desk, member.fetch, &hub, &mut out);
    desk.leaves(member, &mut out);
    drop(out);
    let (held, pause, has_fetch) = desk.shown(look());
    let is_new = held.is_some_and(|held| held.is_good(HOUR.checked_sub(LONGEST_ATTEMPT).unwrap()));
    let heard = stays.map(|stays| {
        let heard = stays.heard.borrow();
        heard.iter().map(|answer| format!("{answer:?}")).collect()
    });
    let has_had_one = hub.allows_another_try(crate::retry::RetryFailure::NoToken);
    (
        said,
        is_new,
        pause,
        has_fetch,
        has_had_one,
        heard.unwrap_or_default(),
    )
}

/// Between the moment when nobody listens any more and the one when the place is given back, the run can make a step. Then it is as if the request had left
/// right before that step, or right after it.
#[tokio::test(start_paused = true)]
async fn one_that_vanishes_has_left_before_the_step_or_after_it() {
    for (name, step) in steps() {
        for another_stays in [false, true] {
            let [before, after, vanished] = [Leaves::Before, Leaves::After, Leaves::ByVanishing]
                .map(|leaves| plays(step, leaves, another_stays));
            assert!(
                vanished == before || vanished == after,
                "{name}, {another_stays}: {vanished:?} is neither {before:?} nor {after:?}"
            );
        }
    }
}
