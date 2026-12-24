//! The plain read of a file, as a program outside this crate uses it. The shared cases say which events and errors come out;
//! the tests here are about the types.

#![allow(clippy::unwrap_used, reason = "a test reports failure by panicking")]

use std::collections::HashSet;
use std::fs;
use std::path::Path;
use std::thread;
use std::time::{Duration, SystemTime};

use spruit_eventhubs::{
    CaptureBlock, CaptureErrorKind, CaptureFile, CaptureFormatError, DroppedKey, DroppedPlace,
    PropertyValue, ReadError, Timestamp,
};

fn case(name: &str) -> Vec<u8> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/stream");
    fs::read(root.join(name).join("blobs/events.avro")).unwrap()
}

fn numbers(block: &CaptureBlock) -> Vec<i64> {
    block
        .events()
        .map(|event| event.sequence_number())
        .collect()
}

/// All blocks of a file, and how it ended.
fn read(file: &[u8]) -> (Vec<CaptureBlock>, Option<ReadError>) {
    let mut blocks = Vec::new();
    for block in CaptureFile::open(file).unwrap().blocks() {
        match block {
            Ok(block) => blocks.push(block),
            Err(error) => return (blocks, Some(error)),
        }
    }
    (blocks, None)
}

fn only_block(name: &str) -> CaptureBlock {
    let (mut blocks, error) = read(&case(name));
    assert!(error.is_none(), "{error:?}");
    assert_eq!(blocks.len(), 1);
    blocks.pop().unwrap()
}

fn refused(error: Option<ReadError>) -> CaptureFormatError {
    let Some(ReadError::Capture(error)) = error else {
        panic!("{error:?}");
    };
    error
}

#[test]
fn an_event_at_fault_is_an_error_with_its_place_and_the_event_before_it() {
    let (blocks, error) = read(&case("bad-event-before-a-damaged-block"));

    assert_eq!(blocks.iter().map(numbers).collect::<Vec<_>>(), [[1]]);
    let error = refused(error);
    assert_eq!(error.kind(), CaptureErrorKind::OffsetUnusable);
    assert_eq!(error.sequence_number(), Some(2));
    assert_eq!(error.last_sequence_number(), Some(1));
    assert_eq!((error.record(), error.data_offset()), (Some(1), None));
    assert_eq!(error.limit(), None);
    let block = error.offset().unwrap();
    let words = format!(
        "record 1 of the block at byte {block}: the event with the sequence number 2 has no usable offset; the last event \
         before it has the sequence number 1"
    );
    assert_eq!(error.to_string(), words);
}

/// The place is that of the event's own block, and not that of the file's first one.
#[test]
fn an_event_at_fault_names_the_block_that_it_is_in() {
    let file = case("same-number-after-an-empty-block");
    let (_, error) = read(&file);
    let error = refused(error);
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);

    // A block starts right after the marker that ends the one before it, or the header.
    let marker = &file[file.len() - 16..];
    let starts: Vec<usize> = (16..file.len())
        .filter(|at| &file[at - 16..*at] == marker)
        .collect();
    let last_block = u64::try_from(*starts.last().unwrap()).unwrap();
    assert_eq!(error.offset(), Some(last_block));
    assert_eq!(error.record(), Some(0));
}

#[test]
fn a_damaged_block_is_an_error_with_the_event_before_it() {
    let (blocks, error) = read(&case("damage-in-a-later-block"));
    assert_eq!(blocks.len(), 1);
    let error = refused(error);
    assert_eq!(error.kind(), CaptureErrorKind::BadSyncMarker);
    assert_eq!(
        (error.sequence_number(), error.last_sequence_number()),
        (None, Some(1))
    );
}

#[test]
fn a_fault_before_the_first_event_names_no_event_before_it() {
    // In the second one, the block can be decoded, and its first event cannot be used.
    for name in ["damage-in-the-first-block", "first-event-bad"] {
        let (blocks, error) = read(&case(name));
        assert!(blocks.is_empty(), "{name}");
        assert_eq!(refused(error).last_sequence_number(), None, "{name}");
    }
}

#[test]
fn a_damaged_header_shows_when_the_file_is_opened() {
    let error = refused(CaptureFile::open(&case("header-damaged")).err());
    assert_eq!(error.kind(), CaptureErrorKind::BadMagic);
    assert_eq!(error.last_sequence_number(), None);
}

#[test]
fn nothing_comes_after_an_error() {
    for name in [
        "bad-event-before-a-damaged-block",
        "damage-in-a-later-block",
    ] {
        let file = case(name);
        let mut blocks = CaptureFile::open(&file).unwrap().blocks();
        assert!(blocks.by_ref().any(|block| block.is_err()), "{name}");
        assert!(blocks.next().is_none(), "{name}");
        assert!(blocks.next().is_none(), "{name}");
    }
}

#[test]
fn a_block_without_events_is_passed_over() {
    let (blocks, error) = read(&case("an-empty-block-between-two"));
    assert!(error.is_none());
    assert_eq!(blocks.iter().map(numbers).collect::<Vec<_>>(), [[1], [2]]);
}

#[test]
fn each_call_reads_the_file_from_its_start() {
    let bytes = case("hole-between-two-blocks");
    let file = CaptureFile::open(&bytes).unwrap();
    let read = || -> Vec<Vec<i64>> {
        file.blocks()
            .map(|block| numbers(&block.unwrap()))
            .collect()
    };
    assert_eq!(read(), read());
    assert_eq!(read().len(), 2);
}

/// It does not compile if a block borrows from the file, or cannot go to another thread.
#[test]
fn a_block_outlives_the_file_and_can_go_to_another_thread() {
    let block = only_block("hole-inside-a-block");
    let expected = numbers(&block);
    assert_eq!(
        thread::spawn(move || numbers(&block)).join().unwrap(),
        expected
    );
}

#[test]
fn a_property_is_found_by_its_key() {
    let block = only_block("property-values");
    let event = block.events().next().unwrap();
    let properties = event.properties();
    assert!(!properties.is_empty());
    assert_eq!(properties.iter().count(), properties.len());
    for (key, value) in properties.iter() {
        assert_eq!(properties.get(key), Some(value), "{key}");
    }
    assert_eq!(properties.get("no such key"), None);
    assert_eq!(properties.get("KIND"), None, "keys are compared exactly");
}

/// Two events of the case: the first has a null value under the key, the second does not have the key.
#[test]
fn a_null_value_is_not_a_missing_key() {
    let block = only_block("property-values");
    let value_of = |number| {
        let mut events = block.events();
        let event = events.find(|event| event.sequence_number() == number);
        event.unwrap().properties().get("v")
    };
    assert_eq!(value_of(16), Some(PropertyValue::Null));
    assert_eq!(value_of(17), None);
}

/// A log should not get an event's contents by accident. The whole text is compared, so nothing else can be in it.
#[test]
fn debug_shows_no_contents() {
    let bytes = case("fields");
    let file = CaptureFile::open(&bytes).unwrap();
    let mut blocks = file.blocks();
    let block = blocks.next().unwrap().unwrap();
    let event = block.events().next().unwrap();
    let (number, time) = (
        event.sequence_number(),
        event.enqueued_time().unix_milliseconds(),
    );
    let (properties, events) = (event.properties().len(), block.events().count());

    for (shown, expected) in [
        (
            format!("{file:?}"),
            format!("CaptureFile {{ len: {}, .. }}", bytes.len()),
        ),
        (format!("{blocks:?}"), "CaptureBlocks { .. }".to_owned()),
        (
            format!("{block:?}"),
            format!("CaptureBlock {{ events: {events}, .. }}"),
        ),
        (
            format!("{event:?}"),
            format!(
                "EventHubsEvent {{ sequence_number: {number}, enqueued_time: Timestamp({time}), .. }}"
            ),
        ),
        (
            format!("{:?}", event.properties()),
            format!("EventProperties {{ len: {properties}, .. }}"),
        ),
        (
            format!("{:?}", event.fields()),
            "MessageFields { .. }".to_owned(),
        ),
    ] {
        assert_eq!(shown, expected);
    }
}

/// A number can be 0 or lower, and is still that of the last event.
#[test]
fn a_damaged_block_after_a_number_below_one_names_that_number() {
    const SYNC: &[u8] = b"spruit-test-sync";
    for (number, written) in [(0, 0), (-1, 1)] {
        let mut file = case("damage-in-a-later-block");
        let header = (0..file.len()).find(|at| file[*at..].starts_with(SYNC));
        // Behind the header come the block's count, in one byte, its size, in two, and then the first event's number.
        let place = header.unwrap() + SYNC.len() + 3;
        assert_eq!(file[place], 2, "the number 1");
        file[place] = written;

        let (blocks, error) = read(&file);

        assert_eq!(blocks.iter().map(numbers).collect::<Vec<_>>(), [[number]]);
        assert_eq!(refused(error).last_sequence_number(), Some(number));
    }
}

#[test]
fn values_are_equal_if_their_types_and_contents_are() {
    use PropertyValue::{Bytes, Double, Long, Null, String};
    let nan = f64::from_bits(0x7ff8_0000_0000_0001);
    let values = [
        Long(0),
        Long(1),
        Double(0.0),
        Double(-0.0),
        Double(nan),
        Double(f64::from_bits(0x7ff8_0000_0000_0002)),
        String(""),
        String("a"),
        Bytes(b""),
        Bytes(b"a"),
        Bytes(b"b"),
        Bytes(b"ab"),
        Bytes(b"ac"),
        Null,
    ];
    for (one, value) in values.iter().enumerate() {
        for (other, against) in values.iter().enumerate() {
            assert_eq!(value == against, one == other, "{value:?} {against:?}");
        }
    }
    assert_eq!(HashSet::from(values).len(), values.len());
    let (text, bytes) = ("a".to_owned(), b"ab".to_vec());
    assert_eq!(String(&text), String("a"), "the same in other memory");
    assert_eq!(Bytes(&bytes), Bytes(b"ab"), "the same in other memory");
}

#[test]
fn a_time_becomes_the_system_time_of_the_same_moment() {
    let block = only_block("hole-inside-a-block");
    let time = block.events().next().unwrap().enqueued_time();
    assert_eq!(time.unix_milliseconds(), 1_797_546_074_123);
    let expected = SystemTime::UNIX_EPOCH + Duration::from_millis(1_797_546_074_123);
    assert_eq!(time.to_system_time(), Some(expected));
}

#[test]
fn dropped_keys_can_be_compared_and_sorted() {
    let key = |place, key| DroppedKey { place, key };
    let mut keys = [
        key(DroppedPlace::Property, "a"),
        key(DroppedPlace::Field, "b"),
        key(DroppedPlace::Field, "a"),
    ];
    keys.sort_unstable();
    assert_eq!(keys.map(|key| key.key), ["a", "b", "a"]);
}

#[test]
fn the_types_can_go_to_another_thread() {
    fn check<T: Send + Sync>() {}
    check::<CaptureFile<'_>>();
    check::<spruit_eventhubs::CaptureBlocks<'_>>();
    check::<CaptureBlock>();
    check::<spruit_eventhubs::EventHubsEvent<'_>>();
    check::<ReadError>();
    check::<Timestamp>();
}
