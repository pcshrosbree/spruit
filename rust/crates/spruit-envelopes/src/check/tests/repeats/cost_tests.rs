//! What an event costs (CHECK-15), counted in places looked at and in memory, and not by a clock.
//!
//! The storage tests see where the list's memory stands and how much there is. An allocation that is freed on the way isn't seen here. The two
//! crates that make the hash can't take memory from the heap, since they are built without their feature `alloc`.

use super::{DeliveredEvents, Dropped, EVENTS, OwnedValue, Parts, list, name};
use crate::check::repeats::delivered_events::Delivery;

/// What a full list takes: 40 bytes for each entry, and 4 for each of the 32,768 places in the two tables.
const BYTES_OF_A_FULL_LIST: usize = 640 * 1024 + 2 * 128 * 1024;

/// Far more places than an honest event needs, and far fewer than there are.
const STEPS_OF_AN_EVENT: u64 = 200;

fn take(list: &mut DeliveredEvents, number: i64, content: u32) -> Delivery {
    Parts::numbered(content).with(false, Dropped::Nothing, |content| {
        list.take(name(1), number, content)
    })
}

/// Gives events and returns the most places that one of them needed, and how many all of them did.
fn steps(
    list: &mut DeliveredEvents,
    events: impl Iterator<Item = (i64, u32)>,
    delivery: Delivery,
) -> (u64, u64) {
    let (mut most, begin) = (0, list.steps());
    for (number, content) in events {
        let before = list.steps();
        assert_eq!(take(list, number, content), delivery);
        most = most.max(list.steps() - before);
    }
    (most, list.steps() - begin)
}

/// Different events with one run and number fill the list. From then on the places are counted: for as many events of the same kind, for
/// repeats of the latest ones, and for events with numbers of their own. The key is fixed, so the counts are the same each time.
#[test]
fn thousands_of_events_with_one_number_make_no_search_long() {
    let mut list = list(EVENTS);
    let events = u32::from(EVENTS);
    for content in 0..events {
        take(&mut list, 1, content);
    }
    let same_number = (events..2 * events).map(|content| (1, content));
    let repeats = (events..2 * events).map(|content| (1, content));
    let new_numbers = (2..i64::from(events)).map(|number| (number, 0));
    let found = [
        steps(&mut list, same_number, Delivery::NumberUsedTwice),
        steps(&mut list, repeats, Delivery::Repeat),
        steps(&mut list, new_numbers, Delivery::FirstOfNumber),
    ];
    for (most, all) in found {
        assert!(most <= STEPS_OF_AN_EVENT, "{found:?}");
        assert!(all <= 20 * u64::from(events), "{found:?}");
    }
}

/// A new list takes nothing, and a short one doesn't pay for a long one.
#[test]
fn it_grows_with_the_events() {
    let mut list = list(EVENTS);
    assert_eq!(list.storage().map(|(_, room)| room), [0; 4]);
    let mut rooms = Vec::new();
    for content in 0..2 * u32::from(EVENTS) {
        take(&mut list, 1, content);
        let [_, entries, by_hash, by_number] = list.storage().map(|(_, room)| room);
        rooms.push(entries);
        assert_eq!([by_hash, by_number], [2 * entries; 2]);
    }
    rooms.dedup();
    let doubled: Vec<_> = (4..=14).map(|power| 1_usize << power).collect();
    assert_eq!(rooms, doubled);
}

#[test]
fn a_full_list_takes_896_kib() {
    let mut list = list(EVENTS);
    for content in 0..u32::from(EVENTS) {
        take(&mut list, 1, content);
    }
    let [_, entries, by_hash, by_number] = list.storage().map(|(_, room)| room);
    let sizes = entries * DeliveredEvents::BYTES_OF_AN_ENTRY
        + (by_hash + by_number) * DeliveredEvents::BYTES_OF_A_PLACE;
    assert_eq!(DeliveredEvents::BYTES_OF_AN_ENTRY, 40);
    assert_eq!(sizes, BYTES_OF_A_FULL_LIST);
}

/// Neither repeats nor new events, for each of which another one goes out, need more, once the list is full and has seen the most names.
#[test]
fn a_full_list_takes_no_more_memory() {
    const NAMES: u32 = 5;
    let mut list = list(64);
    let mut take = |event: u32| {
        let mut parts = Parts::numbered(event);
        for name in 0..event % (NAMES + 1) {
            let name = format!("n{name}");
            parts.properties.insert(name, OwnedValue::Null);
        }
        let number = i64::from(event % 7) + 1;
        let delivery = parts.with(true, Dropped::Nothing, |content| {
            list.take(name(1), number, content)
        });
        (delivery, list.storage())
    };
    let mut storage = None;
    for event in 0..64 {
        storage = Some(take(event).1);
    }
    // The room for the order of the names is a part of what stays.
    assert!(storage.unwrap()[0].1 >= NAMES as usize);
    for event in 64..1_000 {
        let (delivery, now) = take(event);
        assert_ne!(delivery, Delivery::Repeat);
        assert_eq!(Some(now), storage);
        let (delivery, now) = take(event - 10);
        assert_eq!(delivery, Delivery::Repeat);
        assert_eq!(Some(now), storage);
    }
}
