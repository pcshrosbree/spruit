//! One storage for many events: nothing of an earlier event stays, and it stops growing.

use super::{AttributeStorage, EnvelopeDetails, WrittenEnvelope, look, place};
use crate::refusal::RefusalReason;

type Attributes<'e> = [(&'e str, &'e str)];

const TIME: (&str, &str) = ("time", "2026-04-10T10:00:00Z");
const LONG: &Attributes<'_> = &[("subject", "a"), TIME, ("sequence", "17"), ("b", "c")];

fn details<'e>(attributes: &'e Attributes<'e>) -> EnvelopeDetails<'e> {
    EnvelopeDetails {
        event_type: "com.example.reading",
        source: "/plant-7/line-2",
        attributes,
        ..EnvelopeDetails::default()
    }
}

/// Looks at an event and writes it, and gives the further attributes back as they were written.
fn write(attributes: &Attributes<'_>, storage: &mut AttributeStorage) -> Vec<(String, String)> {
    let details = details(attributes);
    assert_eq!(look(&details, [], storage), Ok(()));
    let written = WrittenEnvelope::new(details, place(7, 6), storage);
    let further = written.iter().skip(8);
    further
        .map(|(name, text)| (name.to_owned(), text.to_owned()))
        .collect()
}

fn expected(attributes: &Attributes<'_>) -> Vec<(String, String)> {
    let pairs = attributes.iter();
    pairs
        .map(|(name, text)| (format!("cloudEvents:{name}"), (*text).to_owned()))
        .collect()
}

#[test]
fn a_shorter_event_and_one_without_attributes_can_follow_a_long_one() {
    let mut storage = AttributeStorage::default();
    for attributes in [
        LONG,
        &[("a", "x"), ("subject", "y")],
        LONG,
        &[("a", "x")],
        LONG,
        &[],
    ] {
        assert_eq!(write(attributes, &mut storage), expected(attributes));
    }
}

/// The refused event gets as far as the search for a name that comes twice, and has more attributes than the good one.
#[test]
fn a_good_event_can_follow_a_refused_one() {
    let mut storage = AttributeStorage::default();
    let refused = [("b", "x"), ("a", "x"), ("b", "x"), ("a", "x"), ("c", "x")];
    for good in [&[("a", "x"), ("b", "y")][..], &[("b", "x")], &[]] {
        let refusal = look(&details(&refused), [], &mut storage).unwrap_err();
        assert_eq!(
            (refusal.reason, refusal.name),
            (RefusalReason::NameNotAllowed, "a")
        );
        assert_eq!(write(good, &mut storage), expected(good));
    }
}

/// The two parts are all of the heap that an event uses, and after the first one they are large enough. An allocation that is freed on
/// the way isn't seen here.
#[test]
fn it_grows_with_the_first_event_and_not_with_others_of_that_size() {
    let mut storage = AttributeStorage::default();
    write(&[], &mut storage);
    assert_eq!(storage.capacities(), (0, 0));
    write(LONG, &mut storage);
    let after_the_first = storage.capacities();
    assert!(after_the_first.0 > 0 && after_the_first.1 >= LONG.len());
    let turned: Vec<_> = LONG.iter().copied().rev().collect();
    for _ in 0..100 {
        for attributes in [LONG, &turned, &[], &[TIME]] {
            write(attributes, &mut storage);
            assert_eq!(storage.capacities(), after_the_first);
        }
    }
}
