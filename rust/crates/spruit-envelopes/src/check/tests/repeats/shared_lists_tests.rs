//! The shared lists of events in `testdata/envelopes/delivered.jsonl`. The page beside them says what they mean.

use std::fs;
use std::path::Path;

use serde_json::Value;

use super::super::lists_tests::{
    counts_of, event_of, finding_of, is_set, limit, number, text_of_answer,
};
use super::super::{Check, EnvelopeFailure, REASONS};
use super::{Dropped, EventCheck, Finding, Parts, shared_key, used_twice};
use crate::check::repeats::AllCounts;

/// So that lists cannot get lost. There can be more, and each is played.
const LISTS_AT_LEAST: usize = 43;

/// Takes a key out, so that what is left has the form of the lists for the first step.
fn take(value: &mut Value, key: &str) -> Option<Value> {
    value.as_object_mut().and_then(|object| object.remove(key))
}

fn finding(value: &Value, reason: EnvelopeFailure) -> Finding {
    if value["find"] == "number-used-twice" {
        used_twice(number(value, "run"), number(value, "number"))
    } else {
        finding_of(value, reason)
    }
}

fn all_counts(counts: &Value) -> AllCounts {
    let mut counts = counts.clone();
    let mut count = |key| take(&mut counts, key).unwrap().as_u64().unwrap();
    let (repeats, not_compared) = (count("repeats"), count("not-compared"));
    AllCounts {
        numbers: counts_of(&counts),
        repeats,
        not_compared,
    }
}

fn play(list: &Value, reasons: &mut impl Iterator<Item = EnvelopeFailure>) {
    let numbers = Check::with_limits(limit(list, "holes"), limit(list, "runs"));
    let events = u16::try_from(limit(list, "events")).unwrap();
    let mut check = EventCheck::with(numbers, events, shared_key).unwrap();
    let mut findings = Vec::new();
    for step in list["steps"].as_array().unwrap() {
        let reason = reasons.next().unwrap();
        let (mut event, gives) = (step["event"].clone(), &step["gives"]);
        let dropped = if is_set(&event, "dropped") {
            Dropped::SomethingOrUnknown
        } else {
            Dropped::Nothing
        };
        take(&mut event, "dropped");
        let content = take(&mut event, "content").map(|content| content.as_u64().unwrap());
        assert_eq!(content.is_some(), event.is_object(), "{step}");
        let parts = Parts::numbered(content.unwrap_or_default().try_into().unwrap());
        let real = event_of(&event, reason);
        let checked = parts.with(false, dropped, |content| {
            check.take(&real.envelope(), content, &mut findings)
        });
        // An event with a number in the list has to be one for the reader of the fields too.
        let has_number = checked.answer.is_some();
        assert_eq!(has_number, event.is_object(), "{step} in {list}");
        assert_eq!(
            text_of_answer(&event, checked.answer),
            gives["answer"],
            "{step} in {list}"
        );
        assert_eq!(checked.is_delivered, gives["delivered"], "{step} in {list}");
        let expected = gives["findings"].as_array().unwrap().iter();
        let expected: Vec<_> = expected.map(|found| finding(found, reason)).collect();
        assert_eq!(findings, expected, "{step} in {list}");
    }
    assert_eq!(check.counts(), all_counts(&list["counts"]), "{list}");
}

/// Each list is played six times, so that each event that fails does so for each reason.
#[test]
fn each_shared_list_gives_what_it_says() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/delivered.jsonl");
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
