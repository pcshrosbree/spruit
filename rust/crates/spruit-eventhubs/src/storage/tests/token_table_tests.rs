//! What a request does at each look at the token that is held, and after each end of a fetch, against the shared tables in `testdata/token/`. They were written from
//! the decision records alone. A line of theirs holds for many combinations of what can be, and this goes through all of them.

use std::fs;
use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use serde_json::{Map, Value, json};
use tokio::sync::oneshot;
use tokio::time::{self, Instant};

use super::asking::Tries;
use super::token_keeper_tests::Scripted;
use super::token_place_tests::{Ear, token};
use crate::retry::StorageMemory;
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::run::{NotReady, SharedPanic, caught};
use crate::retry::steps::WhyNoToken;
use crate::storage::token::{Mark, Token};
use crate::storage::token_desk::{
    Answer, Asked, Came, Delivery, HowGone, Look, Need, Outcome, Own, Reply, Taken, TokenDesk,
};
use crate::storage::token_keeper::{Then, TokenKeeper};

const SECOND: Duration = Duration::from_secs(1);
/// The machine's clock stands still here.
const NOW: Duration = Duration::from_secs(1_000);
/// Every token has run out by then.
const FAR_LATER: Duration = Duration::from_secs(1_000_000);
const RUN_OUT: Duration = Duration::from_secs(500);

/// The keys of a table with all their values. `null` stands where a key says nothing.
type Keys = &'static [(&'static str, &'static [&'static str])];

const NO_OR_YES: &[&str] = &["false", "true"];

const ENDS: Keys = &[
    (
        "end",
        &[
            "token-stored",
            "token-not-stored",
            "early-without-token",
            "no-token",
            "wait-too-long",
            "strategy-failed",
            "strategy-failed-for-another",
            "runtime-ended",
            "mistake",
            "joined-after-the-try",
        ],
    ),
    ("limit_over", NO_OR_YES),
    ("after_no", NO_OR_YES),
    ("look", &["first", "after-wait"]),
    ("second_used", NO_OR_YES),
    ("runtime_lost_before", NO_OR_YES),
    ("held", &["good", "run-out", "run-out-was-good", "none"]),
    ("held_is", &["null", "what-came", "older", "newer"]),
    ("came_refused", &["null", "false", "true"]),
    ("language", &["both", "dotnet", "rust"]),
];

const LOOKS: Keys = &[
    ("look", &["first", "after-wait"]),
    ("after_no", NO_OR_YES),
    (
        "token_left",
        &["five-minutes-or-more", "less", "run-out", "none"],
    ),
    ("own_time", &["more-than-30s", "30s-or-less"]),
    ("pause", NO_OR_YES),
    (
        "fetch",
        &[
            "none",
            "under-way",
            "token-came-not-stored",
            "waits-longer-than-request-has",
        ],
    ),
    ("held_is_last_look", &["null", "false", "true"]),
    ("ran_out_then", &["null", "false", "true"]),
    ("ever_found_good", &["null", "false", "true"]),
    ("second_due", NO_OR_YES),
];

/// Every combination for which a line of the table holds, with that line's answer in `then`.
fn table(name: &str, keys: Keys, can_be: fn(&Value) -> bool) -> Vec<Value> {
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/token");
    let lines = fs::read_to_string(folder.join(name)).unwrap();
    let lines: Vec<Map<String, Value>> = lines
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    let mut all = vec![json!({})];
    for (key, values) in keys {
        let with_each = |one: &Value| {
            let with = |value: &&str| {
                let mut one = one.clone();
                one[*key] = serde_json::from_str(value).unwrap_or_else(|_| json!(value));
                one
            };
            values.iter().map(with).collect::<Vec<_>>()
        };
        all = all.iter().flat_map(with_each).collect();
    }
    all.retain(can_be);
    let is_a_key = |key: &str| keys.iter().any(|(known, _)| *known == key);
    let mut holds = vec![false; lines.len()];
    all.retain_mut(|one| {
        let holds_for_it = |line: &Map<String, Value>| {
            let mut given = line.iter().filter(|(key, _)| is_a_key(key));
            given.all(|(key, value)| one[key] == *value)
        };
        let of_it: Vec<_> = (0..lines.len())
            .filter(|place| holds_for_it(&lines[*place]))
            .collect();
        let mut answers = of_it.iter().map(|place| &lines[*place]["then"]);
        let Some(then) = answers.next() else {
            return false;
        };
        assert!(answers.all(|other| other == then), "two answers: {one}");
        one["then"] = then.clone();
        of_it.iter().for_each(|place| holds[*place] = true);
        true
    });
    assert!(holds.iter().all(|holds| *holds), "a line holds for nothing");
    all
}

fn is(line: &Value, key: &str) -> bool {
    line[key].as_bool().unwrap_or_default()
}

fn text<'l>(line: &'l Value, key: &str) -> &'l str {
    line[key].as_str().unwrap_or_default()
}

fn need(line: &Value) -> Need {
    match text(line, "look") {
        "first" => Need::Fresh,
        "after-wait" => Need::Good,
        other => panic!("{other}"),
    }
}

/// Puts a token on the desk, whatever its state is. Nobody finds it good by that.
fn holds<R: Reply>(desk: &mut TokenDesk<R>, held: &Token, reply: R) {
    let look = Look {
        now: Instant::now(),
        since_1970: FAR_LATER,
    };
    let limit = TimeLimit::starting_now(None);
    let asked = desk.asks(Need::Fresh, None, limit, &mut Some(reply), look);
    let Asked::Begins(member) = asked else {
        panic!("{asked:?}")
    };
    desk.token_is_stored(member.fetch, held, look, &mut Delivery::default());
}

/// Compares what follows with the table, for all of it.
#[track_caller]
fn all_follow(all: &[Value], count: usize, ways: fn(&Value) -> Vec<&'static str>) {
    assert_eq!(all.len(), count, "how many combinations the table has");
    let differs = |line: &&Value| ways(line).iter().any(|way| *way != line["then"]);
    let different: Vec<_> = all.iter().filter(differs).collect();
    let first = different.iter().take(5);
    let first: Vec<_> = first.map(|line| (line, ways(line))).collect();
    assert!(
        different.is_empty(),
        "{} differ, such as {first:#?}",
        different.len()
    );
}

fn answer_of(line: &Value, came: &Token) -> Vec<Answer> {
    let panicked = || Answer::StrategyPanicked {
        panic: SharedPanic::of(caught::<()>(|| panic!("of the strategy")).unwrap_err()),
        also_after_the_limit: false,
    };
    match text(line, "end") {
        "token-stored" | "token-not-stored" => vec![Answer::Came(came.mark())],
        "early-without-token" => vec![Answer::LookAtTheDesk],
        "no-token" => [WhyNoToken::Failed, WhyNoToken::Refused, WhyNoToken::GivenUp]
            .map(Answer::NoToken)
            .into(),
        "wait-too-long" => vec![Answer::TimeIsUp],
        "strategy-failed" | "strategy-failed-for-another" => vec![panicked()],
        "runtime-ended" => vec![Answer::Lost],
        "mistake" => vec![Answer::SpruitIsAtFault],
        "joined-after-the-try" => vec![Answer::AskAgain],
        other => panic!("{other}"),
    }
}

/// What the request can remember of its last look, by this line.
fn memories(line: &Value, held: Option<&Token>) -> Vec<Option<Own>> {
    let (heard_a_no, second_used) = (is(line, "after_no"), is(line, "second_used"));
    let has_looked_before = heard_a_no || text(line, "look") == "after-wait";
    let another = token(RUN_OUT);
    let own = |of: &Token, needs_a_newer_one| {
        Some(Own {
            mark: of.mark(),
            had_run_out: needs_a_newer_one,
            heard_a_no,
            has_fetched_anew: second_used,
            needs_a_newer_one,
        })
    };
    let mut memories = Vec::new();
    if second_used {
        // This fetch was the second one. What the first one brought can still be held.
        memories.push(own(&another, true));
        let old = held.filter(|_| text(line, "held_is") == "older");
        memories.extend(old.map(|held| own(held, true)));
    }
    if has_looked_before {
        memories.push(own(&another, false));
    } else if !second_used {
        memories.push(None);
    }
    memories
}

fn goes_on(line: &Value) -> Vec<&'static str> {
    let mut ways = Vec::new();
    for was_refused in [false, true] {
        let state = text(line, "held");
        // There are two ways to hold none.
        if was_refused && state != "none" {
            continue;
        }
        let keeper = TokenKeeper::new(
            Scripted::doing(&[]),
            Tries::at_most(1),
            Arc::default(),
            || NOW,
        );
        let held = match state {
            "good" => Some(token(2 * NOW)),
            "none" if !was_refused => None,
            _ => Some(token(RUN_OUT)),
        };
        if let Some(held) = &held {
            let way = oneshot::channel().0;
            keeper
                .desk()
                .step_without_date(|desk, _| holds(desk, held, way));
            if state == "run-out-was-good" {
                held.was_found_good();
            }
            if was_refused {
                held.was_refused();
            }
        }
        let is_what_came = text(line, "held_is") == "what-came";
        let came = held.clone().filter(|_| is_what_came);
        let came = came.unwrap_or_else(|| token(RUN_OUT));
        if is(line, "came_refused") {
            came.was_refused();
        }
        for own in memories(line, held.as_ref()) {
            for answer in answer_of(line, &came) {
                ways.push(what_follows(line, &keeper, answer, own.as_ref()));
            }
        }
    }
    ways
}

fn what_follows(
    line: &Value,
    keeper: &TokenKeeper,
    answer: Answer,
    own: Option<&Own>,
) -> &'static str {
    let limit = TimeLimit::starting_now(is(line, "limit_over").then_some(Duration::ZERO));
    let held = keeper.desk().step_without_date(|desk, _| desk.held_token());
    // A request goes on with the token that is held, and with no other (decision 0146, point 1).
    let uses = |mark: &Mark| {
        assert!(held.as_ref().is_some_and(|held| held.is(mark)), "{line}");
        "uses-held"
    };
    let asks = |own: Option<&Own>| {
        let asked = keeper.desk().step(|desk, look, out| {
            let way = oneshot::channel().0;
            let asked = desk.asks(need(line), own, limit, &mut Some(way), look);
            // The next line of the table finds no fetch.
            if let Asked::Begins(member) = asked {
                desk.leaves(member, out);
            }
            asked
        });
        match asked {
            Asked::Has { mark, .. } => uses(&mark),
            Asked::Begins(_) => "fetches",
            Asked::Waits(_) => "joins",
            Asked::TimeIsUp => "time-is-up",
        }
    };
    match keeper.takes(answer, limit, is(line, "after_no"), is(line, "second_used")) {
        Then::Has(mark) | Then::Takes(Taken::Has { mark, .. }) => uses(&mark),
        Then::Takes(Taken::NeedsAnother(now)) => match asks(Some(&now)) {
            "fetches" => "fetches-as-second",
            other => other,
        },
        // The keeper counts the losses, which `one_whose_second_fetch_is_lost_too_has_no_token` shows.
        Then::WasLost if is(line, "runtime_lost_before") => "no-token",
        // With a good token, a new look isn't the same as using that token: it can begin another early fetch. The other table says what follows it. Without one,
        // this table does.
        Then::Takes(Taken::AsksAgain) | Then::AsksAgain if text(line, "held") == "good" => {
            "looks-anew"
        }
        Then::Takes(Taken::AsksAgain) | Then::AsksAgain => asks(own),
        Then::WasLost => asks(None),
        Then::Ends(NotReady::TimeIsUp) => "time-is-up",
        Then::Ends(NotReady::StrategyPanicked(_)) => {
            // One of them gets it, and the others hear "no token". That is settled where it is taken, and
            // `a_panic_about_a_shared_token_reaches_one_of_the_requests` shows it.
            match text(line, "end") {
                "strategy-failed" => "strategy-failure",
                "strategy-failed-for-another" => "no-token",
                _ => "a-panic-of-nobody",
            }
        }
        Then::Ends(NotReady::NoToken(WhyNoToken::SpruitIsAtFault)) => "at-fault",
        Then::Ends(NotReady::NoToken(_)) => "no-token",
    }
}

/// The page beside the table says what can't be, and why.
fn is_a_possible_end(line: &Value) -> bool {
    let (end, held) = (text(line, "end"), text(line, "held"));
    let was_stored = end == "token-stored";
    let held_is = match text(line, "held_is") {
        "" => held == "none",
        "what-came" => held != "none" && was_stored && !is(line, "came_refused"),
        "older" => held != "none" && !was_stored,
        _ => held != "none",
    };
    let language = match end {
        "runtime-ended" | "strategy-failed-for-another" => "rust",
        "strategy-failed" if is(line, "limit_over") => match text(line, "language") {
            "both" => return false,
            other => other,
        },
        _ => "both",
    };
    let was_early = matches!(end, "early-without-token" | "joined-after-the-try");
    let is_known_of_early_ones = text(line, "look") == "first"
        && (is(line, "after_no") || !is(line, "second_used"))
        && !(held == "run-out" && text(line, "held_is") == "older");
    held_is
        && line["came_refused"].is_null() != was_stored
        && text(line, "language") == language
        && (!was_early || is_known_of_early_ones)
}

#[tokio::test(start_paused = true)]
async fn a_request_goes_on_after_each_end_as_the_table_says() {
    let mut all = table("ends.jsonl", ENDS, is_a_possible_end);
    assert_eq!(all.len(), 2_172, "how many combinations the table has");
    all.retain(|line| text(line, "language") != "dotnet");
    all_follow(&all, 2_060, goes_on);
}

fn looks_at(line: &Value) -> Vec<&'static str> {
    let mut ways = Vec::new();
    let state = text(line, "token_left");
    let has_looked_before =
        is(line, "after_no") || is(line, "second_due") || text(line, "look") == "after-wait";
    // If the last look was about another token, or none is held, the table doesn't say whether that one had run out.
    let ran_out_then = match line["ran_out_then"].as_bool() {
        Some(ran_out) => vec![ran_out],
        None if has_looked_before && !is(line, "second_due") => vec![false, true],
        None => vec![true],
    };
    for had_run_out in ran_out_then {
        for was_refused in [false, true] {
            if was_refused && state != "none" {
                continue;
            }
            let mut desk = TokenDesk::<Ear>::default();
            let held = match state {
                "five-minutes-or-more" => Some(token(2 * NOW)),
                "less" => Some(token(NOW + 100 * SECOND)),
                "none" if !was_refused => None,
                _ => Some(token(RUN_OUT)),
            };
            let now = Instant::now();
            if is(line, "pause") {
                pauses(&mut desk, now);
            }
            if let Some(held) = &held {
                holds(&mut desk, held, Ear::default());
                if is(line, "ever_found_good") {
                    held.was_found_good();
                }
                if was_refused {
                    held.was_refused();
                }
            }
            let _patient = fetches(&mut desk, text(line, "fetch"), now);
            let another = token(RUN_OUT);
            let own = has_looked_before.then(|| Own {
                mark: match &held {
                    Some(held) if is(line, "held_is_last_look") => held.mark(),
                    _ => another.mark(),
                },
                had_run_out,
                heard_a_no: is(line, "after_no"),
                has_fetched_anew: is(line, "second_due"),
                needs_a_newer_one: is(line, "second_due"),
            });
            let own_time = match text(line, "own_time") {
                "more-than-30s" => 60 * SECOND,
                _ => 20 * SECOND,
            };
            let look = Look {
                now,
                since_1970: NOW,
            };
            let limit = TimeLimit::starting_now(Some(own_time));
            let mut reply = Some(Ear::default());
            let asked = desk.asks(need(line), own.as_ref(), limit, &mut reply, look);
            ways.push(match asked {
                Asked::Has { mark, .. } => {
                    assert!(held.as_ref().is_some_and(|held| held.is(&mark)), "{line}");
                    "uses-held"
                }
                Asked::Begins(_) => "begins",
                Asked::Waits(_) => "joins",
                Asked::TimeIsUp => "time-is-up",
            });
        }
    }
    ways
}

/// A pause of 30 seconds from now on.
fn pauses(desk: &mut TokenDesk<Ear>, now: Instant) {
    let look = Look {
        now,
        since_1970: FAR_LATER,
    };
    let limit = TimeLimit::starting_now(None);
    let asked = desk.asks(Need::Fresh, None, limit, &mut Some(Ear::default()), look);
    let Asked::Begins(member) = asked else {
        panic!("{asked:?}")
    };
    desk.is_gone(member.fetch, HowGone::Lost, now, &mut Delivery::default());
}

/// Another request's fetch, which began when no good token was held.
fn fetches(desk: &mut TokenDesk<Ear>, state: &str, now: Instant) -> Option<Ear> {
    if state == "none" {
        return None;
    }
    let look = Look {
        now,
        since_1970: FAR_LATER,
    };
    let patient = Ear::default();
    let limit = TimeLimit::starting_now(None);
    let asked = desk.asks(Need::Fresh, None, limit, &mut Some(patient.clone()), look);
    let Asked::Begins(member) = asked else {
        panic!("{asked:?}")
    };
    let mut out = Delivery::default();
    match state {
        "under-way" => {
            desk.try_begins(member.fetch, look, &mut out);
        }
        "token-came-not-stored" => {
            // So long ago that no pause counts any more.
            let came = Came {
                at: now.checked_sub(31 * SECOND).unwrap(),
                what: Outcome::Token(token(RUN_OUT)),
            };
            desk.answer_is_received(member.fetch, &came, &StorageMemory::default());
        }
        "waits-longer-than-request-has" => {
            let wait = GrantedWait::new(now, 100 * SECOND);
            desk.wait_is_granted(member.fetch, wait, look, &mut out);
        }
        other => panic!("{other}"),
    }
    Some(patient)
}

/// The page beside the table says what can't be, and why.
fn is_a_possible_look(line: &Value) -> bool {
    let is_held = text(line, "token_left") != "none";
    let has_looked_before =
        is(line, "after_no") || is(line, "second_due") || text(line, "look") == "after-wait";
    let is_last = line["held_is_last_look"].as_bool();
    let ran_out_then = line["ran_out_then"].as_bool();
    let found_good = line["ever_found_good"].as_bool();
    is_last.is_some() == (is_held && has_looked_before)
        && ran_out_then.is_some() == (is_last == Some(true))
        && found_good.is_some() == is_held
        && (ran_out_then != Some(false) || found_good == Some(true))
        && (ran_out_then != Some(false) || !is(line, "second_due"))
}

#[tokio::test(start_paused = true)]
async fn a_request_looks_at_the_held_token_as_the_table_says() {
    time::advance(60 * SECOND).await;
    let all = table("looks.jsonl", LOOKS, is_a_possible_look);
    all_follow(&all, 1_680, looks_at);
}
