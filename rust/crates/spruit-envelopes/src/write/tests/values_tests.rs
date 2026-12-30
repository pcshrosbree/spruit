//! What the writer makes, value by value, and where the texts are.

use super::{AttributeStorage, EnvelopeDetails, Place, RUN, Sent, WrittenEnvelope, place};
use crate::write::{CLOSING_BODY, CLOSING_CONTENT_TYPE};
use crate::{NumberedEvent, field, look};

const ENDED: &str = "all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44";

fn details() -> EnvelopeDetails<'static> {
    EnvelopeDetails {
        event_type: "com.example.reading",
        source: "/plant-7/line-2",
        partition_key: Some("pump-\u{e9}"),
        content_type: Some("text/plain"),
        ..EnvelopeDetails::default()
    }
}

#[test]
fn the_example_of_the_page_comes_out_as_it_stands_there() {
    let place = Place {
        ended: Some(ENDED),
        ..place(1, 0)
    };
    let storage = &mut AttributeStorage::default();
    let written = WrittenEnvelope::new(details(), place, storage);
    let expected = [
        ("cloudEvents:specversion", "1.0"),
        ("cloudEvents:type", "com.example.reading"),
        ("cloudEvents:source", "/plant-7/line-2"),
        (
            "cloudEvents:id",
            "0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001",
        ),
        ("cloudEvents:partitionkey", "pump-\u{e9}"),
        ("cloudEvents:spruitnumber", "00000000000000000001"),
        ("cloudEvents:spruitrun", RUN),
        ("cloudEvents:spruitconfirmed", "00000000000000000000"),
        ("cloudEvents:spruitcheck", "1-ad17421c"),
        ("cloudEvents:spruitended", ENDED),
    ];
    assert_eq!(Vec::from_iter(written.iter()), expected);
}

#[test]
fn only_the_first_event_of_a_run_names_earlier_ones() {
    let place = Place {
        ended: Some(ENDED),
        ..place(2, 1)
    };
    let storage = &mut AttributeStorage::default();
    let written = WrittenEnvelope::new(details(), place, storage);
    assert!(
        written
            .iter()
            .all(|(name, _)| name != field::ENDED.written())
    );
    Sent::new(None, &written).read_numbered();
}

#[test]
fn a_closing_event_has_its_type_and_says_that_it_closes() {
    let place = Place {
        ended: Some(ENDED),
        ..place(1, 0)
    };
    let written = WrittenEnvelope::closing("/plant-7/line-2", place);
    let numbered: NumberedEvent<'_> =
        Sent::new(Some(CLOSING_CONTENT_TYPE), &written).read_numbered();
    assert!(numbered.is_closing());
    assert_eq!(numbered.fields().event_type(), "spruit.run.closed");
    assert_eq!(numbered.fields().source(), "/plant-7/line-2");
    assert_eq!(numbered.partition_key(), None);
    assert!(
        written
            .iter()
            .any(|pair| pair == ("cloudEvents:spruitclosing", "true"))
    );
    assert!(
        written
            .iter()
            .any(|pair| pair == ("cloudEvents:spruitended", ENDED))
    );
    assert_eq!(
        (CLOSING_CONTENT_TYPE, CLOSING_BODY),
        ("application/json", b"{}".as_slice())
    );
}

#[test]
fn attributes_keep_the_order_and_the_texts_of_the_program() {
    let attributes = [("subject", "pump 5"), ("a", ""), ("sequence", "17")];
    let details = EnvelopeDetails {
        attributes: &attributes,
        ..details()
    };
    let storage = &mut AttributeStorage::default();
    let written = WrittenEnvelope::new(details, place(7, 6), storage);
    let expected = [
        ("cloudEvents:subject", "pump 5"),
        ("cloudEvents:a", ""),
        ("cloudEvents:sequence", "17"),
    ];
    assert_eq!(Vec::from_iter(written.iter().skip(9)), expected);
}

#[test]
fn debug_shows_no_text() {
    let storage = &mut AttributeStorage::default();
    let written = WrittenEnvelope::new(details(), place(7, 6), storage);
    assert_eq!(format!("{written:?}"), "WrittenEnvelope { .. }");
}

/// Whether a text lies inside another piece of memory.
fn is_inside(text: &str, memory: std::ops::Range<usize>) -> bool {
    let text = text.as_bytes().as_ptr_range();
    memory.start <= text.start.addr() && text.end.addr() <= memory.end
}

/// Without further attributes, each text is a constant, one that the program gave, or in the value itself, and the storage
/// stays without memory. This shows what the value keeps, and not what was allocated and freed on the way: to count that takes an
/// allocator of the test's own, which needs `unsafe`.
#[test]
fn an_event_without_further_attributes_keeps_nothing_on_the_heap() {
    let storage = &mut AttributeStorage::default();
    let written = WrittenEnvelope::new(details(), place(7, 6), storage);
    let start = std::ptr::from_ref(&written).addr();
    let own = start..start + size_of_val(&written);
    let mut made = Vec::new();
    for (name, text) in written.iter() {
        if is_inside(text, own.clone()) {
            made.push(name);
        } else {
            let given = ["1.0", details().event_type, details().source, "pump-\u{e9}"];
            assert!(given.contains(&text), "{name}");
        }
    }
    let expected = [
        &field::ID,
        &field::NUMBER,
        &field::RUN,
        &field::CONFIRMED,
        &field::CHECK,
    ];
    assert_eq!(made, expected.map(field::Field::written));
    assert_eq!(storage.capacities(), (0, 0));
}

/// Not the number before, which is the same in many events. The check value covers what is written.
#[test]
fn the_confirmed_number_is_the_one_that_was_given() {
    for (number, confirmed, text) in [
        (7, 3, "00000000000000000003"),
        (7, 0, "00000000000000000000"),
        (i64::MAX, 41, "00000000000000000041"),
    ] {
        let storage = &mut AttributeStorage::default();
        let written = WrittenEnvelope::new(details(), place(number, confirmed), storage);
        let pair = ("cloudEvents:spruitconfirmed", text);
        assert!(written.iter().any(|written| written == pair), "{pair:?}");
        assert_eq!(Sent::new(None, &written).read_numbered().number(), number);
    }
}

/// The writer doesn't look, but it doesn't panic either, whatever it gets.
#[test]
fn numbers_out_of_their_range_do_not_panic() {
    for (number, confirmed) in [(0, 0), (-1, -1), (i64::MIN, i64::MAX)] {
        let storage = &mut AttributeStorage::default();
        let written = WrittenEnvelope::new(details(), place(number, confirmed), storage);
        assert_eq!(written.iter().count(), 9);
    }
    let storage = &mut AttributeStorage::default();
    assert_eq!(look::look(&details(), [], storage), Ok(()));
}
