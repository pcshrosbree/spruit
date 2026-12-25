//! Whole files: blocks of records, what comes before a fault, and random and damaged files.

use proptest::prelude::*;

use super::stored::{MapForm, SMALLEST, Stored, Value, any_event, any_map_form, events, sample};
use super::{block, count, deflate, file, same, sources};
use crate::capture::batch::Batch;
use crate::capture::error::{BlockError, DecodeError};
use crate::capture::limits::{CaptureLimitName, Limits};
use crate::capture::pieces::Pieces;
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;

/// The events of each block. The last entry of a file with a fault is what the faulty block gave.
type Blocks = Vec<Vec<Stored>>;

fn read_as(input: &[u8], schema: CaptureSchema, limits: Limits) -> (Blocks, Option<BlockError>) {
    same(sources(input).map(|source| read_from(source, schema, limits)))
}

fn read_from(
    mut source: Pieces<'_>,
    schema: CaptureSchema,
    limits: Limits,
) -> (Blocks, Option<BlockError>) {
    let header = source.read_header(&limits).unwrap();
    let mut reader = BlockReader::new(header.framing, schema, limits);
    let mut batch = Batch::new();
    let mut blocks = Vec::new();
    loop {
        let read = source.read_block(&mut reader, &mut batch);
        if read == Ok(false) {
            assert_eq!(batch.len(), 0, "at the end");
            return (blocks, None);
        }
        blocks.push(events(&batch));
        if let Err(fault) = read {
            // Asked again, it has to give the same, and never the end of the file.
            let again = source.read_block(&mut reader, &mut batch);
            let again = again.expect_err("the same fault");
            assert_eq!(again, fault);
            assert_eq!(blocks.last(), Some(&events(&batch)));
            return (blocks, Some(fault));
        }
    }
}

fn read(input: &[u8]) -> (Blocks, Option<BlockError>) {
    read_as(input, CaptureSchema::Observed, Limits::default())
}

fn records(events: &[Stored], form: MapForm) -> Vec<u8> {
    let records = events.iter().map(|event| event.record(form));
    records.collect::<Vec<_>>().concat()
}

fn block_of(events: &[Stored]) -> Vec<u8> {
    block(count(events.len()), &records(events, MapForm::Plain))
}

fn first_block() -> usize {
    file(b"null", &[]).len()
}

/// The reader does not hide a block of no records, since the file reader has to know the file's layout.
#[test]
fn a_block_of_no_records_gives_an_empty_batch() {
    let one = vec![sample(1)];
    let input = file(b"null", &[block(0, b""), block_of(&one), block(0, b"")]);
    assert_eq!(read(&input), (vec![vec![], one, vec![]], None));
}

/// The first record is whole. The second one has a body of an unknown type at its last byte.
#[test]
fn a_fault_in_a_record_names_its_block_and_its_place_and_takes_the_whole_block() {
    let sound = block_of(&[sample(1)]);
    let first = sample(2).record(MapForm::Plain);
    let data = [first.clone(), vec![0, 0, 0, 0, 0, 4]].concat();
    let input = file(b"null", &[sound.clone(), block(2, &data)]);
    let refused = BlockError::Record {
        block_offset: first_block() + sound.len(),
        record: 1,
        fault: DecodeError::UnionIndexOutOfRange {
            offset: first.len() + 5,
            index: 2,
            branches: 2,
            what: "Body union",
        },
    };
    let given = vec![vec![sample(1)], vec![]];
    assert_eq!(read(&input), (given, Some(refused)));
}

/// Both records are whole. The count, one of them or the byte after them is wrong, and nothing shows which.
#[test]
fn bytes_after_the_last_record_take_the_whole_block() {
    let data = [records(&[sample(1), sample(2)], MapForm::Plain), vec![0]].concat();
    let refused = BlockError::File(DecodeError::BlockTrailingBytes {
        offset: first_block(),
        extra: 1,
    });
    let input = file(b"null", &[block(2, &data)]);
    assert_eq!(read(&input), (vec![vec![]], Some(refused)));
}

/// An event with nothing in it counts 96. The reader gives the batch its limit, whatever the batch had before.
#[test]
fn a_block_of_as_much_as_a_batch_may_hold_is_read() {
    let limits = Limits {
        max_batch_bytes: 192,
        ..Limits::default()
    };
    let input = file(b"null", &[block(2, &[SMALLEST, SMALLEST].concat())]);
    let (blocks, fault) = read_as(&input, CaptureSchema::Observed, limits);
    assert_eq!((blocks.concat().len(), fault), (2, None));
}

/// The second event goes over the limit, and the first one is not given either.
#[test]
fn a_block_of_more_than_a_batch_may_hold_is_refused() {
    let limits = Limits {
        max_batch_bytes: 191,
        ..Limits::default()
    };
    let input = file(b"null", &[block(2, &[SMALLEST, SMALLEST].concat())]);
    let (blocks, fault) = read_as(&input, CaptureSchema::Observed, limits);
    assert_eq!(blocks, [Vec::new()]);
    let refused = BlockError::Record {
        block_offset: first_block(),
        record: 1,
        fault: DecodeError::LimitExceeded {
            offset: 6,
            limit: CaptureLimitName::BatchBytes,
            value: 191,
        },
    };
    assert_eq!(fault, Some(refused));
}

fn two_entries() -> Vec<(String, Value)> {
    vec![("a".into(), Value::Long(1)), ("b".into(), Value::Long(2))]
}

/// Two entries in each map: the limit is for one map, not for both together.
#[test]
fn each_property_map_may_have_as_many_entries_as_the_limit() {
    let limits = Limits {
        max_map_entries: 2,
        ..Limits::default()
    };
    let event = Stored {
        system_properties: two_entries(),
        properties: two_entries(),
        ..sample(1)
    };
    let input = file(b"null", &[block_of(std::slice::from_ref(&event))]);
    let read = read_as(&input, CaptureSchema::Observed, limits);
    assert_eq!(read, (vec![vec![event]], None));
}

/// The place is the map's block that goes over: the only one, or the second of two. Before the maps, the record has 28
/// bytes, and the empty map before the second one takes one more.
#[test]
fn a_property_map_over_the_limit_is_refused_at_its_block() {
    let limits = Limits {
        max_map_entries: 1,
        ..Limits::default()
    };
    let system = Stored {
        system_properties: two_entries(),
        properties: Vec::new(),
        ..sample(1)
    };
    let own = Stored {
        system_properties: Vec::new(),
        properties: two_entries(),
        ..sample(1)
    };
    for (event, form, offset) in [
        (&system, MapForm::Plain, 28),
        (&own, MapForm::Plain, 29),
        (&system, MapForm::Split, 34),
    ] {
        let input = file(b"null", &[block(1, &event.record(form))]);
        let refused = BlockError::Record {
            block_offset: first_block(),
            record: 0,
            fault: DecodeError::LimitExceeded {
                offset,
                limit: CaptureLimitName::MapEntries,
                value: 1,
            },
        };
        let read = read_as(&input, CaptureSchema::Observed, limits);
        assert_eq!(read, (vec![vec![]], Some(refused)));
    }
}

/// Every value of the event has the same word in it, and its last byte, the type of the body, is wrong.
#[test]
fn an_error_holds_nothing_of_the_event() {
    const WORD: &str = "secret";
    let entries = || vec![(WORD.into(), Value::String(WORD.into()))];
    let event = Stored {
        offset: WORD.into(),
        enqueued_time_utc: WORD.into(),
        system_properties: entries(),
        properties: entries(),
        body: None,
        ..sample(1)
    };
    let mut data = event.record(MapForm::Plain);
    *data.last_mut().unwrap() = 4;
    let (_, fault) = read(&file(b"null", &[block(1, &data)]));
    let fault = fault.expect("a fault in the record");
    let text = format!("{fault} {fault:?}");
    assert!(!text.contains(WORD), "{text}");
}

/// What a reader of a log sees.
#[test]
fn an_error_in_a_record_is_told_with_both_places() {
    let error = BlockError::Record {
        block_offset: 70,
        record: 3,
        fault: DecodeError::VarintOverflow { offset: 9 },
    };
    let text =
        "record 3 of the block at byte 70: variable-length integer at byte 9 overflows 64 bits";
    assert_eq!(error.to_string(), text);
}

fn any_file() -> impl Strategy<Value = (Blocks, Vec<Vec<u8>>, &'static [u8])> {
    let blocks = prop::collection::vec(prop::collection::vec(any_event(), 0..4), 1..4);
    (blocks, any_map_form(), any::<bool>()).prop_map(|(blocks, form, packed)| {
        let stored = blocks.iter().map(|events| {
            let data = records(events, form);
            let data = if packed { deflate(&data) } else { data };
            block(count(events.len()), &data)
        });
        let stored = stored.collect();
        let codec: &[u8] = if packed { b"deflate" } else { b"null" };
        (blocks, stored, codec)
    })
}

proptest! {
    /// What was written comes back: every field, in the order stored, with both codecs and every form of a map.
    ///
    /// **What this proves:** reading undoes writing, for files of up to three blocks of up to three events.
    ///
    /// **Why random inputs matter:** values of every length and type stand next to each other in ways that the shared
    /// cases do not list, so a value that reads one byte too few or too many shows.
    ///
    /// **Parameters:** one to three blocks of up to three events. `Offset` and the time have up to six characters, a
    /// property's text up to eight, bodies up to 63 bytes,
    /// and each map up to three entries. Then how the maps are cut into blocks, and the codec.
    #[test]
    fn a_file_gives_the_events_that_were_written((blocks, stored, codec) in any_file()) {
        prop_assert_eq!(read(&file(codec, &stored)), (blocks, None));
    }

    /// A file cut inside a block gives every block before it, and an error.
    ///
    /// **What this proves:** no cut inside a block is taken for the end of the file, and no whole block is lost.
    ///
    /// **Why random inputs matter:** each place in a block fails in its own way.
    ///
    /// **Parameters:** a file as above, which of its blocks is cut, and where.
    #[test]
    fn a_cut_file_gives_its_whole_blocks_and_an_error(
        (blocks, stored, codec) in any_file(),
        which in any::<prop::sample::Index>(),
        place in any::<prop::sample::Index>(),
    ) {
        let which = which.index(stored.len());
        let cut = place.index(stored[which].len());
        // A cut at a later block's very start leaves a whole file (CAP-5).
        prop_assume!(cut > 0 || which == 0);
        let whole = file(codec, &stored[..which]).len();
        let (read, fault) = read(&file(codec, &stored)[..whole + cut]);
        prop_assert!(fault.is_some());
        // The marker is missing, so nothing of the cut block is given.
        prop_assert_eq!(&read[..which], &blocks[..which]);
        prop_assert_eq!(&read[which..], &[Vec::new()]);
    }

    /// Damaged records give events or an error, and never a panic.
    ///
    /// **What this proves:** whatever is wrong with a block's records, reading it ends, with as many events as the block
    /// claims, or with an error and none.
    ///
    /// **Why random inputs matter:** nobody thinks of every way to damage a record. The framing and the count stay sound, so
    /// every change gets as far as the records.
    ///
    /// **Parameters:** `events` and `form`: the records, one to three. `changes`: one to three bytes, each set to any value at
    /// any place. `documented`: with which schema they are read.
    #[test]
    fn damaged_records_never_panic(
        events in prop::collection::vec(any_event(), 1..4),
        form in any_map_form(),
        changes in prop::collection::vec((any::<prop::sample::Index>(), any::<u8>()), 1..=3),
        documented in any::<bool>(),
    ) {
        let mut data = records(&events, form);
        for (place, byte) in changes {
            let place = place.index(data.len());
            data[place] = byte;
        }
        let schema = if documented { CaptureSchema::Documented } else { CaptureSchema::Observed };
        let input = file(b"null", &[block(count(events.len()), &data)]);
        let (read, fault) = read_as(&input, schema, Limits::default());
        let given = if fault.is_some() { 0 } else { events.len() };
        prop_assert_eq!(read.concat().len(), given);
    }
}
