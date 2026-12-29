//! The values of an event. The shared cases in `testdata/stream/` have a case for each rule. The tests here are for what a
//! case cannot show: the batch's memory, very many keys, and values that no Capture file can hold.

mod find_property;
mod recorded_pairs;
mod shared_cases;

use super::batch::{EventBatch, ReadState, sort_by_key};
use super::error::{EventError, EventFault, ResolveError};
use super::position::EventPosition;
use super::{DroppedKey, DroppedPlace, time};
use crate::capture::PropertyValue;
use crate::capture::batch::{Batch, BatchError};

const NO_LIMIT: usize = usize::MAX;
const TIME: PropertyValue<'_> = PropertyValue::Long(1_797_546_074_123);

type Entry<'a> = (&'a str, PropertyValue<'a>);

/// Adds an event with these entries, and with a time if `timed`.
fn add(
    batch: &mut Batch,
    sequence_number: i64,
    timed: bool,
    system: &[Entry<'_>],
    own: &[Entry<'_>],
) {
    let mut event = batch.start_event(sequence_number, "100", "").unwrap();
    if timed {
        event.system_property("x-opt-enqueued-time", TIME).unwrap();
    }
    for (key, value) in system {
        event.system_property(key, *value).unwrap();
    }
    for (key, value) in own {
        event.property(key, *value).unwrap();
    }
    event.end(None).unwrap();
}

#[test]
fn events_before_the_one_at_fault_have_their_own_values_only() {
    let one = [("kept", PropertyValue::Long(1))];
    let twice = [
        ("lost", PropertyValue::Long(1)),
        ("lost", PropertyValue::Long(2)),
    ];
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 5, true, &one, &one);
    add(batch.stored_mut(), 6, false, &twice, &twice);
    add(batch.stored_mut(), 7, true, &[], &[]);

    let error = batch.resolve(&mut ReadState::default());

    let expected = EventError {
        fault: EventFault::EnqueuedTimeUnusable,
        place: 1,
        sequence_number: 6,
        enqueued_time: None,
    };
    assert_eq!(error, Err(ResolveError::Event(expected)));
    let events: Vec<_> = batch.events().collect();
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].sequence_number(), 5);
    assert_eq!(events[0].annotations().iter().collect::<Vec<_>>(), one);
    assert_eq!(events[0].properties().iter().collect::<Vec<_>>(), one);
    assert_eq!(events[0].dropped().count(), 0);
}

/// The numbers of the events that come out of these blocks, each given as the numbers that it stores.
fn numbers_of(blocks: &[&[i64]]) -> Vec<i64> {
    let (mut batch, mut read) = (EventBatch::new(), ReadState::default());
    let mut numbers = Vec::new();
    for block in blocks {
        batch.stored_mut().clear(NO_LIMIT);
        for number in *block {
            add(batch.stored_mut(), *number, true, &[], &[]);
        }
        batch.resolve(&mut read).unwrap();
        numbers.extend(batch.events().map(|event| event.sequence_number()));
    }
    numbers
}

/// The hub leaves holes, so a number only has to be greater than the one before.
#[test]
fn a_hole_in_the_numbers_of_a_block_is_no_fault() {
    assert_eq!(numbers_of(&[&[5, 9, 10]]), [5, 9, 10]);
}

#[test]
fn a_hole_in_the_numbers_between_two_blocks_is_no_fault() {
    assert_eq!(numbers_of(&[&[5, 6], &[9, 10]]), [5, 6, 9, 10]);
}

#[test]
fn a_batch_filled_again_has_nothing_of_before() {
    let twice = [
        ("lost", PropertyValue::Long(1)),
        ("lost", PropertyValue::Long(2)),
    ];
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 1, true, &twice, &twice);
    batch.resolve(&mut ReadState::default()).unwrap();
    assert_eq!(batch.events().next().unwrap().dropped().count(), 2);

    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 2, true, &[], &[]);
    assert_eq!(batch.events().count(), 0, "not resolved yet");
    batch.resolve(&mut ReadState::default()).unwrap();

    let event = batch.events().next().unwrap();
    assert_eq!(event.sequence_number(), 2);
    assert_eq!(event.dropped().count(), 0);
}

/// A row that stayed would not show in an event, but the batch would grow with each filling.
#[test]
fn a_batch_filled_again_uses_the_memory_it_has() {
    let entries = [
        ("kept", PropertyValue::Long(1)),
        ("lost", PropertyValue::Long(1)),
        ("lost", PropertyValue::Long(2)),
    ];
    let mut batch = EventBatch::new();
    let mut fill = |events: i64| {
        batch.stored_mut().clear(NO_LIMIT);
        for number in 0..events {
            add(batch.stored_mut(), number, true, &entries, &entries);
        }
        batch.resolve(&mut ReadState::default()).unwrap();
        (batch.row_counts(), batch.capacities())
    };
    let (rows, large) = fill(100);
    assert_eq!(rows, [100, 100, 100, 200]);
    for _ in 0..3 {
        assert_eq!(fill(1), ([1, 1, 1, 2], large));
    }
}

#[test]
fn an_event_does_not_reach_the_entries_of_the_next_one() {
    let one = [("key", PropertyValue::Long(1))];
    let mut batch = Batch::new();
    batch.clear(NO_LIMIT);
    add(&mut batch, 1, false, &one, &one);
    add(&mut batch, 2, false, &one, &one);

    let first = batch.events().next().unwrap();

    assert_eq!(first.system_property(0), Some(one[0]));
    assert_eq!(first.system_property(1), None);
    assert_eq!(first.property(0), Some(one[0]));
    assert_eq!(first.property(1), None);
}

#[test]
fn a_block_resolved_twice_shows_no_event_of_the_first_time() {
    let mut read = ReadState::default();
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 1, true, &[], &[]);
    batch.resolve(&mut read).unwrap();

    let error = batch.resolve(&mut read);

    let expected = EventError {
        fault: EventFault::SequenceNumberNotRising,
        place: 0,
        sequence_number: 1,
        enqueued_time: None,
    };
    assert_eq!(error, Err(ResolveError::Event(expected)));
    assert_eq!(batch.events().count(), 0);
}

/// No reader goes on after a fault. Here it shows that the state is still that of the last event that came out.
#[test]
fn an_event_at_fault_leaves_the_state_as_it_was() {
    let mut read = ReadState::default();
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    for (number, offset, time) in [(5, "1", 100), (6, "", 200)] {
        let mut event = batch.stored_mut().start_event(number, offset, "").unwrap();
        event
            .system_property("x-opt-enqueued-time", PropertyValue::Long(time))
            .unwrap();
        event.end(None).unwrap();
    }
    assert!(batch.resolve(&mut read).is_err());

    batch.stored_mut().clear(NO_LIMIT);
    let time = [("x-opt-enqueued-time", PropertyValue::Long(50))];
    add(batch.stored_mut(), 6, false, &time, &[]);
    batch.resolve(&mut read).unwrap();

    assert_eq!(
        batch
            .events()
            .next()
            .unwrap()
            .merge_time()
            .unix_milliseconds(),
        100
    );
}

/// Whoever begins anew says where the merge time stands. Nothing of the events before is left, and only the events at these places come out.
#[test]
fn a_state_that_begins_anew_has_only_the_merge_time_that_it_is_given() {
    let mut read = ReadState::default();
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    let time = [("x-opt-enqueued-time", PropertyValue::Long(50))];
    for number in [5, 6, 7] {
        add(batch.stored_mut(), number, false, &time, &[]);
    }
    batch.resolve(&mut read).unwrap();

    for merge_time in [Some(100), Some(20), None] {
        read.begin_anew(merge_time);
        assert_eq!((read.last(), read.last_sequence_number()), (None, None));
        batch.resolve_range(1..2, &mut read).unwrap();
        let events = batch.events();
        let came: Vec<_> = events
            .map(|event| {
                (
                    event.sequence_number(),
                    event.merge_time().unix_milliseconds(),
                )
            })
            .collect();
        let expected = merge_time.map_or(50, |time| time.max(50));
        assert_eq!(came, [(6, expected)]);
        assert_eq!(read.last_sequence_number(), Some(6));
    }
}

/// A fault does not make the state forget the last event that came out.
#[test]
fn a_number_from_before_a_fault_is_still_refused_after_it() {
    let mut read = ReadState::default();
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 5, true, &[], &[]);
    add(batch.stored_mut(), 6, false, &[], &[]);
    assert!(batch.resolve(&mut read).is_err());

    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 5, true, &[], &[]);
    let error = batch.resolve(&mut read);

    let expected = EventError {
        fault: EventFault::SequenceNumberNotRising,
        place: 0,
        sequence_number: 5,
        enqueued_time: None,
    };
    assert_eq!(error, Err(ResolveError::Event(expected)));
}

/// More entries than any memory holds, so the request fails at once.
#[test]
fn a_lack_of_memory_for_the_order_of_a_map_is_an_error() {
    let sorted = sort_by_key(&mut Vec::new(), usize::MAX, |_| None);
    assert_eq!(sorted, Err(BatchError::Allocation(usize::MAX)));
}

#[test]
fn the_first_number_of_a_file_can_be_any() {
    assert_eq!(numbers_of(&[&[i64::MIN, 0]]), [i64::MIN, 0]);
}

#[test]
fn a_repeated_system_property_is_found_with_another_between() {
    let entries = [
        ("x-opt-enqueued-time", TIME),
        ("between", PropertyValue::Long(2)),
        ("x-opt-enqueued-time", TIME),
    ];
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 1, false, &entries, &[]);

    let error = batch.resolve(&mut ReadState::default());

    let expected = EventError {
        fault: EventFault::EnqueuedTimeUnusable,
        place: 0,
        sequence_number: 1,
        enqueued_time: None,
    };
    assert_eq!(error, Err(ResolveError::Event(expected)));
}

#[test]
fn a_repeated_key_is_found_wherever_it_stands_among_many() {
    const MANY: usize = 16_384;
    let keys: Vec<String> = (0..MANY).map(|index| format!("key-{index}")).collect();
    let mut entries: Vec<Entry<'_>> = keys
        .iter()
        .map(|key| (key.as_str(), PropertyValue::Null))
        .collect();
    entries.push(entries[0]);
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 1, true, &[], &entries);

    batch.resolve(&mut ReadState::default()).unwrap();

    let event = batch.events().next().unwrap();
    let dropped: Vec<_> = event.dropped().filter_map(|dropped| dropped.key).collect();
    assert_eq!(dropped, ["key-0"]);
    assert_eq!(event.properties().len(), MANY - 1);
}

#[test]
fn a_time_that_exists_is_read() {
    for (text, milliseconds) in [
        ("1970-01-01T00:00:00.0000000Z", 0),
        ("1970-01-01T23:59:59.9990000Z", 86_399_999),
        ("2000-02-29T00:00:00.0000000Z", 951_782_400_000),
        ("1900-03-01T00:00:00.0000000Z", -2_203_891_200_000),
    ] {
        assert_eq!(time::parse(text), Some(milliseconds), "{text}");
    }
}

#[test]
fn a_time_that_does_not_exist_is_none() {
    for text in [
        "2026-00-20T10:00:00.0000000Z",
        "2026-13-20T10:00:00.0000000Z",
        "2026-12-00T10:00:00.0000000Z",
        "2026-12-20T10:60:00.0000000Z",
        "2026-12-20T10:00:60.0000000Z",
        "1900-02-29T00:00:00.0000000Z",
        // Among the milliseconds, where no check of a range would refuse it.
        "2026-12-20T10:00:00.12a0000Z",
        // The last four digits have to be zeros, each of them.
        "2026-12-20T10:00:00.1231000Z",
        "2026-12-20T10:00:00.1230100Z",
        "2026-12-20T10:00:00.1230010Z",
        "2026-12-20T10:00:00.1230001Z",
    ] {
        assert_eq!(time::parse(text), None, "{text}");
    }
}

#[test]
fn a_time_with_another_sign_in_any_place_is_none() {
    let text = "2026-12-20T10:00:00.1230000Z";
    assert!(time::parse(text).is_some());
    for (place, sign) in text.char_indices() {
        if !sign.is_ascii_digit() {
            let mut other = text.to_owned();
            other.replace_range(place..=place, "/");
            assert_eq!(time::parse(&other), None, "{other}");
        }
    }
}

/// No Capture file can hold one, since the union has no null there. The batch can.
#[test]
fn a_system_property_that_is_null_is_left_out_and_not_reported() {
    for key in ["annotation", "message-id", "x-opt-partition-key"] {
        let mut batch = EventBatch::new();
        batch.stored_mut().clear(NO_LIMIT);
        add(
            batch.stored_mut(),
            1,
            true,
            &[(key, PropertyValue::Null)],
            &[],
        );

        batch.resolve(&mut ReadState::default()).unwrap();

        let event = batch.events().next().unwrap();
        assert!(event.annotations().is_empty(), "{key}");
        assert_eq!(event.fields().message_id(), None, "{key}");
        assert_eq!(event.partition_key(), None, "{key}");
        assert_eq!(event.dropped().count(), 0, "{key}");
    }
}

/// Repeats are looked for before a null is left out (EVENT-15).
#[test]
fn a_system_property_that_is_null_twice_is_reported() {
    let twice = [
        ("subject", PropertyValue::Null),
        ("subject", PropertyValue::Null),
    ];
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    add(batch.stored_mut(), 1, true, &twice, &[]);

    batch.resolve(&mut ReadState::default()).unwrap();

    let event = batch.events().next().unwrap();
    let dropped: Vec<_> = event.dropped().collect();
    let subject = DroppedKey {
        place: DroppedPlace::Field,
        key: Some("subject"),
    };
    assert_eq!(dropped, [subject]);
    assert_eq!(event.fields().subject(), None);
}

/// What a search says of one event with these entries.
fn position_of(offset: &str, system: &[Entry<'_>]) -> Result<EventPosition, EventFault> {
    let mut batch = Batch::new();
    batch.clear(NO_LIMIT);
    let mut event = batch.start_event(1, offset, "").unwrap();
    for (key, value) in system {
        event.system_property(key, *value).unwrap();
    }
    event.end(None).unwrap();
    EventPosition::of(batch.events().next().unwrap())
}

/// The rules are those by which the event would come out.
#[test]
fn an_event_that_a_read_starts_after_needs_a_time_and_an_offset() {
    let key = "x-opt-enqueued-time";
    let timed = (key, TIME);

    let good = position_of("100", &[("other", PropertyValue::Null), timed]).unwrap();
    assert_eq!(good.sequence_number, 1);
    assert_eq!(good.enqueued_time.unix_milliseconds(), 1_797_546_074_123);
    assert_eq!(position_of("", &[timed]), Err(EventFault::OffsetUnusable));
    let without = Err(EventFault::EnqueuedTimeUnusable);
    assert_eq!(position_of("100", &[]), without);
    assert_eq!(position_of("100", &[timed, timed]), without);
    assert_eq!(position_of("100", &[(key, PropertyValue::Null)]), without);
    let too_late = PropertyValue::Long(i64::MAX);
    assert_eq!(position_of("100", &[(key, too_late)]), without);
}

#[test]
fn dropped_keys_can_be_compared_and_sorted() {
    let key = |place, key| DroppedKey { place, key };
    let mut keys = [
        key(DroppedPlace::Property, Some("a")),
        key(DroppedPlace::Field, Some("b")),
        key(DroppedPlace::Field, Some("a")),
        key(DroppedPlace::Field, None),
    ];
    keys.sort_unstable();
    // By the place, then by the key. One without a name comes before every other.
    let expected = [
        key(DroppedPlace::Field, None),
        key(DroppedPlace::Field, Some("a")),
        key(DroppedPlace::Field, Some("b")),
        key(DroppedPlace::Property, Some("a")),
    ];
    assert_eq!(keys, expected);
    assert_ne!(expected[1], expected[2], "the key counts");
    assert_ne!(expected[1], expected[3], "the place counts");
}
