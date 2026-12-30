//! The greatest number, what is refused, the source of a closing event, and memory.

use super::{Event, EventNumbering, SOURCE, add, add_from, close, details, now, send_one};
use crate::runs::{Called, Numbers};
use crate::sources::{Prepared, Sources};
use crate::{Added, EnvelopeDetails, Property, RefusalReason};

/// An object whose open run has confirmed this number. No test can send so many events.
fn confirmed_up_to(number: i64) -> (EventNumbering, String) {
    let mut numbering = EventNumbering::new("3");
    let run = send_one(&mut numbering, Ok(())).run;
    let numbers = Numbers::after(run, number.saturating_sub(1)).with_next();
    numbering.runs.note_called(numbers, Called::Batch);
    numbering.runs.note_confirmed(numbers);
    (numbering, run.to_string())
}

#[test]
fn the_greatest_number_is_used_and_no_other_follows() {
    let (mut numbering, run) = confirmed_up_to(i64::MAX - 2);
    let mut batch = numbering.begin_batch().unwrap();
    assert_eq!(add(&mut batch).place(), (i64::MAX - 1, i64::MAX - 2));
    assert_eq!(add(&mut batch).place(), (i64::MAX, i64::MAX - 2));
    let none_left = batch.add(&details(SOURCE), [], |_| panic!("called"));
    assert_eq!(none_left, Ok(Added::NoRoom));
    // A mistake is found all the same: it would stay in the next batch.
    let refused = batch.add(&EnvelopeDetails::default(), [], |_| panic!("called"));
    assert_eq!(refused.unwrap_err().reason, RefusalReason::Empty);
    assert!(now(batch.send(async || Ok::<(), String>(()))).is_ok());
    let next = send_one(&mut numbering, Ok(()));
    assert_eq!(next.place(), (1, 0));
    assert_eq!(next.ended.unwrap(), format!("all;{run},{0},{0}", i64::MAX));
}

#[test]
fn a_batch_with_the_greatest_number_can_be_not_known() {
    let (mut numbering, run) = confirmed_up_to(i64::MAX - 1);
    assert_eq!(send_one(&mut numbering, Err("no answer")).number, i64::MAX);
    let ended = send_one(&mut numbering, Ok(())).ended.unwrap();
    let before = i64::MAX - 1;
    assert_eq!(ended, format!("all;{run},{before},{0},{0}-{0}", i64::MAX));
}

#[test]
fn a_closing_event_can_have_the_greatest_number() {
    let (mut numbering, _) = confirmed_up_to(i64::MAX - 1);
    let closing = close(&mut numbering, Ok(())).unwrap();
    assert_eq!(closing.place(), (i64::MAX, i64::MAX - 1));
}

#[test]
fn a_closing_event_after_a_full_run_begins_a_new_one() {
    let (mut numbering, run) = confirmed_up_to(i64::MAX);
    let closing = close(&mut numbering, Ok(())).unwrap();
    assert_eq!(closing.place(), (1, 0));
    assert_eq!(
        closing.ended.unwrap(),
        format!("all;{run},{0},{0}", i64::MAX)
    );
}

/// The details and the program's own properties are both looked at, and the program's function isn't called.
#[test]
fn a_refused_event_uses_no_number() {
    let mut numbering = EventNumbering::new("3");
    let mut batch = numbering.begin_batch().unwrap();
    let property = [("cloudEvents:type", Property::NotText)];
    let refused = batch.add(&details(SOURCE), property, |_| panic!("called"));
    assert_eq!(refused.unwrap_err().name, "cloudEvents:type");
    let refused = batch.add(&details("a b"), [], |_| panic!("called"));
    assert_eq!(refused.unwrap_err().reason, RefusalReason::WrongFormat);
    assert_eq!(add(&mut batch).number, 1);
}

/// The first event of a run is the one that names earlier runs, and it can find no room more than once (COUNT-4).
#[test]
fn an_event_after_one_without_room_gets_the_same_fields() {
    let mut numbering = EventNumbering::new("3");
    let before = send_one(&mut numbering, Err("no answer")).run;
    let mut batch = numbering.begin_batch().unwrap();
    let mut offers = Vec::new();
    for _ in 0..2 {
        let added = batch.add(&details(SOURCE), [], |written| {
            offers.push(Event::new(None, written));
            false
        });
        assert_eq!(added, Ok(Added::NoRoom));
    }
    let event = add(&mut batch);
    assert_eq!(event.ended, Some(format!("all;{before},0,1,1-1")));
    assert_eq!(event.place(), (1, 0));
    for offer in offers {
        assert_eq!(offer.in_the_run(), event.in_the_run());
    }
}

/// The function that adds an event gets all that the program gave.
#[test]
fn the_event_has_the_programs_texts() {
    let mut numbering = EventNumbering::new("3");
    let mut batch = numbering.begin_batch().unwrap();
    let details = EnvelopeDetails {
        id: Some("an-id"),
        partition_key: Some("a key"),
        content_type: Some("text/plain"),
        attributes: &[("subject", "x")],
        ..details(SOURCE)
    };
    let added = batch.add(&details, [], |written| {
        let event = Event::new(details.content_type, written);
        assert_eq!(
            (event.event_type.as_str(), event.id.as_str()),
            (super::TYPE, "an-id")
        );
        assert_eq!(
            (event.source.as_str(), event.key.as_deref()),
            (SOURCE, Some("a key"))
        );
        written
            .iter()
            .any(|property| property == ("cloudEvents:subject", "x"))
    });
    assert_eq!(added, Ok(Added::InBatch));
}

/// The source that the closing event would have. It isn't sent, so the next look finds the same.
fn closing_source(numbering: &mut EventNumbering) -> String {
    let mut source = None;
    let ending = numbering.end_run(async |event| {
        source = Some(Event::closing(&event).source);
        Err("no answer")
    });
    assert!(now(ending).is_err());
    source.unwrap()
}

/// Neither an event that found no room, nor a batch that wasn't sent, counts for the source.
#[test]
fn the_closing_event_has_the_source_of_the_last_event_that_went_out() {
    let mut numbering = EventNumbering::new("3");
    let mut batch = numbering.begin_batch().unwrap();
    for source in ["a", "b", "b", "a", "c"] {
        add_from(&mut batch, source);
    }
    assert_eq!(batch.add(&details("d"), [], |_| false), Ok(Added::NoRoom));
    assert!(now(batch.send(async || Ok::<(), String>(()))).is_ok());
    let mut batch = numbering.begin_batch().unwrap();
    add_from(&mut batch, "e");
    drop(batch);
    assert_eq!(closing_source(&mut numbering), "c");
    // What is left over from the batch before is the same as this one's source, and then as the one before it.
    for source in ["e", "c", "c", "e"] {
        let mut batch = numbering.begin_batch().unwrap();
        add_from(&mut batch, "f");
        add_from(&mut batch, source);
        assert!(now(batch.send(async || Err("no answer"))).is_err());
        assert_eq!(closing_source(&mut numbering), source);
    }
}

#[test]
fn a_source_is_copied_only_if_it_differs_from_the_last_events() {
    let mut sources = Sources::default();
    let copied = ["a", "a", "b", "b", "a"].map(|source| {
        let prepared = sources.prepare(source);
        sources.note_added(prepared);
        prepared == Prepared::Copy
    });
    assert_eq!(copied, [true, false, true, false, true]);
}

/// The texts of the sources and the storage for names are what `add` can take from the heap. An allocation that is freed on the way isn't
/// seen here.
#[test]
fn memory_stops_growing() {
    let mut numbering = EventNumbering::new("3");
    let long = "/plant-7/line-2/and-a-longer-name-than-the-others";
    let attributes = [("subject", "x"), ("time", "2026-04-10T10:00:00Z")];
    let mut sizes = Vec::new();
    let mut sources = [long, "a", long, "b", long, long, "c"];
    for _ in 0..30 {
        // So that another text is the last one, and each of the three is short at some time.
        sources = std::array::from_fn(|place| sources[(place + 1) % sources.len()]);
        let mut batch = numbering.begin_batch().unwrap();
        for source in sources {
            let details = EnvelopeDetails {
                attributes: &attributes,
                ..details(source)
            };
            assert_eq!(batch.add(&details, [], |_| true), Ok(Added::InBatch));
        }
        assert!(now(batch.send(async || Ok::<(), String>(()))).is_ok());
        let capacities = numbering.attributes.capacities();
        sizes.push((numbering.sources.capacity(), capacities));
    }
    let after_a_while = sizes[10];
    assert!(after_a_while.0 >= 3 * long.len());
    assert!(
        sizes[10..].iter().all(|size| *size == after_a_while),
        "{sizes:?}"
    );
}
