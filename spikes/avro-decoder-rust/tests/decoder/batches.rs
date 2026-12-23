//! The batch reader: it gives the same events and the same error as the record reader, and it ends
//! a batch where it should.

use avro_decoder_spike::{
    Batch, BatchReader, ContainerReader, DecodeError, Limits, PropertyValue, SchemaForm,
};

use crate::support::{
    Gen, GenRecord, MapStyle, RecordParts, TestCodec, capture_like, file_with_records,
    write_capture_by_hand,
};

/// One property as text. A double is shown by its bits, so that NaN equals itself.
fn property((key, value): (&str, PropertyValue<'_>)) -> String {
    match value {
        PropertyValue::Double(value) => format!("{key:?}: double {:x}", value.to_bits()),
        other => format!("{key:?}: {other:?}"),
    }
}

/// Every event as text, and the error that ended the read, if one did.
type Read = (Vec<String>, Option<String>);

fn by_record(file: &[u8], limits: Limits) -> Read {
    let mut events = Vec::new();
    let mut read = || -> Result<(), DecodeError> {
        let mut reader = ContainerReader::open(file, limits)?;
        while let Some(block) = reader.next_block()? {
            for record in block.records() {
                let r = record?;
                let system: Vec<_> = r
                    .system_properties
                    .iter()
                    .map(|e| property(e.unwrap()))
                    .collect();
                let properties: Vec<_> =
                    r.properties.iter().map(|e| property(e.unwrap())).collect();
                events.push(format!(
                    "{} {:?} {:?} {system:?} {properties:?} {:?}",
                    r.sequence_number, r.offset, r.enqueued_time_utc, r.body
                ));
            }
        }
        Ok(())
    };
    let error = read().err().map(|error| format!("{error:?}"));
    (events, error)
}

fn by_batch(file: &[u8], limits: Limits, size: usize) -> Read {
    let mut events = Vec::new();
    let mut read = || -> Result<(), DecodeError> {
        let mut reader = BatchReader::open(file, limits, size)?;
        let mut batch = Batch::new();
        while reader.next_batch(&mut batch)? {
            assert!((1..=size).contains(&batch.len()), "{} events", batch.len());
            for e in batch.events() {
                let system: Vec<_> = e.system_properties().map(property).collect();
                let properties: Vec<_> = e.properties().map(property).collect();
                events.push(format!(
                    "{} {:?} {:?} {system:?} {properties:?} {:?}",
                    e.sequence_number(),
                    e.offset(),
                    e.enqueued_time_utc(),
                    e.body()
                ));
            }
        }
        Ok(())
    };
    let error = read().err().map(|error| format!("{error:?}"));
    (events, error)
}

/// Checks that both readers give the same events and the same error, place included. Returns how
/// many events there were and whether there was an error.
pub fn compare_readers(file: &[u8], limits: Limits, size: usize) -> (usize, bool) {
    let expected = by_record(file, limits);
    assert_eq!(by_batch(file, limits, size), expected, "batches of {size}");
    (expected.0.len(), expected.1.is_some())
}

/// The sizes of a file's batches, with `max_batch_bytes`.
fn batch_sizes(records: &[GenRecord], max_batch_bytes: usize) -> Vec<usize> {
    let file = write_capture_by_hand(SchemaForm::Observed, TestCodec::Null, records, None);
    let limits = Limits {
        max_batch_bytes,
        ..Limits::default()
    };
    let mut reader = BatchReader::open(&file, limits, usize::MAX).unwrap();
    let mut batch = Batch::new();
    let mut sizes = Vec::new();
    while reader.next_batch(&mut batch).unwrap() {
        sizes.push(batch.len());
    }
    sizes
}

#[test]
fn a_batch_ends_with_the_event_whose_body_brings_it_to_its_limit() {
    let records: Vec<GenRecord> = (0..7)
        .map(|i| {
            let mut record = capture_like(i);
            record.body = Some(vec![7; 10_000]);
            record
        })
        .collect();
    assert_eq!(batch_sizes(&records, 25_000), [3, 3, 1]);
}

/// A property without a name or a value takes two bytes in a file and many times that in a batch,
/// so the limit has to count what the batch holds, not what the file has.
#[test]
fn a_batch_ends_by_what_its_properties_take_in_memory() {
    let records: Vec<GenRecord> = (0..7)
        .map(|i| {
            let mut record = capture_like(i);
            record.properties = (0..1_000).map(|_| (String::new(), Gen::Null)).collect();
            record
        })
        .collect();
    let sizes = batch_sizes(&records, 100_000);
    assert!(sizes.len() > 1, "14,000 bytes in the file, one batch");
    assert_eq!(sizes.iter().sum::<usize>(), 7);
}

/// The same for events: the smallest takes six bytes in a file.
#[test]
fn a_batch_ends_by_what_its_events_take_in_memory() {
    let record = GenRecord {
        sequence_number: 1,
        offset: String::new(),
        enqueued_time_utc: String::new(),
        system_properties: Vec::new(),
        properties: Vec::new(),
        body: None,
    };
    let sizes = batch_sizes(&vec![record; 1_000], 20_000);
    assert!(sizes.len() > 1, "6,000 bytes in the file, one batch");
    assert_eq!(sizes.iter().sum::<usize>(), 1_000);
}

#[test]
fn a_limit_of_zero_gives_one_event_at_a_time() {
    let records: Vec<GenRecord> = (0..3).map(capture_like).collect();
    assert_eq!(batch_sizes(&records, 0), [1, 1, 1]);
}

/// An event is never split, and it can join events that are in the batch already.
#[test]
fn an_event_over_the_limit_ends_the_batch_that_it_joins() {
    let mut records: Vec<GenRecord> = (0..3).map(capture_like).collect();
    records[1].body = Some(vec![7; 50_000]);
    assert_eq!(batch_sizes(&records, 20_000), [2, 1]);
}

/// What each call gives for one block, read `size` events at a time: the number of events, or `None`
/// for the error. After an error the reader must give nothing more.
fn calls(records: &[Vec<u8>], size: usize) -> Vec<Option<usize>> {
    let file = file_with_records(records);
    let mut reader = BatchReader::open(&file, Limits::default(), size).unwrap();
    let mut batch = Batch::new();
    let mut calls = Vec::new();
    loop {
        match reader.next_batch(&mut batch) {
            Ok(true) => calls.push(Some(batch.len())),
            Ok(false) => return calls,
            Err(_) => {
                assert!(batch.is_empty(), "an error leaves an empty batch");
                calls.push(None);
                assert!(!reader.next_batch(&mut batch).unwrap(), "after an error");
                return calls;
            }
        }
    }
}

#[test]
fn a_fault_comes_after_the_events_before_it() {
    let sound: Vec<Vec<u8>> = (0..4)
        .map(|i| {
            RecordParts::new(&capture_like(i), SchemaForm::Documented, MapStyle::OneBlock).encode()
        })
        .collect();
    assert_eq!(calls(&sound, 2), [Some(2), Some(2)]);
    for (faulty, expected) in [
        (0, vec![None]),
        (1, vec![Some(1), None]),
        (2, vec![Some(2), None]),
        (3, vec![Some(2), Some(1), None]),
    ] {
        let mut parts =
            RecordParts::new(&capture_like(9), SchemaForm::Documented, MapStyle::OneBlock);
        parts.offset = vec![1]; // A length of -1.
        let mut records = sound.clone();
        records[faulty] = parts.encode();
        assert_eq!(calls(&records, 2), expected, "event {faulty} is faulty");
        let whole = if faulty == 0 {
            vec![None]
        } else {
            vec![Some(faulty), None]
        };
        assert_eq!(calls(&records, 4), whole, "event {faulty}, in one batch");
    }
    let mut trailing = sound;
    trailing[3].push(0);
    assert_eq!(
        calls(&trailing, 2),
        [Some(2), Some(1), None],
        "a byte after the last"
    );
}

#[test]
fn a_batch_size_of_zero_gives_one_event_at_a_time() {
    let records: Vec<GenRecord> = (0..3).map(capture_like).collect();
    let file = write_capture_by_hand(SchemaForm::Observed, TestCodec::Null, &records, None);
    let mut reader = BatchReader::open(&file, Limits::default(), 0).unwrap();
    let mut batch = Batch::new();
    for _ in 0..3 {
        assert!(reader.next_batch(&mut batch).unwrap());
        assert_eq!(batch.len(), 1);
    }
    assert!(!reader.next_batch(&mut batch).unwrap());
    assert!(
        batch.is_empty(),
        "the end of the file leaves an empty batch"
    );
}
