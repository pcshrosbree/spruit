//! The events that a read knows of and hasn't given.

use super::join_tests::at;
use crate::partition::known_events::{KnownEvent, KnownEvents, LowestAndHighest, Passed};

const NONE: Passed = Passed {
    lower: false,
    another: false,
};
const LOWER: Passed = Passed {
    lower: true,
    ..NONE
};
const ANOTHER: Passed = Passed {
    another: true,
    ..NONE
};

fn one_in_each_place() -> KnownEvents {
    let mut known = KnownEvents::default();
    known.is_from_the_start(KnownEvent::Event(at(9, 90)));
    known.is_found(KnownEvent::Number(7));
    known.is_brought(KnownEvent::Number(6));
    known.is_named(KnownEvent::Event(at(8, 80)));
    known
}

/// Each of them is told of once.
#[test]
fn the_stream_leaves_behind_what_has_a_lower_number() {
    for (next, expected) in [(5, NONE), (7, LOWER), (10, LOWER)] {
        assert_eq!(one_in_each_place().passes(at(next, 0)), expected, "{next}");
    }
    let mut known = one_in_each_place();
    for number in [6, 7] {
        assert_eq!(known.passes(at(number, 0)), NONE);
    }
    assert!(!known.has_found_one());
    assert_eq!(known.passes(at(9, 90)), LOWER);
    assert!(!known.has_any());
    assert_eq!(known.passes(at(10, 100)), NONE);
}

/// In each place by itself. Another event under the number of a known one isn't that one, unless its time isn't known.
#[test]
fn an_event_has_come_if_its_number_and_its_time_have() {
    let places: [fn(&mut KnownEvents, KnownEvent); 4] = [
        KnownEvents::is_from_the_start,
        KnownEvents::is_found,
        KnownEvents::is_brought,
        KnownEvents::is_named,
    ];
    for goes_in in places {
        for (event, next, expected) in [
            (KnownEvent::Event(at(5, 50)), at(4, 50), NONE),
            (KnownEvent::Event(at(5, 50)), at(5, 50), NONE),
            (KnownEvent::Event(at(5, 50)), at(5, 51), ANOTHER),
            (KnownEvent::Event(at(5, 50)), at(6, 60), LOWER),
            (KnownEvent::Number(5), at(5, 51), NONE),
            (KnownEvent::Number(5), at(6, 60), LOWER),
        ] {
            let mut known = KnownEvents::default();
            goes_in(&mut known, event);
            assert_eq!(known.has_one_before(next.sequence_number), expected.lower);
            assert_eq!(known.passes(next), expected, "{event:?}, {next:?}");
            assert_eq!(known.has_any(), next.sequence_number == 4);
        }
    }
}

/// In each place by itself: what the stream is behind is told of by nobody, and what is still to come stays.
#[test]
fn what_an_item_covers_is_forgotten_in_each_place() {
    let places: [fn(&mut KnownEvents, KnownEvent); 4] = [
        KnownEvents::is_from_the_start,
        KnownEvents::is_found,
        KnownEvents::is_brought,
        KnownEvents::is_named,
    ];
    for goes_in in places {
        let mut known = KnownEvents::default();
        goes_in(&mut known, KnownEvent::Number(5));
        known.goes_on_behind(4);
        assert!(known.has_any());
        known.goes_on_behind(5);
        assert!(!known.has_any());
        assert_eq!(known.passes(at(6, 60)), NONE);
    }
}

/// One item tells of both, so the read has to know of both.
#[test]
fn a_lower_one_and_another_one_can_be_passed_at_once() {
    let mut known = one_in_each_place();
    let both = Passed {
        lower: true,
        another: true,
    };
    assert_eq!(known.passes(at(9, 91)), both);
}

/// Only an event that the hub has given in place of the last one holds back the next check.
#[test]
fn a_named_event_holds_back_no_check() {
    let mut known = KnownEvents::default();
    known.is_from_the_start(KnownEvent::Event(at(9, 90)));
    known.is_named(KnownEvent::Event(at(8, 80)));
    assert!(known.has_any() && !known.has_found_one());
    // At a switch, the hub was opened at the last event too, and gave a later one.
    let mut brought = known;
    brought.is_brought(KnownEvent::Event(at(6, 60)));
    assert!(brought.has_found_one());
    known.is_found(KnownEvent::Event(at(7, 70)));
    assert!(known.has_found_one());
}

/// Of those that switches have brought, and of those that the hub has only named, the lowest and the highest stay, whatever their order.
#[test]
fn of_several_the_lowest_and_the_highest_stay() {
    let places: [fn(&mut KnownEvents, KnownEvent); 2] =
        [KnownEvents::is_brought, KnownEvents::is_named];
    for goes_in in places {
        for numbers in [[6, 8, 9], [9, 8, 6], [8, 9, 6], [8, 6, 9]] {
            let with_all = || {
                let mut known = KnownEvents::default();
                for number in numbers {
                    goes_in(&mut known, KnownEvent::Number(number));
                }
                known
            };
            let mut known = with_all();
            assert_eq!(known.passes(at(7, 0)), LOWER, "{numbers:?}");
            // Nothing tells of the one between them.
            assert_eq!(known.passes(at(8, 0)), NONE, "{numbers:?}");
            assert_eq!(known.passes(at(10, 0)), LOWER, "{numbers:?}");
            assert!(!known.has_any());

            // One step can leave both behind, and nothing tells of them again.
            let mut known = with_all();
            assert_eq!(known.passes(at(10, 0)), LOWER, "{numbers:?}");
            assert_eq!(known.passes(at(11, 0)), NONE, "{numbers:?}");

            // The highest stays also if others come once the lowest is over.
            let mut known = with_all();
            assert_eq!(known.passes(at(6, 0)), NONE);
            for number in [12, 14] {
                goes_in(&mut known, KnownEvent::Number(number));
            }
            assert_eq!(known.passes(at(11, 0)), LOWER, "{numbers:?}");
            assert_eq!(known.passes(at(15, 0)), LOWER, "{numbers:?}");
        }
    }
}

/// Or the stream couldn't come to the first one without a word.
#[test]
fn of_two_under_one_number_the_first_stays() {
    for others in [&[][..], &[9], &[3]] {
        let mut named = LowestAndHighest::default();
        for number in others {
            named.adds(KnownEvent::Number(*number));
        }
        named.adds(KnownEvent::Event(at(6, 60)));
        named.adds(KnownEvent::Event(at(6, 61)));
        assert!(!named.has_another_than(at(6, 60)), "{others:?}");
        assert!(named.has_another_than(at(6, 61)), "{others:?}");
        assert_eq!(named.events().count(), others.len() + 1);
    }
}

#[test]
fn what_is_behind_the_stream_makes_room() {
    let mut named = LowestAndHighest::default();
    for number in [6, 9] {
        named.adds(KnownEvent::Number(number));
    }
    named.goes_on_behind(5);
    assert_eq!(named.events().count(), 2);
    named.goes_on_behind(6);
    named.adds(KnownEvent::Number(12));
    let numbers: Vec<_> = named.events().map(KnownEvent::number).collect();
    assert_eq!(numbers, [9, 12]);
    named.goes_on_behind(12);
    assert_eq!(named, LowestAndHighest::default());
}

/// Whichever way the read has come to know of it.
#[test]
fn the_highest_number_is_that_of_any_known_event() {
    assert_eq!(KnownEvents::default().highest(), None);
    let ways = [
        KnownEvents::is_from_the_start,
        KnownEvents::is_found,
        KnownEvents::is_brought,
        KnownEvents::is_named,
    ];
    for highest in ways {
        let mut known = KnownEvents::default();
        for other in ways {
            other(&mut known, KnownEvent::Number(5));
        }
        assert_eq!(known.highest(), Some(5));
        highest(&mut known, KnownEvent::Number(9));
        assert_eq!(known.highest(), Some(9));
    }
}
