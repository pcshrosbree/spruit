//! The plain read, for what a program outside this crate cannot cause: other limits, and a lack of memory. The rest is in
//! `tests/read_a_file.rs` and in the shared cases.

use std::fs;
use std::path::Path;

use super::CaptureFile;
use super::blocks::CaptureBlocks;
use crate::capture::PropertyValue;
use crate::capture::batch::BatchError;
use crate::capture::error::{BlockError, DecodeError};
use crate::capture::limits::Limits;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::ResolveError;
use crate::{CaptureBlock, CaptureLimitName, ReadError};

/// Two blocks, with two events each.
const TWO_BLOCKS: &str = "hole-between-two-blocks";

fn case(name: &str) -> Vec<u8> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/stream");
    fs::read(root.join(name).join("blobs/events.avro")).unwrap()
}

/// A batch with one good event.
fn one_event() -> EventBatch {
    let mut events = EventBatch::new();
    events.stored_mut().clear(usize::MAX);
    let mut event = events.stored_mut().start_event(5, "100", "").unwrap();
    event
        .system_property("x-opt-enqueued-time", PropertyValue::Long(1))
        .unwrap();
    event.end(None).unwrap();
    events.resolve(&mut ReadState::default()).unwrap();
    events
}

fn numbers(block: &CaptureBlock) -> Vec<i64> {
    block
        .events()
        .map(|event| event.sequence_number())
        .collect()
}

/// Its events are good, and still none of them comes out, since those after them were not looked at (CAP-3).
#[test]
fn a_lack_of_memory_for_a_blocks_events_gives_none_of_them() {
    let file = case(TWO_BLOCKS);
    let mut blocks: CaptureBlocks<'_> = CaptureFile::open(&file).unwrap().blocks();
    assert_eq!(
        numbers(&blocks.block_of(one_event(), Ok(())).unwrap().unwrap()),
        [5]
    );

    let lack = ResolveError::Memory(BatchError::Allocation(64));
    let given = blocks.block_of(one_event(), Err(lack));

    assert!(matches!(given, Err(ReadError::OutOfMemory)), "{given:?}");
}

#[test]
fn a_lack_of_memory_in_the_decoder_is_no_fault_of_the_file() {
    let file = case(TWO_BLOCKS);
    let blocks = CaptureFile::open(&file).unwrap().blocks();
    let lack = DecodeError::AllocationFailed {
        offset: 7,
        bytes: 64,
    };

    let error = blocks.refused(BlockError::File(lack));

    assert!(matches!(error, ReadError::OutOfMemory), "{error:?}");
}

/// The file has two blocks that are not read yet.
#[test]
fn a_lack_of_memory_ends_the_read() {
    let file = case(TWO_BLOCKS);
    let mut blocks = CaptureFile::open(&file).unwrap().blocks();

    let given = blocks.give(Err(ReadError::OutOfMemory));

    assert!(
        matches!(given, Some(Err(ReadError::OutOfMemory))),
        "{given:?}"
    );
    assert!(blocks.next().is_none());
}

/// The first block has one event and the second one two.
#[test]
fn a_limit_that_a_later_block_goes_over_ends_the_read_after_the_events_before_it() {
    let file = case("damage-after-the-last-event-of-a-block");
    let limits = Limits {
        max_block_records: 1,
        ..Limits::default()
    };

    let mut blocks = CaptureFile::open_with(&file, limits).unwrap().blocks();

    assert_eq!(numbers(&blocks.next().unwrap().unwrap()), [1]);
    let Some(Err(ReadError::Capture(error))) = blocks.next() else {
        panic!("no error");
    };
    assert_eq!(error.limit(), Some((CaptureLimitName::BlockRecords, 1)));
    assert_eq!(error.last_sequence_number(), Some(1));
    assert!(blocks.next().is_none());
}
