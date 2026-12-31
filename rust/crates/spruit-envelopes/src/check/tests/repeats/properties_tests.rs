//! What holds for all events, tried on random ones.

use std::collections::{BTreeMap, VecDeque};

use proptest::prelude::*;

use super::super::Answer;
use super::form_tests::form_of;
use super::{
    Check, Dropped, EventCheck, HOLES, OwnedFields, OwnedValue, Parts, name, plain, shared_key,
    used_twice,
};

/// Few letters, so that two texts often begin in the same way.
fn text() -> impl Strategy<Value = String> {
    "[abä]{0,3}"
}

fn bytes() -> impl Strategy<Value = Vec<u8>> {
    prop::collection::vec(0..3_u8, 0..4)
}

fn value() -> impl Strategy<Value = OwnedValue> {
    prop_oneof![
        Just(OwnedValue::Null),
        text().prop_map(OwnedValue::String),
        any::<i64>().prop_map(OwnedValue::Long),
        (-2..3_i64).prop_map(OwnedValue::Long),
        any::<u64>().prop_map(OwnedValue::Double),
        // As a long, the same number has the same eight bytes.
        (0..3_u64).prop_map(OwnedValue::Double),
        bytes().prop_map(OwnedValue::Bytes),
    ]
}

fn entries() -> impl Strategy<Value = BTreeMap<String, OwnedValue>> {
    prop::collection::btree_map(text(), value(), 0..4)
}

fn fields() -> impl Strategy<Value = OwnedFields> {
    (
        prop::array::uniform9(prop::option::of(text())),
        prop::option::of(bytes()),
        prop::array::uniform2(prop::option::of(-2..3_i64)),
        prop::option::of(any::<u32>()),
    )
        .prop_map(|(texts, user_id, times, group_sequence)| OwnedFields {
            texts,
            user_id,
            times,
            group_sequence,
        })
}

fn parts() -> impl Strategy<Value = Parts> {
    (
        prop::option::of(text()),
        fields(),
        entries(),
        entries(),
        prop::option::of(bytes()),
    )
        .prop_map(
            |(partition_key, fields, properties, annotations, body)| Parts {
                partition_key,
                fields,
                properties,
                annotations,
                body,
            },
        )
}

/// How many parts of an event [`with_one_part_of`] tells apart: 13 fields, and 4 others.
const PARTS: usize = 17;

/// The event with one part taken from another one.
fn with_one_part_of(event: &Parts, other: &Parts, part: usize) -> Parts {
    let (mut changed, other) = (event.clone(), other.clone());
    let fields = &mut changed.fields;
    match part {
        0 => changed.partition_key = other.partition_key,
        1 => changed.properties = other.properties,
        2 => changed.annotations = other.annotations,
        3 => changed.body = other.body,
        4 => fields.user_id = other.fields.user_id,
        5 => fields.group_sequence = other.fields.group_sequence,
        6 | 7 => fields.times[part - 6] = other.fields.times[part - 6],
        _ => fields.texts[part - 8].clone_from(&other.fields.texts[part - 8]),
    }
    changed
}

/// An event of the stream: its run, its number, which of the contents it has, whether its names are turned round, and whether one of its
/// values was dropped.
type Given = (i64, i64, usize, bool, bool);

fn given() -> impl Strategy<Value = Given> {
    (
        1..=2_i64,
        1..=3_i64,
        0..CONTENTS,
        any::<bool>(),
        prop::bool::weighted(0.1),
    )
}

const CONTENTS: usize = 4;

/// Two contents, and each again with one part of the other. So most of those that differ do so in one part.
fn contents() -> impl Strategy<Value = [Parts; CONTENTS]> {
    (parts(), parts(), 0..PARTS).prop_map(|(one, other, part)| {
        let changed = with_one_part_of(&one, &other, part);
        let other_changed = with_one_part_of(&other, &one, part);
        [one, other, changed, other_changed]
    })
}

/// Plays the stream, and compares each step with a plain list of the events themselves.
fn play(contents: &[Parts; CONTENTS], stream: &[Given], limit: u16, runs: usize) {
    let numbers = Check::with_limits(HOLES, runs);
    let mut check = EventCheck::with(numbers, limit, shared_key).unwrap();
    let mut latest: VecDeque<(i64, i64, &Parts)> = VecDeque::new();
    let (mut repeats, mut not_compared) = (0, 0);
    let mut findings = Vec::new();
    for (run, number, content, is_turned, was_dropped) in stream {
        let event = (*run, *number, &contents[*content]);
        let has_number = |other: &(i64, i64, &Parts)| (other.0, other.1) == (*run, *number);
        let is_same = !was_dropped && latest.contains(&event);
        let is_used_twice = !was_dropped && !is_same && latest.iter().any(has_number);
        let dropped = if *was_dropped {
            Dropped::SomethingOrUnknown
        } else {
            Dropped::Nothing
        };
        let real = plain(*run, *number, 0).event();
        let checked = event.2.with(*is_turned, dropped, |content| {
            check.take(&real.envelope(), content, &mut findings)
        });

        assert_eq!(checked.is_delivered, !is_same, "{event:?}");
        let found = findings.contains(&used_twice(*run, *number));
        assert_eq!(found, is_used_twice, "{event:?}");
        repeats += u64::from(is_same);
        let is_new = checked.answer == Some(Answer::New);
        not_compared += u64::from(!is_same && !is_used_twice && !is_new);
        if checked.is_delivered && !was_dropped {
            latest.push_back(event);
            if latest.len() > limit.into() {
                latest.pop_front();
            }
        }
    }
    let counts = check.counts();
    assert_eq!(
        (counts.repeats, counts.not_compared),
        (repeats, not_compared)
    );
    let runs_and_numbers = check.delivered().in_order().into_iter();
    let kept: Vec<_> = runs_and_numbers
        .map(|(run, number, _)| (run, number))
        .collect();
    let expected = latest.iter();
    let expected: Vec<_> = expected
        .map(|event| (name(event.0).to_bytes(), event.1))
        .collect();
    assert_eq!(kept, expected);
}

proptest! {
    /// Each event that is left out equals, part by part, one that was let through and is among the latest. And each event that is delivered
    /// and can be compared equals none of those. Random streams matter, since events come, go out of the list and come again in any order. The
    /// list has room for 1 to 7 events, and there are at most 24 different ones.
    #[test]
    fn an_event_is_left_out_if_and_only_if_the_same_one_is_among_the_latest(
        contents in contents(),
        stream in prop::collection::vec(given(), 1..60),
        limit in 1..=7_u16,
        runs in 1..=2_usize,
    ) {
        play(&contents, &stream, limit, runs);
    }

    /// Two events that differ in one part have different forms, and one event has one form, whatever the order of its names. Random parts
    /// matter, since a missing length or kind shows only where two parts can be cut in another way. The texts are short, and have few letters.
    #[test]
    fn events_have_the_same_form_if_and_only_if_they_are_the_same(
        one in parts(),
        other in parts(),
        part in 0..PARTS,
    ) {
        let changed = with_one_part_of(&one, &other, part);
        let forms = [form_of(name(1), 1, &one, false), form_of(name(1), 1, &changed, true)];
        prop_assert_eq!(forms[0] == forms[1], one == changed, "part {}", part);
    }

    /// The same for the run and the number, which stand beside the content.
    #[test]
    fn another_run_or_number_gives_another_form(
        parts in parts(),
        one in (1..4_i64, 1..4_i64),
        other in (1..4_i64, 1..4_i64),
    ) {
        let forms = [one, other].map(|(run, number)| form_of(name(run), number, &parts, false));
        prop_assert_eq!(forms[0] == forms[1], one == other);
    }
}
