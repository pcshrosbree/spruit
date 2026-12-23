//! A batch and its limit.

use super::stored::{MapForm, SMALLEST, Stored, events, sample};
use crate::capture::batch::{Batch, BatchError, PropertyValue};
use crate::capture::records::{CaptureSchema, read_records};

const NO_LIMIT: usize = usize::MAX;

fn limited(max_bytes: usize) -> Batch {
    let mut batch = Batch::new();
    batch.clear(max_bytes);
    batch
}

fn add(batch: &mut Batch, event: &Stored) {
    let record = event.record(MapForm::Plain);
    let read = read_records(&record, 1, CaptureSchema::Documented, u64::MAX, batch);
    assert_eq!(read.unwrap(), record.len());
}

/// An event of one property in each map, by the pieces that count: its text, its bytes and the two kinds of charge.
fn add_piecewise(batch: &mut Batch) -> Result<(), BatchError> {
    let mut event = batch.start_event(1, "100", "now")?;
    event.system_property("é", PropertyValue::String("€"))?;
    event.property("d", PropertyValue::Bytes(b"ef"))?;
    event.end(Some(b"body"))
}

/// The numbers are the ones that .NET has too: 96 for the event and 6 for its text, 40 and 5 for a property with text of
/// two and three bytes in UTF-8, 40 and 3 for the other one, and 4 for the body.
const PIECES: usize = 96 + 6 + 40 + 5 + 40 + 3 + 4;

#[test]
fn a_batch_may_hold_as_much_as_its_limit() {
    let mut batch = limited(PIECES);
    assert_eq!(add_piecewise(&mut batch), Ok(()));
    assert_eq!(batch.len(), 1);
}

/// Each lower limit is reached at another piece, and none of them lets the event in.
#[test]
fn a_batch_over_its_limit_refuses_the_event() {
    for limit in 0..PIECES {
        let mut batch = limited(limit);
        assert_eq!(add_piecewise(&mut batch), Err(BatchError::TooLarge(limit)));
        assert_eq!(batch.len(), 0, "a limit of {limit}");
    }
}

/// What the events before it took counts too, the charge of each event included.
#[test]
fn the_limit_is_for_all_events_together() {
    let mut batch = limited(192);
    for _ in 0..2 {
        batch.start_event(1, "", "").unwrap().end(None).unwrap();
    }
    let third = batch.start_event(1, "", "").map(|_| ());
    assert_eq!(third, Err(BatchError::TooLarge(192)));
}

#[test]
fn an_event_that_is_not_ended_is_not_in_the_batch() {
    let mut batch = limited(NO_LIMIT);
    let mut event = batch.start_event(1, "100", "now").unwrap();
    event.property("k", PropertyValue::Null).unwrap();
    add(&mut batch, &sample(2));
    assert_eq!(events(&batch), [sample(2)]);
}

#[test]
fn an_event_taken_out_leaves_the_ones_before_and_after_it_whole() {
    let mut batch = limited(NO_LIMIT);
    add(&mut batch, &sample(1));
    add(&mut batch, &sample(2));
    batch.pop();
    add(&mut batch, &sample(3));
    assert_eq!(events(&batch), [sample(1), sample(3)]);
}

/// Its values stay behind until the batch is emptied, so they have to count until then.
#[test]
fn an_event_taken_out_still_counts() {
    let mut batch = limited(192);
    for _ in 0..2 {
        batch.start_event(1, "", "").unwrap().end(None).unwrap();
    }
    batch.pop();
    let third = batch.start_event(1, "", "").map(|_| ());
    assert_eq!(third, Err(BatchError::TooLarge(192)));
}

#[test]
fn a_new_batch_takes_nothing_before_it_has_a_limit() {
    let refused = Batch::new().start_event(1, "", "").map(|_| ());
    assert_eq!(refused, Err(BatchError::TooLarge(0)));
}

/// The limit would be used up if values stayed behind, and their memory with it.
#[test]
fn an_emptied_batch_has_its_whole_limit_again() {
    let mut batch = limited(PIECES);
    for _ in 0..3 {
        assert_eq!(add_piecewise(&mut batch), Ok(()));
        batch.clear(PIECES);
        assert_eq!(batch.len(), 0);
    }
}

/// What stayed behind would not show in any event, but the batch would grow with every block.
#[test]
fn an_emptied_batch_keeps_no_value() {
    let mut batch = limited(NO_LIMIT);
    add(&mut batch, &sample(1));
    assert!(!batch.holds_nothing());
    batch.clear(NO_LIMIT);
    assert!(batch.holds_nothing());
}

#[test]
fn the_smallest_record_is_an_event_of_nothing() {
    let mut batch = limited(NO_LIMIT);
    let read = read_records(&SMALLEST, 1, CaptureSchema::Documented, 0, &mut batch);
    assert_eq!(read.unwrap(), SMALLEST.len());
    let nothing = Stored {
        sequence_number: 0,
        offset: String::new(),
        enqueued_time_utc: String::new(),
        system_properties: Vec::new(),
        properties: Vec::new(),
        body: None,
    };
    assert_eq!(events(&batch), [nothing]);
}
