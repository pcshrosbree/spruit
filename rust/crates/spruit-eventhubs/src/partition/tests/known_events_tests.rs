//! The events that a read knows of and hasn't given.

use super::join_tests::at;
use crate::partition::known_events::{
    KnownEvent, KnownEvents, LowestAndHighest, Passed, PassedOver,
};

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
    assert!(!known.has_one_of_the_hub());
    assert_eq!(known.passes(at(10, 100)), NONE);
}

/// In each place by itself. Another event under the number of a known one isn't that one, unless its time isn't known.
#[test]
fn an_event_has_come_if_its_number_and_its_time_have() {
    let places: [fn(&mut KnownEvents, KnownEvent); 5] = [
        KnownEvents::is_from_the_start,
        |known, event| known.are_passed_over(in_the_hub(event)),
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
            assert_eq!(known.has_one_of_the_hub(), next.sequence_number == 4);
        }
    }
}

/// In each place by itself: what the stream is behind is told of by nobody, and what is still to come stays.
#[test]
fn what_an_item_covers_is_forgotten_in_each_place() {
    let places: [fn(&mut KnownEvents, KnownEvent); 5] = [
        KnownEvents::is_from_the_start,
        |known, event| known.are_passed_over(in_the_hub(event)),
        KnownEvents::is_found,
        KnownEvents::is_brought,
        KnownEvents::is_named,
    ];
    for goes_in in places {
        let mut known = KnownEvents::default();
        goes_in(&mut known, KnownEvent::Number(5));
        known.goes_on_behind(4);
        assert!(known.has_one_of_the_hub());
        known.goes_on_behind(5);
        assert!(!known.has_one_of_the_hub());
        assert_eq!(known.passes(at(6, 60)), NONE);
    }
}

fn in_the_hub(event: KnownEvent) -> PassedOver {
    PassedOver {
        in_the_hub: Some(event),
        in_the_files: None,
    }
}

fn in_the_files(event: KnownEvent) -> PassedOver {
    PassedOver {
        in_the_hub: None,
        in_the_files: Some(event),
    }
}

/// The files have shown 5, and the hub 6. Each counts by itself, but that of the hub goes if the hub disagrees.
#[test]
fn of_the_events_that_were_passed_over_each_source_has_its_own() {
    let both = PassedOver {
        in_the_hub: Some(KnownEvent::Event(at(6, 60))),
        in_the_files: Some(KnownEvent::Event(at(5, 50))),
    };
    for (disagrees, next, expected, later) in [
        (false, at(5, 50), NONE, LOWER),
        (false, at(5, 51), ANOTHER, LOWER),
        (false, at(6, 60), LOWER, NONE),
        (false, at(7, 70), LOWER, NONE),
        (true, at(6, 60), LOWER, NONE),
        (true, at(5, 50), NONE, NONE),
    ] {
        let mut known = KnownEvents::default();
        known.are_passed_over(both);
        if disagrees {
            known.forgets_the_hub();
        }
        assert_eq!(known.has_one_before(next.sequence_number), expected.lower);
        assert_eq!(known.passes(next), expected, "{disagrees}, {next:?}");
        assert_eq!(known.passes(at(8, 80)), later, "{disagrees}, {next:?}");
    }
}

/// The highest number is the sign that the hub has been ahead. So an event of the files doesn't count there.
#[test]
fn the_highest_number_is_one_of_the_hubs() {
    let [five, six] = [(5, 50), (6, 60)].map(|(number, time)| KnownEvent::Event(at(number, time)));
    for (of_the_hub, of_the_files, highest) in [
        (Some(five), Some(six), Some(5)),
        (None, Some(six), None),
        (Some(six), Some(five), Some(6)),
    ] {
        let mut known = KnownEvents::default();
        known.are_passed_over(PassedOver {
            in_the_hub: of_the_hub,
            in_the_files: of_the_files,
        });
        assert_eq!(known.highest(), highest);
    }
}

/// It is due like any other. But it is no sign that the hub is ahead, and the hub's disagreement says nothing of it.
#[test]
fn an_event_that_the_files_have_shown_says_nothing_of_the_hub() {
    let event = KnownEvent::Event(at(5, 50));
    for (events, is_the_hubs) in [(in_the_hub(event), true), (in_the_files(event), false)] {
        let mut known = KnownEvents::default();
        known.are_passed_over(events);
        known.is_named(KnownEvent::Event(at(4, 40)));
        assert!(known.has_one_of_the_hub());
        known.goes_on_behind(4);
        assert_eq!(known.has_one_of_the_hub(), is_the_hubs);
        assert!(known.has_one_before(6));
        known.forgets_the_hub();
        let expected = if is_the_hubs { NONE } else { LOWER };
        assert_eq!(known.passes(at(6, 60)), expected);
    }
    let both = PassedOver {
        in_the_hub: Some(KnownEvent::Event(at(6, 60))),
        ..in_the_files(event)
    };
    for (events, number) in [(in_the_hub(event), 5), (in_the_files(event), 5), (both, 6)] {
        let mut known = KnownEvents::default();
        known.are_passed_over(events);
        known.goes_on_behind(number);
        assert!(!known.has_one_of_the_hub() && !known.has_one_before(7));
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
    assert!(known.has_one_of_the_hub() && !known.has_found_one());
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
            assert!(!known.has_one_of_the_hub());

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

/// Several looks of a live read into the files can each show one, and so can several looks at the hub. If one pushed another out, the stream would go past that without a word.
#[test]
fn of_several_events_that_looks_have_shown_the_lowest_and_the_highest_stay() {
    for goes_in in [KnownEvents::is_in_the_files, KnownEvents::is_found] {
        for events in [[5, 7, 8], [8, 7, 5], [7, 5, 8]] {
            let mut known = KnownEvents::default();
            for number in events {
                goes_in(&mut known, KnownEvent::Number(number));
            }
            assert_eq!(known.passes(at(6, 60)), LOWER, "{events:?}");
            assert_eq!(known.passes(at(9, 90)), LOWER, "{events:?}");
            assert_eq!(known.passes(at(10, 100)), NONE, "{events:?}");
        }
    }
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
