//! What a program gets of an event, and what a log gets.

use std::ptr;

use super::{Event, Kept};
use crate::{Envelope, EnvelopeFailure, Property};

const KEY: &str = "pump-\u{e9}";

/// The example of the format's page, with its own check value.
fn example() -> Event {
    Event::with(&[
        ("specversion", "1.0"),
        ("type", "com.example.reading"),
        ("source", "/plant-7/line-2"),
        (
            "id",
            "0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001",
        ),
        ("partitionkey", KEY),
        ("spruitnumber", "00000000000000000001"),
        ("spruitrun", "0f8c1b6e5d2a47939e10c4b7a6f3d852"),
        ("spruitconfirmed", "00000000000000000000"),
        (
            "spruitended",
            "all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44",
        ),
        ("spruitcheck", "1-ad17421c"),
    ])
}

#[test]
fn the_example_of_the_page_gives_its_values() {
    let event = example();
    let numbered = event.unwrap_numbered();
    assert_eq!(numbered.number(), 1);
    assert_eq!(
        numbered.run().to_string(),
        "0f8c1b6e5d2a47939e10c4b7a6f3d852"
    );
    assert_eq!(numbered.partition_key(), Some(KEY));
    assert!(!numbered.is_closing());
    let fields = numbered.fields();
    assert_eq!(fields.event_type(), "com.example.reading");
    assert_eq!(fields.source(), "/plant-7/line-2");
    assert_eq!(
        fields.id(),
        "0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001"
    );
}

#[test]
fn a_closing_event_without_a_key_says_so() {
    let mut event = Event::numbered();
    event.set_text("spruitclosing", "true");
    event.seal();
    let numbered = event.unwrap_numbered();
    assert!(numbered.is_closing());
    assert_eq!(numbered.partition_key(), None);
    assert_eq!(numbered.number(), 7);
}

#[test]
fn the_greatest_number_arrives_whole() {
    let mut event = Event::numbered();
    event.set_text("spruitnumber", "09223372036854775807");
    event.seal();
    assert_eq!(event.unwrap_numbered().number(), i64::MAX);
}

/// The check for missing events gets these, and the program doesn't.
#[test]
fn the_confirmed_number_and_the_statement_reach_the_check() {
    let event = example();
    let numbered = event.unwrap_numbered();
    assert_eq!(numbered.confirmed, 0);
    let runs: Vec<_> = numbered.ended.unwrap().runs().collect();
    let [ended] = &runs[..] else {
        panic!("{} runs", runs.len());
    };
    assert_eq!(ended.run.to_string(), "b7e4419d02c85f6aa3317c0e9bd64f28");
    let event = Event::numbered();
    let numbered = event.unwrap_numbered();
    assert_eq!(numbered.confirmed, 6);
    assert!(numbered.ended.is_none());
}

/// A program can't get them, so it can't tell why two such events would differ.
#[test]
fn events_that_differ_only_in_what_a_program_does_not_get_are_equal() {
    let first = example();
    let mut other = example();
    other.remove("spruitended");
    other.seal();
    assert_eq!(first.envelope(), other.envelope());
    let seventh = Event::numbered();
    let mut other = Event::numbered();
    other.set_text("spruitconfirmed", "00000000000000000003");
    other.seal();
    assert_eq!(seventh.envelope(), other.envelope());
}

#[test]
fn events_that_differ_in_a_value_that_a_program_gets_are_not_equal() {
    let event = Event::numbered();
    for (field, text) in [
        ("type", "x"),
        ("source", "x"),
        ("id", "x"),
        ("spruitnumber", "00000000000000000008"),
        ("spruitrun", "b7e4419d02c85f6aa3317c0e9bd64f28"),
        ("partitionkey", "x"),
        ("spruitclosing", "true"),
    ] {
        let mut other = event.clone();
        other.set_text(field, text);
        other.seal();
        assert_ne!(event.unwrap_numbered(), other.unwrap_numbered(), "{field}");
    }
}

#[test]
fn another_cloud_event_gives_its_three_texts() {
    let event = Event::with(&[
        ("specversion", "1.0"),
        ("type", "a"),
        ("source", "b"),
        ("id", "c"),
    ]);
    let Envelope::OtherCloudEvent(fields) = event.envelope() else {
        panic!("{event:?}");
    };
    assert_eq!(
        (fields.event_type(), fields.source(), fields.id()),
        ("a", "b", "c")
    );
}

/// The text is the event's own, and no copy.
#[test]
fn what_is_returned_borrows_from_the_event() {
    let in_text = example();
    for event in [&in_text, &in_text.in_bytes()] {
        let place_of = |name: &str| match event.property(name) {
            Property::Text(text) => ptr::from_ref(text.as_bytes()),
            Property::Bytes(bytes) => ptr::from_ref(bytes),
            Property::Absent | Property::NotText => panic!("{name}"),
        };
        let numbered = event.unwrap_numbered();
        let fields = numbered.fields();
        for (name, text) in [
            ("cloudEvents:type", fields.event_type()),
            ("cloudEvents:source", fields.source()),
            ("cloudEvents:id", fields.id()),
            (
                "cloudEvents:partitionkey",
                numbered.partition_key().unwrap(),
            ),
        ] {
            assert!(ptr::eq(place_of(name), text.as_bytes()), "{name}");
        }
    }
}

#[test]
fn debug_shows_the_run_and_the_number_and_no_text() {
    assert_eq!(
        format!("{:?}", example().envelope()),
        "Numbered(NumberedEvent { run: RunName(0f8c1b6e5d2a47939e10c4b7a6f3d852), number: 1, is_closing: false, .. })"
    );
}

#[test]
fn debug_shows_no_text_of_another_cloud_event() {
    let event = Event::with(&[
        ("specversion", "1.0"),
        ("type", "a"),
        ("source", "b"),
        ("id", "c"),
    ]);
    assert_eq!(
        format!("{:?}", event.envelope()),
        "OtherCloudEvent(CloudEventFields { .. })"
    );
}

#[test]
fn debug_shows_a_failure_by_its_name() {
    let mut event = Event::numbered();
    event.set("spruitrun", Kept::Null);
    let envelope = event.envelope();
    assert_eq!(envelope, Envelope::Failed(EnvelopeFailure::MissingField));
    assert_eq!(format!("{envelope:?}"), "Failed(MissingField)");
}

#[test]
fn debug_shows_no_value_of_a_property() {
    for (property, shown) in [
        (Property::Absent, "Absent"),
        (Property::Text("secret"), "Text(..)"),
        (Property::Bytes(b"secret"), "Bytes(..)"),
        (Property::NotText, "NotText"),
    ] {
        assert_eq!(format!("{property:?}"), shown);
    }
}
