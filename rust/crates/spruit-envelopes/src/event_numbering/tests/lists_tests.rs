//! The shared lists of steps in `testdata/envelopes/counting.jsonl`. The page beside them says how a test plays them.
//!
//! A list with `misuse` has a call that the compiler refuses, so it is left out.

use std::cell::Cell;
use std::collections::BTreeMap;
use std::fs;
use std::future::poll_fn;
use std::iter::Peekable;
use std::path::Path;
use std::pin::pin;
use std::slice;
use std::task::Poll;

use serde_json::Value;

use super::{Event, SOURCE, details, now, panics, poll_once, raise, unless_raised};
use crate::{Added, EndRunError, EventNumbering, NumberedBatch, RunName, SendOutcome};

/// So that lists cannot get lost. There can be more.
const LISTS_AT_LEAST: usize = 291;
const PLAYED_AT_LEAST: usize = 165;

/// How the program's function ends at `"fails"`.
#[derive(Clone, Copy, Debug)]
enum Failure {
    Error,
    Panic,
}

impl Failure {
    fn is_panic(self) -> bool {
        matches!(self, Self::Panic)
    }

    /// The end of the program's function that a step names.
    fn end(self, how: Option<&str>) -> Result<(), &'static str> {
        match (how, self) {
            (Some("ok"), _) => Ok(()),
            (Some("fails"), Self::Error) => Err("no answer"),
            (Some("fails"), Self::Panic) => raise(),
            (other, _) => panic!("an unknown end: {other:?}"),
        }
    }
}

/// The one key of a step's `do`, with its value.
fn action(step: &Value) -> (&str, Option<&str>) {
    let action = step["do"].as_object().unwrap();
    let (name, value) = action.iter().find(|(name, _)| *name != "source").unwrap();
    let is_add = name == "add";
    assert_eq!(action.len(), if is_add { 2 } else { 1 }, "{step}");
    (name, value.as_str())
}

type Steps<'l> = Peekable<slice::Iter<'l, Value>>;

/// What a test has to know to compare events with a list, which has numbers for the names of runs.
struct Player {
    failure: Failure,
    limit: i64,
    /// The names of the runs for which the send function was called.
    names: BTreeMap<i64, RunName>,
    /// Names that were drawn for a batch that never went out.
    forgotten: Vec<RunName>,
    /// The run of the newest batch, if it isn't among the names yet.
    candidate: Option<(i64, RunName)>,
}

impl Player {
    fn check(&mut self, event: &Event, gives: &Value) {
        let run = gives["run"].as_i64().unwrap();
        let known = self.names.get(&run).copied();
        let candidate = self.candidate.map(|(candidate, name)| {
            assert_eq!(candidate, run, "{gives}");
            name
        });
        if let Some(name) = known.or(candidate) {
            assert_eq!(event.run, name, "{gives}");
        } else {
            let is_new = !self.names.values().any(|name| *name == event.run);
            assert!(is_new && !self.forgotten.contains(&event.run), "{gives}");
            self.candidate = Some((run, event.run));
        }
        assert_eq!(event.number, gives["number"].as_i64().unwrap(), "{gives}");
        let confirmed = gives["confirmed"].as_i64().unwrap();
        assert_eq!(event.confirmed, confirmed, "{gives}");
        assert_eq!(event.ended, self.ended(gives), "{gives}");
        let is_closing = gives.get("closing").is_some();
        assert_eq!(event.is_closing, is_closing, "{gives}");
    }

    /// The text that names the earlier runs of a list, by ENV-4.
    fn ended(&self, gives: &Value) -> Option<String> {
        let earlier = gives.get("earlier")?.as_array().unwrap();
        let more = gives["more"].as_bool().unwrap();
        if earlier.is_empty() {
            assert!(!more);
            return None;
        }
        let mut text = String::from(if more { "more" } else { "all" });
        for run in earlier {
            let name = self.names[&run["run"].as_i64().unwrap()];
            text.push_str(&format!(";{name},{},{}", run["confirmed"], run["last"]));
            if let Some(unknown) = run["unknown"].as_array() {
                text.push_str(&format!(",{}-{}", unknown[0], unknown[1]));
            }
        }
        Some(text)
    }

    /// The batch is over. If its send function was called, its run has its name for good.
    fn end_batch(&mut self, was_called: bool) {
        let Some((run, name)) = self.candidate.take() else {
            return;
        };
        if was_called {
            self.names.insert(run, name);
        } else {
            self.forgotten.push(name);
        }
    }

    fn play_add(&mut self, batch: &mut NumberedBatch<'_>, step: &Value, open: &mut Open) {
        let (_, how) = action(step);
        let how = how.unwrap();
        let mut details = details(step["do"]["source"].as_str().unwrap());
        if how == "refused" {
            details.event_type = "";
        }
        let mut event = None;
        let mut result = None;
        let has_panicked = panics(|| {
            result = Some(batch.add(&details, [], |written| {
                assert!(event.is_none());
                event = Some(Event::new(None, written));
                match how {
                    "fits" => true,
                    "no-room" => false,
                    "throws" => raise(),
                    other => panic!("called at {other}"),
                }
            }));
        });
        let is_full = open.last == Some(self.limit);
        let is_called = !open.is_lost && !is_full && how != "refused";
        assert_eq!(event.is_some(), is_called, "{step}");
        if let (Some(offered), Some(event)) = (&open.offered, &event) {
            assert_eq!(event.in_the_run(), offered.in_the_run(), "{step}");
        }
        let gives = &step["gives"];
        if gives.is_object() {
            assert_eq!(result, Some(Ok(Added::InBatch)), "{step}");
            let event = event.unwrap();
            self.check(&event, gives);
            open.last = Some(event.number);
            open.offered = None;
            return;
        }
        match gives.as_str().unwrap() {
            "no-room" => {
                assert_eq!(result, Some(Ok(Added::NoRoom)), "{step}");
                open.offered = event.or(open.offered.take());
            }
            "refused" => assert_eq!(result.unwrap().unwrap_err().name, "type", "{step}"),
            "throws" => {
                assert!(has_panicked, "{step}");
                open.is_lost = true;
            }
            other => panic!("{other}"),
        }
    }

    /// Plays what follows a `begin`, until the batch is over or a step needs the object itself.
    fn play_batch(&mut self, mut batch: NumberedBatch<'_>, steps: &mut Steps<'_>) {
        let mut open = Open::default();
        while let Some(step) = steps.next_if(|step| !matches!(action(step).0, "begin" | "close")) {
            match action(step) {
                ("add", _) => self.play_add(&mut batch, step, &mut open),
                ("send", how) => return self.play_send(batch, how, &step["gives"], steps),
                ("end", _) => {
                    assert_eq!(step["gives"], "ended");
                    break;
                }
                ("stale", _) => assert_eq!(step["gives"], "too-late"),
                (other, _) => panic!("an unknown step: {other}"),
            }
        }
        self.end_batch(false);
    }

    fn play_send(
        &mut self,
        batch: NumberedBatch<'_>,
        how: Option<&str>,
        gives: &Value,
        steps: &mut Steps<'_>,
    ) {
        let gives = gives.as_str().unwrap();
        if gives == "throws" {
            check_lost(batch);
            return self.end_batch(false);
        }
        if how == Some("cancelled-before") {
            assert_eq!(gives, "not-called");
            drop(batch.send(async || -> Result<(), String> { panic!("called") }));
            return self.end_batch(false);
        }
        let failure = self.failure;
        let calls = Cell::new(0);
        let gate = Cell::new((how != Some("pending")).then_some(how));
        let mut sending = pin!(batch.send(async || {
            calls.set(calls.get() + 1);
            let how = poll_fn(|_| gate.get().map_or(Poll::Pending, Poll::Ready)).await;
            failure.end(how)
        }));
        let mut poll = || match unless_raised(|| poll_once(sending.as_mut())) {
            Some(Poll::Pending) => "pending",
            Some(Poll::Ready(Ok(SendOutcome::NothingSent))) => "not-called",
            Some(Poll::Ready(Ok(SendOutcome::Confirmed))) => "confirmed",
            Some(Poll::Ready(Err(_))) if !failure.is_panic() => "not-known",
            None if failure.is_panic() => "not-known",
            other => panic!("with {failure:?}: {other:?}"),
        };
        assert_eq!(poll(), gives);
        let is_called = ["confirmed", "not-known", "pending"].contains(&gives);
        assert_eq!(calls.get(), i32::from(is_called));
        if gives == "pending" {
            play_pending(steps, |end| {
                gate.set(Some(Some(end)));
                poll()
            });
        }
        assert_eq!(calls.get(), i32::from(is_called));
        self.end_batch(is_called);
    }

    fn play_close(&mut self, numbering: &mut EventNumbering, how: Option<&str>, gives: &Value) {
        if how == Some("cancelled-before") {
            assert_eq!(gives, "not-called");
            drop(numbering.end_run(async |_| -> Result<(), String> { panic!("called") }));
            return;
        }
        let mut event = None;
        let result = unless_raised(|| {
            now(numbering.end_run(async |closing| {
                assert!(event.is_none());
                event = Some(Event::closing(&closing));
                self.failure.end(how)
            }))
        });
        let Some(event) = event else {
            assert_eq!(gives, "not-called");
            assert!(matches!(result, Some(Ok(SendOutcome::NothingSent))));
            return;
        };
        self.check(&event, gives);
        assert_eq!(event.source, gives["source"].as_str().unwrap());
        assert_eq!(event.event_type, "spruit.run.closed");
        assert_eq!(event.key, None);
        let end = match result {
            Some(Ok(SendOutcome::Confirmed)) => "confirmed",
            Some(Err(EndRunError::NotKnown(_))) if !self.failure.is_panic() => "not-known",
            None if self.failure.is_panic() => "not-known",
            other => panic!("{other:?}"),
        };
        assert_eq!(end, gives["batch"]);
        self.end_batch(true);
    }
}

/// For a lost batch, calling `send` or polling its future must panic without calling the program's function.
fn check_lost(batch: NumberedBatch<'_>) {
    let mut is_called = false;
    let send = async || {
        is_called = true;
        Ok::<(), String>(())
    };
    assert!(panics(|| poll_once(pin!(batch.send(send)))));
    assert!(!is_called);
}

/// What a test has to know of the batch that is open.
#[derive(Default)]
struct Open {
    last: Option<i64>,
    /// The last event that found no room, if none was added since. The next one gets the same fields (COUNT-4).
    offered: Option<Event>,
    is_lost: bool,
}

/// Plays what follows a send that is pending. When this returns without an answer, the future is dropped.
fn play_pending(steps: &mut Steps<'_>, mut finish: impl FnMut(&'static str) -> &'static str) {
    for step in steps.by_ref() {
        match action(step) {
            ("late", Some("ok")) => return assert_eq!(finish("ok"), step["gives"]),
            ("late", Some("fails")) => return assert_eq!(finish("fails"), step["gives"]),
            ("end", _) => return assert_eq!(step["gives"], "not-known"),
            ("stale", _) => assert_eq!(step["gives"], "too-late"),
            other => panic!("an unknown step: {other:?}"),
        }
    }
}

fn play(list: &Value, failure: Failure) {
    let limit = list["limit"].as_i64().unwrap();
    let mut player = Player {
        failure,
        limit,
        names: BTreeMap::new(),
        forgotten: Vec::new(),
        candidate: None,
    };
    let mut numbering = EventNumbering::new("3");
    numbering.runs.set_greatest(limit);
    let mut steps = list["steps"].as_array().unwrap().iter().peekable();
    while let Some(step) = steps.next() {
        match action(step) {
            ("begin", _) => {
                assert_eq!(step["gives"], "open");
                player.play_batch(numbering.begin_batch().unwrap(), &mut steps);
            }
            ("close", how) => player.play_close(&mut numbering, how, &step["gives"]),
            // The batch was sent or ended already, so there is nothing to do.
            ("end", _) => assert_eq!(step["gives"], "ended"),
            ("stale", _) => assert_eq!(step["gives"], "too-late"),
            (other, _) => panic!("an unknown step: {other}"),
        }
    }
}

/// Each list is played with an error at `"fails"`, and then with a panic.
#[test]
fn each_shared_list_gives_what_it_says() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/counting.jsonl");
    let lines = fs::read_to_string(path).unwrap();
    let lists: Vec<Value> = lines
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    assert!(lists.len() >= LISTS_AT_LEAST, "{}", lists.len());
    let (left_out, played): (Vec<_>, Vec<_>) =
        lists.iter().partition(|list| list.get("misuse").is_some());
    assert!(left_out.iter().all(|list| list["misuse"] == true));
    assert!(played.len() >= PLAYED_AT_LEAST, "{}", played.len());
    for list in played {
        for failure in [Failure::Error, Failure::Panic] {
            let has_failed = panics(|| play(list, failure));
            assert!(!has_failed, "with {failure:?}: {list}");
        }
    }
}

/// `SOURCE` is good, so that a refusal in a list comes from its empty type alone.
#[test]
fn the_event_that_a_list_refuses_has_one_mistake() {
    let mut numbering = EventNumbering::new("3");
    let mut batch = numbering.begin_batch().unwrap();
    assert_eq!(
        batch.add(&details(SOURCE), [], |_| true),
        Ok(Added::InBatch)
    );
    assert_eq!(batch.add(&details("a"), [], |_| true), Ok(Added::InBatch));
}
