//! Single steps of the token desk, each rule by name. The random orders beside the model go through them too, but not in every run.

use std::time::Duration;

use tokio::time::{self, Instant};

use super::token_place_tests::{Ear, holding, joins, look, token};
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::run::{SharedPanic, caught};
use crate::retry::steps::WhyNoToken;
use crate::retry::{RetryFailure, StorageMemory, TryResult};
use crate::storage::token_desk::{
    Answer, Asked, Came, Delivery, Goes, HowGone, LONGEST_ATTEMPT, Look, Member, Need, Outcome,
    Own, Taken, TokenDesk, TryLook,
};

const SECOND: Duration = Duration::from_secs(1);
/// By the machine's clock, the token that is held is good then.
const GOOD: Duration = Duration::ZERO;
/// By then, it has run out.
const RUN_OUT: Duration = Duration::from_secs(60);

fn at(now: Instant, since_1970: Duration) -> Look {
    Look { now, since_1970 }
}

/// An early try, which one request waits for, and when the credential was called.
fn early_try(begins: Duration) -> (TokenDesk<Ear>, Ear, Member, Instant) {
    let mut desk = holding();
    let (ear, member) = joins(&mut desk, None);
    let called = Instant::now();
    let goes = desk.try_begins(member.fetch, at(called, begins), &mut Delivery::default());
    assert_eq!(goes, Goes::On);
    (desk, ear, member, called)
}

/// The run looks at the try, and nothing has come of it.
fn sees(desk: &mut TokenDesk<Ear>, fetch: u64, called: Instant, look: Look) -> TryLook {
    let hub = StorageMemory::default();
    desk.looks_at_the_try(fetch, called, None, &hub, look, &mut Delivery::default())
}

/// Who sees that the old token has run out, before the machine's clock is set back. Or storage refuses it, and nobody has looked since.
#[derive(Debug, Clone, Copy)]
enum Seen {
    AsTheTryBegins,
    ByTheRun,
    AtTheMarkByARequest,
    AfterTheMarkByARequest,
    RefusedAfterTheMark,
}

/// Whoever has seen it, the try is needed from then on, so nothing cuts it off after its 30 seconds (decision 0107, point 4). It counts also if that was
/// only after them, as long as the try hasn't been cut off yet, and so does a refusal (decision 0152, point 3).
#[tokio::test(start_paused = true)]
async fn a_try_is_needed_once_anybody_has_seen_the_token_run_out() {
    for seen in [
        Seen::AsTheTryBegins,
        Seen::ByTheRun,
        Seen::AtTheMarkByARequest,
        Seen::AfterTheMarkByARequest,
        Seen::RefusedAfterTheMark,
    ] {
        let begins = if matches!(seen, Seen::AsTheTryBegins) {
            RUN_OUT
        } else {
            GOOD
        };
        let (mut desk, _ear, member, called) = early_try(begins);
        let mark = called + LONGEST_ATTEMPT;
        match seen {
            Seen::AsTheTryBegins => {}
            Seen::ByTheRun => {
                let look = at(called + SECOND, RUN_OUT);
                assert_eq!(sees(&mut desk, member.fetch, called, look), TryLook::GoesOn);
            }
            Seen::AtTheMarkByARequest => {
                assert!(desk.good_token(at(mark, RUN_OUT)).is_none());
            }
            Seen::AfterTheMarkByARequest => {
                assert!(desk.good_token(at(mark + SECOND, RUN_OUT)).is_none());
            }
            Seen::RefusedAfterTheMark => desk.held_token().unwrap().was_refused(),
        }
        let look = at(mark + 2 * SECOND, GOOD);
        let said = sees(&mut desk, member.fetch, called, look);
        assert_eq!(said, TryLook::GoesOn, "{seen:?}");
    }
}

/// A timer is always a little late. Nobody has seen the old token run out before this look. If it has done so by now, the try is needed, whether that was
/// before the end of the 30 seconds or after it (decision 0152, point 3).
#[tokio::test(start_paused = true)]
async fn a_late_look_goes_by_the_old_token_as_it_is_then() {
    let late = Duration::from_millis(10);
    let not_yet = late + Duration::from_millis(1);
    for (ran_out_after, expected) in [
        (Duration::from_secs(28), TryLook::GoesOn),
        (LONGEST_ATTEMPT, TryLook::GoesOn),
        (LONGEST_ATTEMPT + late, TryLook::GoesOn),
        (LONGEST_ATTEMPT + not_yet, TryLook::EndedFailed),
    ] {
        let begins = RUN_OUT - ran_out_after;
        let (mut desk, _ear, member, called) = early_try(begins);
        let after = LONGEST_ATTEMPT + late;
        let look = at(called + after, begins + after);
        let said = sees(&mut desk, member.fetch, called, look);
        assert_eq!(said, expected, "run out after {ran_out_after:?}");
    }
}

/// The old token has run out by this late look, but the time of the only request has too. So the try goes on for nobody, and the 30 seconds count as before: it has
/// failed if the request had time left as they ended, and a late token is dropped (decision 0126, point 7, and decision 0152, point 3).
#[tokio::test(start_paused = true)]
async fn after_the_thirty_seconds_no_try_goes_on_for_nobody() {
    for a_token_came in [false, true] {
        for seen_by_another in [false, true] {
            let mut desk = holding();
            let (_ear, member) = joins(&mut desk, Some(LONGEST_ATTEMPT + SECOND));
            let called = Instant::now();
            desk.try_begins(member.fetch, at(called, GOOD), &mut Delivery::default());
            let mark = called + LONGEST_ATTEMPT;
            if seen_by_another {
                assert!(desk.good_token(at(mark, RUN_OUT)).is_none());
            }
            let look = at(mark + 2 * SECOND, RUN_OUT);
            let came = a_token_came.then(|| Came {
                at: mark + SECOND,
                what: Outcome::Token(token(2 * RUN_OUT)),
            });
            let hub = StorageMemory::default();
            let mut out = Delivery::default();
            let said =
                desk.looks_at_the_try(member.fetch, called, came.as_ref(), &hub, look, &mut out);
            let which = format!("a token came: {a_token_came}, seen by another: {seen_by_another}");
            assert_eq!(said, TryLook::EndedFailed, "{which}");
            let (_, pause, _) = desk.shown(at(look.now, GOOD));
            assert_eq!(pause, Some(look.now + Duration::from_secs(30)), "{which}");
        }
    }
}

/// The try has gone on past its 30 seconds as a needed one. Then its request's time runs out too, and nothing has come of it: that is no failure.
#[tokio::test(start_paused = true)]
async fn a_try_that_has_gone_on_is_given_up_once_nobody_has_time() {
    let mut desk = holding();
    let (_ear, member) = joins(&mut desk, Some(LONGEST_ATTEMPT + 2 * SECOND));
    let called = Instant::now();
    let mark = called + LONGEST_ATTEMPT;
    desk.try_begins(member.fetch, at(called, GOOD), &mut Delivery::default());
    for (now, expected) in [
        (mark + SECOND, TryLook::GoesOn),
        (mark + 2 * SECOND, TryLook::EndedAbandoned),
    ] {
        let said = sees(&mut desk, member.fetch, called, at(now, RUN_OUT));
        assert_eq!(said, expected);
    }
}

/// The old token was seen to be bad before the 30 seconds were over, and again after them. From the first of these looks on, the fetch is a needed one, and they mean
/// nothing to it. So once nobody has any time left, its try is given up, and hasn't failed.
#[tokio::test(start_paused = true)]
async fn the_first_look_that_finds_the_old_token_bad_counts() {
    let mut desk = holding();
    let (ear, member) = joins(&mut desk, Some(LONGEST_ATTEMPT + 2 * SECOND));
    let called = Instant::now();
    let mark = called + LONGEST_ATTEMPT;
    let goes = desk.try_begins(member.fetch, at(called, GOOD), &mut Delivery::default());
    assert_eq!(goes, Goes::On);
    for now in [called + SECOND, mark + SECOND] {
        assert!(desk.good_token(at(now, RUN_OUT)).is_none());
        // The fetch is still there, and somebody waits for it.
        assert!(desk.time(member.fetch, at(now, RUN_OUT)).is_some());
        assert_eq!(ear.heard(), 0);
    }
    let said = sees(
        &mut desk,
        member.fetch,
        called,
        at(mark + 2 * SECOND, RUN_OUT),
    );
    assert_eq!(said, TryLook::EndedAbandoned);
    let heard = ear.heard.borrow();
    assert!(matches!(heard.as_slice(), [Answer::TimeIsUp]), "{heard:?}");
}

/// The first look comes a second late, and the token had run out by the mark. The clock is set back only after that.
#[tokio::test(start_paused = true)]
async fn a_try_that_has_gone_on_past_its_mark_is_never_cut_off() {
    let (mut desk, _ear, member, called) = early_try(GOOD);
    let mark = called + LONGEST_ATTEMPT;
    for look in [
        at(mark + SECOND, RUN_OUT + SECOND),
        at(mark + 2 * SECOND, GOOD),
    ] {
        assert_eq!(sees(&mut desk, member.fetch, called, look), TryLook::GoesOn);
    }
}

/// The limit of the first one ends with the 30 seconds, and the second one comes at that very moment. So nobody had waited who still had time.
#[tokio::test(start_paused = true)]
async fn one_that_comes_as_the_thirty_seconds_end_asks_again() {
    let mut desk = holding();
    let (first, member) = joins(&mut desk, Some(LONGEST_ATTEMPT + SECOND));
    time::advance(SECOND).await;
    let called = Instant::now();
    time::advance(LONGEST_ATTEMPT).await;
    let (second, _) = joins(&mut desk, None);
    let said = sees(&mut desk, member.fetch, called, look());
    assert_eq!(said, TryLook::EndedAbandoned);
    let (first, second) = (first.heard.borrow(), second.heard.borrow());
    let is_right = matches!(first.as_slice(), [Answer::TimeIsUp])
        && matches!(second.as_slice(), [Answer::AskAgain]);
    assert!(is_right, "{first:?}, {second:?}");
}

/// One limit ran out while the strategy was still being asked. The other request has time, so it alone gets the panic.
#[tokio::test(start_paused = true)]
async fn a_panic_goes_only_to_those_who_still_have_time() {
    let mut desk = TokenDesk::default();
    let (short, member) = joins(&mut desk, Some(SECOND));
    let (long, _) = joins(&mut desk, None);
    let called = Instant::now();
    let panic = SharedPanic::of(caught(|| panic!("made up")).unwrap_err());
    let mut out = Delivery::default();
    desk.strategy_panicked(member.fetch, &panic, called, called + SECOND, &mut out);
    drop(out);
    let (short, long) = (short.heard.borrow(), long.heard.borrow());
    let is_right = matches!(short.as_slice(), [Answer::TimeIsUp])
        && matches!(
            long.as_slice(),
            [Answer::StrategyPanicked {
                also_after_the_limit: false,
                ..
            }]
        );
    assert!(is_right, "{short:?}, {long:?}");
}

#[tokio::test(start_paused = true)]
async fn one_without_time_begins_no_fetch() {
    let mut desk = TokenDesk::<Ear>::default();
    let limit = TimeLimit::starting_now(Some(SECOND));
    let late = at(Instant::now() + SECOND, GOOD);
    let asked = desk.asks(Need::Fresh, None, limit, &mut Some(Ear::default()), late);
    assert!(matches!(asked, Asked::TimeIsUp), "{asked:?}");
}

/// The token had run out as the request asked, and the clock is set back after that. An early fetch would end at the first wait.
#[tokio::test(start_paused = true)]
async fn a_fetch_that_began_as_a_needed_one_stays_one() {
    let mut desk = holding();
    let limit = TimeLimit::starting_now(None);
    let now = Instant::now();
    let mut reply = Some(Ear::default());
    let asked = desk.asks(Need::Fresh, None, limit, &mut reply, at(now, RUN_OUT));
    let Asked::Begins(member) = asked else {
        panic!("{asked:?}")
    };
    let wait = GrantedWait::new(now, SECOND);
    let mut out = Delivery::default();
    let goes = desk.wait_is_granted(member.fetch, wait, at(now, GOOD), &mut out);
    assert_eq!(goes, Goes::On);
}

/// The one that has begun it is gone, and another one came later.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_how_long_the_fetch_has_lasted() {
    let mut desk = TokenDesk::default();
    let (_first, member) = joins(&mut desk, None);
    time::advance(SECOND).await;
    let (_second, _) = joins(&mut desk, None);
    desk.leaves(member, &mut Delivery::default());
    time::advance(SECOND).await;
    let time = desk.time(member.fetch, look()).unwrap();
    assert_eq!(time.elapsed, 2 * SECOND);
}

/// Whoever carried the old one out can still be on its way.
#[tokio::test(start_paused = true)]
async fn a_step_of_a_fetch_that_has_ended_changes_nothing_in_the_next_one() {
    let mut desk = TokenDesk::default();
    let (_, old) = joins(&mut desk, None);
    desk.leaves(old, &mut Delivery::default());
    let (ear, new) = joins(&mut desk, None);
    let mut out = Delivery::default();
    let goes = desk.strategy_gives_up(old.fetch, WhyNoToken::Refused, look(), &mut out);
    assert_eq!(goes, Goes::Over);
    drop(out);
    assert_eq!(ear.heard(), 0);
    assert!(desk.time(new.fetch, look()).is_some());
}

/// The strategy holds a fetch back that is still an early one. Nobody hears "no token" for that: each request looks for itself. One that is needed by the time of
/// the answer goes by the answer (decision 0152, point 2).
#[tokio::test(start_paused = true)]
async fn an_early_fetch_that_the_strategy_holds_back_ends_with_a_look() {
    type Step = fn(&mut TokenDesk<Ear>, u64, Look, &mut Delivery<Ear>) -> Goes;
    let steps: [(Step, Goes); 3] = [
        (
            |desk, fetch, look, out| {
                desk.wait_is_granted(fetch, GrantedWait::new(look.now, SECOND), look, out)
            },
            Goes::On,
        ),
        (
            |desk, fetch, look, out| desk.strategy_gives_up(fetch, WhyNoToken::Refused, look, out),
            Goes::Over,
        ),
        (
            |desk, fetch, look, out| desk.try_may_not_go(fetch, look, out),
            Goes::On,
        ),
    ];
    for (place, (step, once_needed)) in steps.into_iter().enumerate() {
        for (since_1970, expected) in [(GOOD, Goes::Over), (RUN_OUT, once_needed)] {
            let mut desk = holding();
            let (ear, member) = joins(&mut desk, None);
            let mut out = Delivery::default();
            let goes = step(
                &mut desk,
                member.fetch,
                at(Instant::now(), since_1970),
                &mut out,
            );
            assert_eq!(goes, expected, "step {place}");
            drop(out);
            let heard = ear.heard.borrow();
            let is_right = match (since_1970 == GOOD, goes) {
                (true, _) => matches!(heard.as_slice(), [Answer::LookAtTheDesk]),
                (false, Goes::On) => heard.is_empty(),
                (false, Goes::Over) => {
                    matches!(heard.as_slice(), [Answer::NoToken(WhyNoToken::Refused)])
                }
            };
            assert!(is_right, "step {place}: {heard:?}");
        }
    }
}

/// The old run is late with a step, and just then the machine's clock is wrong. The next fetch is as early as before, so its 30 seconds count.
#[tokio::test(start_paused = true)]
async fn a_late_step_of_an_old_fetch_does_not_make_the_next_one_needed() {
    type Step = fn(&mut TokenDesk<Ear>, u64, Look, &mut Delivery<Ear>) -> Goes;
    let steps: [Step; 4] = [
        |desk, old, look, out| {
            desk.wait_is_granted(old, GrantedWait::new(look.now, SECOND), look, out)
        },
        |desk, old, look, out| desk.strategy_gives_up(old, WhyNoToken::Refused, look, out),
        |desk, old, look, out| desk.try_may_not_go(old, look, out),
        |desk, old, look, out| desk.try_begins(old, look, out),
    ];
    for (place, step) in steps.into_iter().enumerate() {
        let mut desk = holding();
        let (_, old) = joins(&mut desk, None);
        desk.leaves(old, &mut Delivery::default());
        let (_ear, new) = joins(&mut desk, None);
        let called = Instant::now();
        let mut out = Delivery::default();
        desk.try_begins(new.fetch, at(called, GOOD), &mut out);
        let goes = step(&mut desk, old.fetch, at(called, RUN_OUT), &mut out);
        assert_eq!(goes, Goes::Over);
        let look = at(called + LONGEST_ATTEMPT, GOOD);
        let said = sees(&mut desk, new.fetch, called, look);
        assert_eq!(said, TryLook::EndedFailed, "step {place}");
    }
}

/// A token has come, whether it is stored or a good one stays that lasts longer. So for a request whose second fetch that was, it was the second one all the same
/// (decision 0144, point 3).
#[tokio::test(start_paused = true)]
async fn those_who_wait_hear_that_a_token_came_also_if_it_is_not_stored() {
    for ends_later in [true, false] {
        let mut desk = holding();
        let (ear, member) = joins(&mut desk, None);
        let came = token(if ends_later { 2 * RUN_OUT } else { SECOND });
        desk.token_is_stored(member.fetch, &came, look(), &mut Delivery::default());
        let held = desk.held_token().unwrap();
        assert_eq!(held.is(&came.mark()), ends_later);
        let heard = ear.heard.borrow();
        let is_right = matches!(heard.as_slice(), [Answer::Came(mark)] if came.is(mark));
        assert!(is_right, "{ends_later}: {heard:?}");
    }
}

/// The clock is set back for a moment, just as a step of a fetch looks at it. Only a look for a request finds a token good. So after a "no", the held one goes out
/// as it is, unless a request has looked in that moment (decision 0142, points 1 and 2).
#[tokio::test(start_paused = true)]
async fn no_step_of_a_fetch_finds_the_held_token_good() {
    type Step = fn(&mut TokenDesk<Ear>, u64, Look, &mut Delivery<Ear>);
    let steps: [Step; 8] = [
        |_, _, _, _| {},
        |desk, fetch, look, out| {
            desk.try_begins(fetch, look, out);
        },
        |desk, fetch, look, _| {
            assert_eq!(sees(desk, fetch, look.now, look), TryLook::GoesOn);
        },
        |desk, fetch, look, out| {
            // It ends before the held one, which stays.
            desk.token_is_stored(fetch, &token(SECOND), look, out);
        },
        |desk, fetch, look, out| {
            desk.wait_is_granted(fetch, GrantedWait::new(look.now, SECOND), look, out);
        },
        |desk, fetch, look, out| {
            desk.strategy_gives_up(fetch, WhyNoToken::Refused, look, out);
        },
        |desk, fetch, look, out| {
            desk.try_may_not_go(fetch, look, out);
        },
        |desk, _, look, _| assert!(desk.good_token(look).is_some()),
    ];
    let looks_for_a_request = steps.len() - 1;
    for (place, step) in steps.into_iter().enumerate() {
        let now = Instant::now();
        let mut desk = TokenDesk::default();
        let begins = |desk: &mut TokenDesk<Ear>| {
            let limit = TimeLimit::starting_now(None);
            let mut reply = Some(Ear::default());
            let asked = desk.asks(Need::Fresh, None, limit, &mut reply, at(now, RUN_OUT));
            let Asked::Begins(member) = asked else {
                panic!("{asked:?}")
            };
            member.fetch
        };
        let first = begins(&mut desk);
        let held = token(RUN_OUT);
        desk.token_is_stored(first, &held, at(now, RUN_OUT), &mut Delivery::default());
        let needed = begins(&mut desk);
        step(&mut desk, needed, at(now, GOOD), &mut Delivery::default());
        let own = Own {
            mark: token(GOOD).mark(),
            had_run_out: false,
            heard_a_no: true,
            has_fetched_anew: false,
            needs_a_newer_one: false,
        };
        let limit = TimeLimit::starting_now(None);
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Fresh, Some(&own), limit, &mut reply, at(now, RUN_OUT));
        let goes_out = matches!(
            asked,
            Asked::Has {
                had_run_out: true,
                ..
            }
        );
        assert_eq!(
            goes_out,
            place != looks_for_a_request,
            "step {place}: {asked:?}"
        );
    }
}

/// The attempt has ended as its answer comes, also after its 30 seconds if nobody has cut it off yet, and the pause counts from then. The fetch has not looked at
/// that yet, and what it does next can take long: it tells the strategy, or asks it about another try. One that asks now has a good token, so it waits for none of
/// that (decision 0133, points 1 and 5).
#[tokio::test(start_paused = true)]
async fn one_that_asks_once_an_answer_has_come_uses_the_good_token_at_once() {
    let in_time = SECOND;
    let late = 2 * LONGEST_ATTEMPT;
    for (has_a_token, after) in [
        (true, in_time),
        (true, late),
        (false, in_time),
        (false, late),
    ] {
        let (mut desk, _ear, member, called) = early_try(GOOD);
        let hub = StorageMemory::default();
        hub.token_came();
        let what = if has_a_token {
            Outcome::Token(token(Duration::from_secs(3_600)))
        } else {
            Outcome::None
        };
        let no_limit = TimeLimit::starting_now(None);
        let now = at(called + after, GOOD);
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Fresh, None, no_limit, &mut reply, now);
        assert!(matches!(asked, Asked::Waits(_)), "{asked:?}");
        let came = Came { at: now.now, what };
        desk.answer_is_received(member.fetch, &came, &hub);
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Fresh, None, no_limit, &mut reply, now);
        let is_held = matches!(
            asked,
            Asked::Has {
                had_run_out: false,
                ..
            }
        );
        assert!(
            is_held,
            "a token: {has_a_token}, after {after:?}: {asked:?}"
        );
    }
}

/// The own token was good when it came, and storage has refused it to another request. A newer one is held, which had run out when it came. This request has not
/// waited for that one, so the fetch that follows is not its second (decision 0124, points 4 and 5).
#[tokio::test(start_paused = true)]
async fn a_refusal_uses_up_no_second_fetch_though_a_newer_one_has_run_out() {
    let run_out = at(Instant::now(), RUN_OUT);
    let mut desk = TokenDesk::default();
    let [came, newer] = [2 * RUN_OUT, SECOND].map(|until| {
        let (_, member) = joins(&mut desk, None);
        let new = token(until);
        if let Some(held) = desk.good_token(run_out) {
            held.was_refused();
        }
        desk.token_is_stored(member.fetch, &new, run_out, &mut Delivery::default());
        new
    });
    assert!(came.is_refused() && !newer.is_refused());
    assert!(desk.held_token().unwrap().is(&newer.mark()));
    let taken = desk.token_is_taken(came.mark(), false, false, run_out);
    assert!(matches!(taken, Taken::AsksAgain), "{taken:?}");
}

/// After a "no", the fetch that follows is the request's second one, whether the held token is an older one that stayed as the new one came, or a newer one of
/// another request (decision 0152, point 1). It isn't if storage has refused what came, nor if the request has had it: then there can still be another fetch, since
/// the held one was good.
#[tokio::test(start_paused = true)]
async fn after_a_no_the_next_fetch_is_the_second_one_whoever_has_brought_the_held_token() {
    for (stays, has_fetched_anew, is_refused) in [
        (true, false, false),
        (true, true, false),
        (false, false, false),
        (false, true, false),
        // Only a token that was stored can go out, and be refused.
        (false, false, true),
    ] {
        let mut desk = holding();
        let old = desk.held_token().unwrap();
        let (ear, member) = joins(&mut desk, None);
        let came = token(if stays { SECOND } else { 2 * RUN_OUT });
        desk.token_is_stored(member.fetch, &came, look(), &mut Delivery::default());
        // Whether it was stored or not, those who waited hear that it came.
        let heard = ear.heard.borrow();
        let [Answer::Came(mark)] = heard.as_slice() else {
            panic!("{heard:?}")
        };
        assert!(came.is(mark));
        let expected = if stays {
            old
        } else {
            assert!(desk.held_token().unwrap().is(&came.mark()));
            let (_, member) = joins(&mut desk, None);
            let newer = token(3 * RUN_OUT);
            desk.token_is_stored(member.fetch, &newer, look(), &mut Delivery::default());
            newer
        };
        assert!(desk.held_token().unwrap().is(&expected.mark()));
        assert!(desk.good_token(look()).is_some());
        if is_refused {
            came.was_refused();
        }
        let run_out = at(Instant::now(), 4 * RUN_OUT);
        let taken = desk.token_is_taken(came.mark(), true, has_fetched_anew, run_out);
        let is_the_second = match &taken {
            Taken::NeedsAnother(_) => true,
            Taken::AsksAgain => false,
            Taken::Has { .. } => panic!("{taken:?}"),
        };
        assert_eq!(
            is_the_second,
            !has_fetched_anew && !is_refused,
            "stays: {stays}, used: {has_fetched_anew}, refused: {is_refused}: {taken:?}"
        );
    }
}

/// The attempt has failed, and the fetch stands still for so long that the pause is over. Then the next early fetch may begin, so one that asks waits for
/// this one. It gets the old token as soon as the fetch goes on.
#[tokio::test(start_paused = true)]
async fn a_failure_that_nobody_has_looked_at_holds_nobody_back_after_its_pause() {
    let (mut desk, _ear, member, called) = early_try(GOOD);
    let hub = StorageMemory::default();
    hub.token_came();
    let came = Came {
        at: called,
        what: Outcome::None,
    };
    desk.answer_is_received(member.fetch, &came, &hub);
    let no_limit = TimeLimit::starting_now(None);
    let end = called + Duration::from_secs(30);
    for (now, waits) in [(end - Duration::from_millis(1), false), (end, true)] {
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Fresh, None, no_limit, &mut reply, at(now, GOOD));
        assert_eq!(matches!(asked, Asked::Waits(_)), waits, "{asked:?}");
    }
}

/// The one that came had run out. So another one has taken its place, and that was refused. Then the clock is set back, and the first one is good again. But it is
/// not held any more, so whoever has waited for it fetches anew (decision 0146, point 1).
#[tokio::test(start_paused = true)]
async fn a_good_one_that_came_counts_for_nothing_once_it_is_not_held_any_more() {
    let mut desk = TokenDesk::default();
    let run_out = at(Instant::now(), 2 * RUN_OUT);
    let [came, newer] = [RUN_OUT, RUN_OUT + SECOND].map(|until| {
        let (_, member) = joins(&mut desk, None);
        let new = token(until);
        desk.token_is_stored(member.fetch, &new, run_out, &mut Delivery::default());
        new
    });
    newer.was_refused();
    let good = at(Instant::now(), GOOD);
    assert!(came.is_good(good.since_1970));
    let taken = desk.token_is_taken(came.mark(), false, false, good);
    assert!(matches!(taken, Taken::AsksAgain), "{taken:?}");
}

/// Its second fetch has been used, and what came has run out. Before the request takes that, storage refuses it to another one, or refuses a newer one. None
/// is held then, so the request fetches anew, before a "no" of the strategy and after one (decision 0124, point 5; decision 0133, point 7).
#[tokio::test(start_paused = true)]
async fn one_that_takes_its_token_late_sends_none_that_was_refused() {
    let run_out = at(Instant::now(), RUN_OUT);
    let no_limit = TimeLimit::starting_now(None);
    for (heard_a_no, is_newer) in [(false, false), (false, true), (true, false), (true, true)] {
        let mut desk = TokenDesk::default();
        let brings = |desk: &mut TokenDesk<Ear>| {
            let (_, member) = joins(desk, None);
            let new = token(SECOND);
            desk.token_is_stored(member.fetch, &new, run_out, &mut Delivery::default());
            new
        };
        let came = brings(&mut desk);
        let refused = if is_newer {
            brings(&mut desk)
        } else {
            came.clone()
        };
        refused.was_refused();
        let taken = desk.token_is_taken(came.mark(), heard_a_no, true, run_out);
        let is_right = matches!(taken, Taken::AsksAgain);
        assert!(is_right, "{heard_a_no}, {is_newer}: {taken:?}");
        let own = Own {
            mark: came.mark(),
            had_run_out: true,
            heard_a_no,
            has_fetched_anew: true,
            needs_a_newer_one: false,
        };
        let mut reply = Some(Ear::default());
        let asked = desk.asks(Need::Fresh, Some(&own), no_limit, &mut reply, run_out);
        assert!(matches!(asked, Asked::Begins(_)), "{asked:?}");
    }
}

/// The last try that is allowed has failed, and the fetch hasn't gone on yet. After a mistake, those who wait hear that first (decision 0133, point 3). If the
/// runtime has ended, that is lost with the fetch, and each fetches anew (decision 0132, point 3). The strategy hears of the try in both cases.
#[tokio::test(start_paused = true)]
async fn a_last_failure_goes_before_a_mistake_and_not_before_a_loss() {
    for how in [HowGone::Lost, HowGone::SpruitIsAtFault] {
        let mut desk = TokenDesk::default();
        let (ear, member) = joins(&mut desk, None);
        let came = Came {
            at: Instant::now(),
            what: Outcome::None,
        };
        desk.answer_is_received(member.fetch, &came, &StorageMemory::default());
        let mut out = Delivery::default();
        let known = desk.is_gone(member.fetch, how, Instant::now(), &mut out);
        assert_eq!(known, Some(TryResult::Failed));
        drop(out);
        let heard = ear.heard.borrow();
        let is_right = match how {
            HowGone::Lost => matches!(heard.as_slice(), [Answer::Lost]),
            HowGone::SpruitIsAtFault => {
                matches!(heard.as_slice(), [Answer::NoToken(WhyNoToken::Failed)])
            }
        };
        assert!(is_right, "{how:?}: {heard:?}");
    }
}

/// From when Spruit notices it, whether an attempt had gone out or not (decision 0132, points 3 and 4).
#[tokio::test(start_paused = true)]
async fn a_pause_follows_if_nobody_carries_the_fetch_out_any_more() {
    for how in [HowGone::Lost, HowGone::SpruitIsAtFault] {
        let mut desk = holding();
        let (_ear, member) = joins(&mut desk, None);
        time::advance(SECOND).await;
        let now = Instant::now();
        desk.is_gone(member.fetch, how, now, &mut Delivery::default());
        let (_, pause, _) = desk.shown(look());
        assert_eq!(pause, Some(now + Duration::from_secs(30)), "{how:?}");
    }
}

/// A try that goes out finds that the token has run out. That is a look like every other one: a fetch that is under way is needed from then on, and its 30
/// seconds don't count (decision 0107, point 4).
#[tokio::test(start_paused = true)]
async fn the_look_as_a_try_goes_out_counts_for_the_fetch() {
    let mut desk = holding();
    let (_ear, member) = joins(&mut desk, None);
    let called = Instant::now();
    desk.try_begins(member.fetch, at(called, GOOD), &mut Delivery::default());
    assert!(!desk.try_goes_out(at(called, RUN_OUT)).unwrap().is_good);
    let look = at(called + LONGEST_ATTEMPT, GOOD);
    let said = sees(&mut desk, member.fetch, called, look);
    assert_eq!(said, TryLook::GoesOn);
}

/// What the credential has answered is known only if somebody still listens then.
#[tokio::test(start_paused = true)]
async fn an_answer_for_one_who_has_gone_is_not_known() {
    let mut desk = TokenDesk::default();
    let (ear, member) = joins(&mut desk, None);
    ear.goes();
    let hub = StorageMemory::default();
    let what = Outcome::Token(token(RUN_OUT));
    let at = Instant::now();
    desk.answer_is_received(member.fetch, &Came { at, what }, &hub);
    assert!(!hub.allows_another_try(RetryFailure::NoToken));
    let mut out = Delivery::default();
    let known = desk.is_gone(member.fetch, HowGone::Lost, Instant::now(), &mut out);
    assert_eq!(known, None);
}

/// A failed try that another one can follow doesn't say that no token comes. The strategy hears of it all the same.
#[tokio::test(start_paused = true)]
async fn a_failed_try_is_no_last_one_if_another_is_allowed() {
    for how in [HowGone::Lost, HowGone::SpruitIsAtFault] {
        let mut desk = TokenDesk::default();
        let (ear, member) = joins(&mut desk, None);
        let hub = StorageMemory::default();
        hub.token_came();
        let came = Came {
            at: Instant::now(),
            what: Outcome::None,
        };
        desk.answer_is_received(member.fetch, &came, &hub);
        let mut out = Delivery::default();
        let known = desk.is_gone(member.fetch, how, Instant::now(), &mut out);
        assert_eq!(known, Some(TryResult::Failed));
        drop(out);
        let heard = ear.heard.borrow();
        let is_right = match how {
            HowGone::Lost => matches!(heard.as_slice(), [Answer::Lost]),
            HowGone::SpruitIsAtFault => matches!(heard.as_slice(), [Answer::SpruitIsAtFault]),
        };
        assert!(is_right, "{how:?}: {heard:?}");
    }
}

/// A request would go on with a token that had run out. If the clock has been set back, the same one is good, and it is given as a good one.
#[tokio::test(start_paused = true)]
async fn a_good_token_goes_before_one_that_is_kept_though_it_had_run_out() {
    let mut desk = holding();
    let own = Own {
        mark: desk.good_one(look()).unwrap(),
        had_run_out: true,
        heard_a_no: false,
        has_fetched_anew: true,
        needs_a_newer_one: false,
    };
    for (since_1970, expected) in [(RUN_OUT, true), (GOOD, false)] {
        let look = at(Instant::now(), since_1970);
        let limit = TimeLimit::starting_now(None);
        let asked = desk.asks(Need::Good, Some(&own), limit, &mut None, look);
        let is_right = matches!(asked, Asked::Has { had_run_out, .. } if had_run_out == expected);
        assert!(is_right, "{asked:?}");
    }
}
