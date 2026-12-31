//! What the shared lists can't show.

use std::collections::BTreeMap;

use super::super::{Answer, not_checked, other_cloud_event};
use super::{
    Dropped, EVENTS, EventCheck, Finding, KeyedHash, Parts, check_with_room_for, give, list, name,
    plain, shared_key, used_twice,
};
use crate::check::repeats::delivered_events::Delivery;

/// Nobody says whether a value was dropped, so the event could be another one.
#[test]
fn an_event_of_which_nobody_says_whether_a_value_was_dropped_is_not_compared() {
    let mut check = check_with_room_for(4);
    let (event, parts) = (plain(1, 1, 0), Parts::default());
    for not_compared in [0, 1] {
        let (checked, _) = give(&mut check, &event, &parts, Dropped::SomethingOrUnknown);
        assert!(checked.is_delivered);
        assert_eq!(check.counts().not_compared, not_compared);
        assert!(check.delivered().in_order().is_empty());
    }
}

/// Gives the list of a real check so many events that it has not had, all with the run 1 and the number 1.
fn give_others(check: &mut EventCheck, contents: std::ops::Range<u32>) {
    let event = plain(1, 1, 0).event();
    let mut findings = Vec::new();
    for content in contents {
        let checked = Parts::numbered(content).with(false, Dropped::Nothing, |content| {
            check.take(&event.envelope(), content, &mut findings)
        });
        assert!(checked.is_delivered);
    }
}

/// A check as a program gets it, and so with the real length.
#[test]
fn a_repeat_is_left_out_until_16384_others_were_delivered() {
    let events = u32::from(EVENTS);
    for (others, is_delivered) in [(events - 1, false), (events, true)] {
        let mut check = EventCheck::new().unwrap();
        give_others(&mut check, 0..1);
        give_others(&mut check, 1..1 + others);
        let first = Parts::numbered(0);
        let (checked, _) = give(&mut check, &plain(1, 1, 0), &first, Dropped::Nothing);
        assert_eq!(checked.is_delivered, is_delivered, "{others}");
    }
}

/// No test may ask for more than the page allows. Even a list for one event has a table with a vacant place, at which a search ends.
#[test]
fn the_list_keeps_one_event_at_least_and_16384_at_most() {
    for (limit, kept) in [(0, 1), (u16::MAX, usize::from(EVENTS))] {
        let mut list = list(limit);
        for content in 0..u32::from(EVENTS) + 1 {
            Parts::numbered(content).with(false, Dropped::Nothing, |content| {
                list.take(name(1), 1, content)
            });
        }
        assert_eq!(list.in_order().len(), kept);
        assert_eq!(list.storage()[2].1, 2 * kept);
    }
}

/// The entry that goes out for an event is still in the list when the event is looked up.
#[test]
fn the_entry_that_goes_out_can_be_the_other_one_with_the_number() {
    let mut check = check_with_room_for(1);
    let event = plain(1, 1, 0);
    give(&mut check, &event, &Parts::numbered(0), Dropped::Nothing);
    let (_, findings) = give(&mut check, &event, &Parts::numbered(1), Dropped::Nothing);
    assert_eq!(findings, [used_twice(1, 1)]);
}

/// The oldest of three with one number goes out, and the others still count.
#[test]
fn a_number_stays_known_until_its_newest_event_goes_out() {
    let mut list = list(3);
    let mut take = |number, content| {
        Parts::numbered(content).with(false, Dropped::Nothing, |content| {
            list.take(name(1), number, content)
        })
    };
    assert_eq!(take(1, 0), Delivery::FirstOfNumber);
    assert_eq!(take(1, 1), Delivery::NumberUsedTwice);
    assert_eq!(take(2, 0), Delivery::FirstOfNumber);
    assert_eq!(take(3, 0), Delivery::FirstOfNumber);
    // Of number 1, the second event is left.
    assert_eq!(take(1, 2), Delivery::NumberUsedTwice);
    assert_eq!(take(4, 0), Delivery::FirstOfNumber);
    assert_eq!(take(5, 0), Delivery::FirstOfNumber);
    assert_eq!(take(6, 0), Delivery::FirstOfNumber);
    assert_eq!(take(1, 0), Delivery::FirstOfNumber);
}

/// The first two events whose places are looked for from one home, though their runs or numbers differ. Such a pair isn't rare: homes have
/// 16 bits.
fn two_with_one_home(events: impl Iterator<Item = (i64, i64)>) -> [(i64, i64); 2] {
    let hash = KeyedHash::draw(shared_key).unwrap();
    let mut homes = BTreeMap::new();
    for event in events {
        let home = hash.home_of_number(name(event.0).to_bytes(), event.1);
        if let Some(other) = homes.insert(home, event) {
            return [other, event];
        }
    }
    panic!("each has a home of its own");
}

#[test]
fn another_run_or_number_with_the_same_home_is_not_the_same_number() {
    let other_runs = two_with_one_home((1..10_000).map(|run| (run, 1)));
    let other_numbers = two_with_one_home((1..10_000).map(|number| (1, number)));
    for events in [other_runs, other_numbers] {
        let mut list = list(4);
        for (run, number) in events {
            let delivery = Parts::default().with(false, Dropped::Nothing, |content| {
                list.take(name(run), number, content)
            });
            assert_eq!(delivery, Delivery::FirstOfNumber, "{events:?}");
        }
    }
}

/// A match takes an event away, so it doesn't rest on the hash alone (CHECK-15).
#[test]
fn an_event_with_the_hash_of_another_run_or_number_is_delivered() {
    const HASH: [u8; 16] = [7; 16];
    let mut list = list(4);
    for (run, number) in [(1, 1), (2, 1), (1, 2)] {
        let delivery = list.take_with_hash(name(run), number, HASH);
        assert_eq!(delivery, Delivery::FirstOfNumber, "{run} {number}");
    }
    let again = list.take_with_hash(name(1), 1, HASH);
    assert_eq!(again, Delivery::Repeat);
}

/// The findings of an earlier event are gone, also when the next one is left out or has no number.
#[test]
fn the_findings_are_those_of_the_latest_event() {
    let mut check = check_with_room_for(4);
    let mut findings = Vec::new();
    let mut take = |event: &super::super::Event, content| {
        Parts::numbered(content).with(false, Dropped::Nothing, |content| {
            let checked = check.take(&event.envelope(), content, &mut findings);
            (checked, findings.clone())
        })
    };
    let event = plain(1, 3, 0).event();
    let (first, found) = take(&event, 0);
    assert_eq!(
        (first.answer, first.is_delivered),
        (Some(Answer::New), true)
    );
    assert_eq!(found, [not_checked(1, 1, 2)]);
    let (repeat, found) = take(&event, 0);
    assert_eq!(repeat.answer, Some(Answer::CameBefore));
    assert!(!repeat.is_delivered);
    assert_eq!(found, []);
    let (_, found) = take(&event, 1);
    assert_eq!(
        found,
        [Finding::NumberUsedTwice {
            run: name(1),
            number: 3
        }]
    );
    let (other, found) = take(&other_cloud_event(), 1);
    assert_eq!((other.answer, other.is_delivered), (None, true));
    assert_eq!(found, []);
}
