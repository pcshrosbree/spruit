//! The events that a read of files and hub knows of and hasn't given.

use super::join_tests::at;
use crate::partition::join::Known;
use crate::partition::known_events::KnownEvents;

/// Each is known by its number, and its error is that number with a word for its place.
fn one_in_each_place() -> KnownEvents<&'static str> {
    let mut known = KnownEvents::default();
    known.is_from_the_start(Known::Event(at(9, 90)), Some("start"));
    known.is_found(Known::Number(7), Some("found"));
    known.is_brought(Known::Number(6), Some("brought"));
    known.is_named(at(8, 80));
    known
}

/// Of several that the stream would go past, the lowest comes first, with its own error. The others are over too.
#[test]
fn the_lowest_that_is_missing_comes_first() {
    for (next, expected) in [
        (5, Ok(())),
        (7, Err((Known::Number(6), Some("brought")))),
        (10, Err((Known::Number(6), Some("brought")))),
    ] {
        assert_eq!(one_in_each_place().meets(at(next, 0)), expected, "{next}");
    }
    let mut known = one_in_each_place();
    for number in [6, 7] {
        assert_eq!(known.meets(at(number, 0)), Ok(()));
    }
    assert!(!known.has_found_one());
    assert_eq!(known.meets(at(9, 90)), Err((Known::Event(at(8, 80)), None)));
    assert!(!known.has_any());
}

/// Only an event that the hub has given in place of the last one holds back the next check.
#[test]
fn a_named_event_holds_back_no_check() {
    let mut known = KnownEvents::<()>::default();
    known.is_from_the_start(Known::Event(at(9, 90)), None);
    known.is_named(at(8, 80));
    assert!(known.has_any() && !known.has_found_one());
    // At a switch, the hub was opened at the last event too, and gave a later one.
    known.is_brought(Known::Event(at(6, 60)), None);
    assert!(known.has_found_one());
    assert_eq!(known.found(), None);
    known.is_found(Known::Event(at(7, 70)), None);
    assert!(known.has_found_one());
    assert_eq!(known.found(), Some(at(7, 70)));
    let events: Vec<_> = known.events().collect();
    // The hub's own read knows of the one that the hub has named.
    assert_eq!(events, [at(9, 90), at(7, 70), at(6, 60)]);
}

/// Of several that switches have brought, or that the hub has only named, the lowest stays.
#[test]
fn the_lower_one_stays() {
    for (first, second, stays) in [(6, 8, 6), (8, 6, 6)] {
        let mut brought = KnownEvents::default();
        brought.is_brought(Known::Number(first), Some(first));
        brought.is_brought(Known::Number(second), Some(second));
        assert_eq!(
            brought.meets(at(9, 0)),
            Err((Known::Number(stays), Some(stays)))
        );
        let mut named = KnownEvents::<()>::default();
        named.is_named(at(first, 0));
        named.is_named(at(second, 0));
        assert_eq!(
            named.meets(at(9, 0)),
            Err((Known::Event(at(stays, 0)), None))
        );
    }
}

/// Of those that switches have brought, the lowest and the highest stay, each with its own error. Until the files have come to both, no check is made.
#[test]
fn of_the_brought_ones_two_stay() {
    let missing = |number| Err((Known::Number(number), Some(number)));
    for numbers in [[6, 8, 9], [9, 8, 6], [8, 9, 6]] {
        let brought = || {
            let mut known = KnownEvents::default();
            for number in numbers {
                known.is_brought(Known::Number(number), Some(number));
            }
            known
        };
        let mut known = brought();
        assert_eq!(known.meets(at(7, 0)), missing(6), "{numbers:?}");
        assert!(known.has_found_one());
        assert_eq!(known.meets(at(10, 0)), missing(9), "{numbers:?}");
        assert!(!known.has_found_one() && !known.has_any());

        // The highest stays also if others come once the lowest is over.
        let mut known = brought();
        assert_eq!(known.meets(at(6, 0)), Ok(()));
        for number in [12, 14] {
            known.is_brought(Known::Number(number), Some(number));
        }
        assert_eq!(known.meets(at(11, 0)), missing(9), "{numbers:?}");
        assert_eq!(known.meets(at(15, 0)), missing(14), "{numbers:?}");

        let mut known = brought();
        known.are_covered(false);
        assert_eq!(known.meets(at(10, 0)), Ok(()));
    }
    // The hub's read may not go past either.
    let mut known = KnownEvents::<()>::default();
    known.is_brought(Known::Event(at(9, 90)), None);
    known.is_brought(Known::Event(at(6, 60)), None);
    // Of two under one number, the first stays.
    known.is_brought(Known::Event(at(6, 61)), None);
    assert_eq!(known.events().collect::<Vec<_>>(), [at(6, 60), at(9, 90)]);
    // It doesn't take the other place either, if that is empty. Or the stream couldn't go past the first one.
    let mut known = KnownEvents::<()>::default();
    known.is_brought(Known::Event(at(6, 60)), None);
    known.is_brought(Known::Event(at(6, 61)), None);
    assert_eq!(known.meets(at(6, 60)), Ok(()));
    assert!(!known.has_any());
}

/// A gap item for a lost place covers all of the hub's own events, and the one from the start only if it says so.
#[test]
fn an_item_can_cover_them() {
    for (with_the_first, expected) in [
        (true, Ok(())),
        (false, Err((Known::Event(at(9, 90)), Some("start")))),
    ] {
        let mut known = one_in_each_place();
        known.named_ones_are_the_hubs();
        known.are_covered(with_the_first);
        assert_eq!(known.meets(at(10, 100)), expected);
    }
}

/// Of those that the hub has only named, the lowest and the highest stay. An item covers both up to the next event alone, and the hub's own read needs neither.
#[test]
fn of_the_named_ones_two_stay() {
    let named = |numbers: [i64; 3]| {
        let mut known = KnownEvents::<()>::default();
        for number in numbers {
            known.is_named(at(number, 0));
        }
        known
    };
    let missing = |number| Err((Known::Event(at(number, 0)), None));
    for numbers in [[6, 8, 9], [9, 8, 6], [8, 9, 6]] {
        let mut known = named(numbers);
        assert_eq!(known.meets(at(7, 0)), missing(6), "{numbers:?}");
        // Nothing tells of the one between them.
        assert_eq!(known.meets(at(10, 0)), missing(9), "{numbers:?}");
        assert!(!known.has_any());

        let mut known = named(numbers);
        known.named_ones_are_covered();
        assert_eq!(known.meets(at(7, 0)), Ok(()));
        assert_eq!(known.meets(at(10, 0)), missing(9), "{numbers:?}");

        let mut known = named(numbers);
        known.named_ones_are_the_hubs();
        assert!(!known.has_any());
    }
}

#[test]
fn a_hub_with_another_history_is_forgotten() {
    let mut known = one_in_each_place();
    known.are_forgotten();
    assert!(!known.has_any());
    assert_eq!(known.meets(at(10, 100)), Ok(()));
}
