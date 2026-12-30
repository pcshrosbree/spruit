//! What holds for every event, tried on random ones.

use proptest::prelude::*;

use super::{Event, Kept, PREFIXES};
use crate::{Envelope, EnvelopeFailure};

const FIELDS: [&str; 11] = [
    "specversion",
    "type",
    "source",
    "id",
    "sequence",
    "partitionkey",
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
    "spruitended",
    "spruitclosing",
];

/// A text that is good in some field, or nearly so, or anything.
fn texts() -> impl Strategy<Value = String> {
    prop_oneof![
        prop::sample::select(vec![
            "",
            "1.0",
            "true",
            "application/cloudevents",
            "00000000000000000001",
            "0f8c1b6e5d2a47939e10c4b7a6f3d852",
            "1-f364c307",
            "all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44",
        ])
        .prop_map(str::to_owned),
        "[0-9a-f,;-]{0,40}",
        any::<String>(),
    ]
}

fn values() -> impl Strategy<Value = Kept> {
    prop_oneof![
        1 => Just(Kept::Null),
        1 => Just(Kept::NotText),
        6 => texts().prop_map(Kept::Text),
        2 => texts().prop_map(|text| Kept::Bytes(text.into_bytes())),
        1 => prop::collection::vec(any::<u8>(), 0..40).prop_map(Kept::Bytes),
    ]
}

/// A new value of a field.
#[derive(Debug, Clone)]
struct Change {
    field: &'static str,
    prefix: &'static str,
    value: Kept,
    /// Whether the field also stays under its other prefixes.
    is_beside: bool,
}

fn changes() -> impl Strategy<Value = Change> {
    let field = prop::sample::select(FIELDS.to_vec());
    let prefix = prop::sample::select(PREFIXES.to_vec());
    let is_beside = prop::bool::weighted(0.1);
    (field, prefix, values(), is_beside).prop_map(|(field, prefix, value, is_beside)| Change {
        field,
        prefix,
        value,
        is_beside,
    })
}

/// A number of a run and one below it, both in their form.
fn numbers() -> impl Strategy<Value = (i64, i64)> {
    (1..=i64::MAX).prop_flat_map(|number| (Just(number), 0..number))
}

fn not_empty() -> impl Strategy<Value = String> {
    any::<String>().prop_filter("not empty", |text| !text.is_empty())
}

proptest! {
    /// No event makes a reader panic, and none costs more than 34 lookups. If the check value was made for the event, the check value is
    /// never the reason of a failure. Each event is an empty one or a good one with a few random changes, so that many get as far as the
    /// check value and the forms. Any of the 11 fields under any prefix, as text or as bytes, and any content type.
    #[test]
    fn no_event_makes_a_reader_panic(
        start in prop::sample::select(vec![Event::default(), Event::numbered(), Event::first()]),
        content_type in prop::option::of(texts()),
        changes in prop::collection::vec(changes(), 0..6),
        by_property in prop::option::of(values()),
        is_sealed in any::<bool>(),
    ) {
        let mut event = Event { content_type, ..start };
        for Change { field, prefix, value, is_beside } in changes {
            if !is_beside {
                event.remove(field);
            }
            event.set_property(&format!("{prefix}{field}"), value);
        }
        if let Some(value) = by_property {
            event.set_property("content-type", value);
        }
        if is_sealed {
            event.seal();
        }
        prop_assert!(event.lookups().len() <= 34);
        let envelope = event.envelope();
        let in_bytes = event.in_bytes();
        prop_assert_eq!(envelope, in_bytes.envelope());
        if let (true, Envelope::Failed(failure)) = (is_sealed, envelope) {
            prop_assert_ne!(failure, EnvelopeFailure::UnknownVersion);
            prop_assert_ne!(failure, EnvelopeFailure::WrongCheckValue);
        }
    }

    /// An event with any texts, a run, and a number in their form has the check value that the page gives, and its values arrive as they were
    /// sent. The test works the check value out bit by bit. Any characters, up to about 100 of them.
    #[test]
    fn any_texts_arrive_under_the_right_check_value(
        event_type in not_empty(),
        source in not_empty(),
        id in not_empty(),
        key in prop::option::of(not_empty()),
        run in any::<u128>(),
        (number, confirmed) in numbers(),
        is_closing in any::<bool>(),
    ) {
        let run = format!("{run:032x}");
        let mut event = Event::with(&[
            ("specversion", "1.0"),
            ("type", &event_type),
            ("source", &source),
            ("id", &id),
            ("sequence", &format!("{number:020}")),
            ("spruitrun", &run),
            ("spruitconfirmed", &format!("{confirmed:020}")),
        ]);
        if let Some(key) = &key {
            event.set_text("partitionkey", key);
        }
        if is_closing {
            event.set_text("spruitclosing", "true");
        }
        event.seal();
        let numbered = event.unwrap_numbered();
        prop_assert_eq!(numbered.fields().event_type(), event_type);
        prop_assert_eq!(numbered.fields().source(), source);
        prop_assert_eq!(numbered.fields().id(), id);
        prop_assert_eq!(numbered.partition_key(), key.as_deref());
        prop_assert_eq!(numbered.run().to_string(), run);
        prop_assert_eq!(numbered.number(), number);
        prop_assert_eq!(numbered.is_closing(), is_closing);
    }

    /// A long text counts whole: its length has up to five digits, and a change at any place is noticed. One letter, up to 69,999 times.
    #[test]
    fn a_change_anywhere_in_a_long_text_is_noticed(length in 1_usize..70_000, place in any::<prop::sample::Index>()) {
        let mut source = "a".repeat(length);
        let mut event = Event::numbered();
        event.set_text("source", &source);
        event.seal();
        event.unwrap_numbered();
        let place = place.index(length);
        source.replace_range(place..=place, "b");
        event.set_text("source", &source);
        prop_assert_eq!(event.envelope(), Envelope::Failed(EnvelopeFailure::WrongCheckValue));
    }
}
