//! The shared lists of events in `testdata/envelopes/check.jsonl`. The page beside them says what they mean.

use std::fs;
use std::path::Path;

use serde_json::Value;

use super::{
    Answer, Counts, EnvelopeFailure, Event, Finding, Named, Numbered, REASONS, Reader, Says, Span,
    failed, name, other_cloud_event,
};

/// So that lists cannot get lost. There can be more, and each is played.
const LISTS_AT_LEAST: usize = 111;

pub(super) fn number(value: &Value, key: &str) -> i64 {
    value[key].as_i64().unwrap()
}

pub(super) fn limit(list: &Value, key: &str) -> usize {
    usize::try_from(number(list, key)).unwrap()
}

/// A key that is there only if it is true.
pub(super) fn is_set(value: &Value, key: &str) -> bool {
    value.get(key).is_some_and(|set| {
        assert_eq!(*set, true, "{value}");
        true
    })
}

fn named_of(run: &Value) -> Named {
    let ranges = run["unknown"].as_array().unwrap().iter();
    Named {
        run: number(run, "run"),
        confirmed: number(run, "confirmed"),
        last: number(run, "last"),
        uncertain: ranges
            .map(|range| (range[0].as_i64().unwrap(), range[1].as_i64().unwrap()))
            .collect(),
    }
}

fn numbered_of(event: &Value) -> Numbered {
    let known = ["run", "number", "confirmed", "earlier", "more", "closing"];
    let mut keys = event.as_object().unwrap().keys();
    assert!(keys.all(|key| known.contains(&key.as_str())), "{event}");
    Numbered {
        run: number(event, "run"),
        number: number(event, "number"),
        confirmed: number(event, "confirmed"),
        says: event.get("earlier").map(|earlier| Says {
            more: event["more"].as_bool().unwrap(),
            named: earlier.as_array().unwrap().iter().map(named_of).collect(),
        }),
        is_closing: is_set(event, "closing"),
    }
}

pub(super) fn event_of(event: &Value, reason: EnvelopeFailure) -> Event {
    match event.as_str() {
        None => numbered_of(event).event(),
        Some("ordinary") => Event::default(),
        Some("cloud-event") => other_cloud_event(),
        Some("failed") => failed(reason),
        Some(other) => panic!("an unknown event: {other}"),
    }
}

pub(super) fn finding_of(finding: &Value, reason: EnvelopeFailure) -> Finding {
    let run = || name(number(finding, "run"));
    let numbers = || Span {
        first: number(finding, "from"),
        last: number(finding, "to"),
    };
    match finding["find"].as_str().unwrap() {
        "missing" => Finding::Missing {
            run: run(),
            numbers: numbers(),
            or_failed: is_set(finding, "or-failed"),
        },
        "given-up" => Finding::GivenUp {
            run: run(),
            numbers: numbers(),
        },
        "not-checked" => Finding::NotChecked {
            run: run(),
            numbers: numbers(),
        },
        "more-runs" => Finding::MoreRuns { run: run() },
        "failed" => Finding::CannotTell(reason),
        other => panic!("an unknown finding: {other}"),
    }
}

/// How the lists write what became of an event.
pub(super) fn text_of_answer(event: &Value, answer: Option<Answer>) -> &str {
    match answer {
        Some(Answer::New) => "new",
        Some(Answer::CameBefore) => "came-before",
        Some(Answer::CannotTell) => "cannot-tell",
        None => event.as_str().unwrap(),
    }
}

pub(super) fn counts_of(counts: &Value) -> Counts {
    assert_eq!(counts.as_object().unwrap().len(), 7, "{counts}");
    let count = |key: &str| counts[key].as_u64().unwrap();
    Counts {
        ordinary: count("ordinary"),
        other_cloud_event: count("cloud-event"),
        failed: count("failed"),
        new: count("new"),
        came_before: count("came-before"),
        cannot_tell: count("cannot-tell"),
        forgotten: count("forgotten"),
    }
}

fn play(list: &Value, reasons: &mut impl Iterator<Item = EnvelopeFailure>) {
    let mut reader = Reader::with_limits(limit(list, "holes"), limit(list, "runs"));
    for step in list["steps"].as_array().unwrap() {
        let reason = reasons.next().unwrap();
        let (event, gives) = (&step["event"], &step["gives"]);
        let answer = reader.read(&event_of(event, reason));
        assert_eq!(
            text_of_answer(event, answer),
            gives["answer"],
            "{step} in {list}"
        );
        let findings = gives["findings"].as_array().unwrap().iter();
        let findings: Vec<_> = findings.map(|found| finding_of(found, reason)).collect();
        assert_eq!(reader.findings, findings, "{step} in {list}");
    }
    assert_eq!(reader.check.counts(), counts_of(&list["counts"]), "{list}");
}

/// Each list is played six times, so that each event that fails does so for each reason.
#[test]
fn each_shared_list_gives_what_it_says() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/check.jsonl");
    let lines = fs::read_to_string(path).unwrap();
    let mut played = 0;
    for line in lines.lines() {
        let list = serde_json::from_str(line).unwrap();
        for skipped in 0..REASONS.len() {
            play(&list, &mut REASONS.into_iter().cycle().skip(skipped));
        }
        played += 1;
    }
    assert!(played >= LISTS_AT_LEAST, "{played}");
}

/// So that a list can rely on each reason.
#[test]
fn the_events_that_fail_do_so_for_their_reason() {
    for reason in REASONS {
        let event = failed(reason);
        assert_eq!(event.envelope(), crate::Envelope::Failed(reason));
    }
}
