//! When the hub's three fields can be used.

use super::super::hub_fields::{EventAt, HubFieldFault, HubFields};
use super::super::value::Value;

const NUMBER: (&str, Value<'_>) = ("x-opt-sequence-number", Value::Long(7));
const TIME: (&str, Value<'_>) = ("x-opt-enqueued-time", Value::Timestamp(1500));
const OFFSET: (&str, Value<'_>) = ("x-opt-offset", Value::String("100"));

fn fields_of<'m>(annotations: &[(&str, Value<'m>)]) -> HubFields<'m> {
    let mut fields = HubFields::default();
    for (name, value) in annotations {
        assert!(HubFields::has(name), "{name} is one of the three");
        fields.take(name, *value);
    }
    fields
}

#[test]
fn all_three_give_the_events_place() {
    let expected = EventAt {
        sequence_number: 7,
        enqueued_time: 1500,
        offset: "100",
    };
    assert_eq!(fields_of(&[NUMBER, TIME, OFFSET]).all(), Ok(expected));
    assert_eq!(fields_of(&[OFFSET, TIME, NUMBER]).all(), Ok(expected));
}

#[test]
fn another_annotation_is_left_to_the_caller() {
    let mut fields = fields_of(&[NUMBER, TIME, OFFSET]);
    let before = fields;
    for name in ["x-opt-sequence-number-epoch", "X-OPT-OFFSET", ""] {
        assert!(!HubFields::has(name), "{name}");
        fields.take(name, Value::Long(1));
    }
    assert_eq!(fields, before);
}

/// The first in this order: the number, the time, the offset.
#[test]
fn the_first_one_that_is_missing_is_named() {
    use HubFieldFault::{EnqueuedTime, Offset, SequenceNumber};
    assert_eq!(fields_of(&[]).all(), Err(SequenceNumber));
    assert_eq!(fields_of(&[TIME, OFFSET]).all(), Err(SequenceNumber));
    assert_eq!(fields_of(&[NUMBER]).all(), Err(EnqueuedTime));
    assert_eq!(fields_of(&[NUMBER, TIME]).all(), Err(Offset));
}

/// Neither value counts, not even if both are the same, or the second is null.
#[test]
fn one_that_comes_again_cannot_be_used() {
    for twice in [NUMBER, TIME, OFFSET] {
        for second in [twice.1, Value::Null] {
            let fields = fields_of(&[NUMBER, TIME, OFFSET, (twice.0, second)]);
            let expected = match twice.0 {
                "x-opt-sequence-number" => HubFieldFault::SequenceNumber,
                "x-opt-enqueued-time" => HubFieldFault::EnqueuedTime,
                _ => HubFieldFault::Offset,
            };
            assert_eq!(fields.all(), Err(expected), "{} twice", twice.0);
            let three_times = fields_of(&[NUMBER, TIME, OFFSET, twice, twice]);
            assert_eq!(three_times.all(), fields.all(), "{} three times", twice.0);
        }
    }
}

#[test]
fn a_value_that_does_not_fit_cannot_be_used() {
    use HubFieldFault::{EnqueuedTime, Offset, SequenceNumber};
    let cases = [
        (NUMBER.0, Value::Signed(7), SequenceNumber),
        (NUMBER.0, Value::Ulong(7), SequenceNumber),
        (NUMBER.0, Value::Null, SequenceNumber),
        (TIME.0, Value::Long(1500), EnqueuedTime),
        (TIME.0, Value::Timestamp(-62_135_596_800_001), EnqueuedTime),
        (TIME.0, Value::Timestamp(253_402_300_800_000), EnqueuedTime),
        (OFFSET.0, Value::String(""), Offset),
        (OFFSET.0, Value::Symbol("100"), Offset),
        (OFFSET.0, Value::Long(100), Offset),
    ];
    for (case, (name, value, expected)) in cases.into_iter().enumerate() {
        let others = [NUMBER, TIME, OFFSET];
        let annotations = others.map(|one| if one.0 == name { (name, value) } else { one });
        assert_eq!(
            fields_of(&annotations).all(),
            Err(expected),
            "case {case}, {name}"
        );
    }
}

#[test]
fn the_offset_is_never_shown() {
    let mut fields = HubFields::default();
    fields.take("x-opt-sequence-number", Value::Long(7));
    fields.take("x-opt-enqueued-time", Value::Timestamp(0));
    fields.take("x-opt-offset", Value::String("made-up-secret"));
    let shown = format!("{fields:?} {:?}", fields.all().unwrap());
    assert!(shown.contains('7') && !shown.contains("secret"), "{shown}");
}
