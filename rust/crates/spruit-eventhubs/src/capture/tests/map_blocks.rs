//! The blocks of a map. An entry here is a key and a value, both byte strings.

use proptest::prelude::*;

use super::{END, MORE, count, entry, long, sized};
use crate::capture::cursor::Cursor;
use crate::capture::error::DecodeError;
use crate::capture::limits::CaptureLimitName;
use crate::capture::map_blocks::MapBlocks;

const NO_LIMIT: u64 = u64::MAX;
/// The name that the maps here are read with. The header's map has another.
const LIMIT: CaptureLimitName = CaptureLimitName::MapEntries;

type Entries = Vec<(Vec<u8>, Vec<u8>)>;

fn read_map(input: &[u8], max_entries: u64) -> Result<Entries, DecodeError> {
    let mut cursor = Cursor::new(input);
    let mut blocks = MapBlocks::new(LIMIT, max_entries);
    let mut entries = Vec::new();
    while blocks.next_entry(&mut cursor)? {
        let key = cursor.read_bytes("key")?.to_vec();
        entries.push((key, cursor.read_bytes("value")?.to_vec()));
    }
    Ok(entries)
}

/// One block that gives its size, which may be a wrong one.
fn block_of_size(count: i64, size: i64, entries: &[u8]) -> Vec<u8> {
    [long(-count), long(size), entries.to_vec()].concat()
}

/// Asked again after its end, a map does not read what follows it.
#[test]
fn a_map_that_is_over_stays_over() {
    let input = [vec![END], long(1), entry(b"k", b"v")].concat();
    let mut cursor = Cursor::new(&input);
    let mut blocks = MapBlocks::new(LIMIT, NO_LIMIT);
    assert_eq!(blocks.next_entry(&mut cursor), Ok(false));
    assert_eq!(blocks.next_entry(&mut cursor), Ok(false));
    assert_eq!(cursor.pos(), 1);
}

#[test]
fn a_block_that_ends_before_its_size_is_refused() {
    let input = [block_of_size(1, 5, &entry(b"k", b"v")), vec![END, END]].concat();
    let refused = Err(DecodeError::MapBlockSizeMismatch {
        offset: 6,
        declared_end: 7,
    });
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// The value would fit in the input, but not in its block.
#[test]
fn an_entry_cannot_reach_past_its_blocks_size() {
    let input = [block_of_size(1, 7, &entry(b"k", b"value")), vec![END]].concat();
    let refused = Err(DecodeError::LengthExceedsInput {
        offset: 4,
        length: 5,
        available: 4,
        what: "value",
    });
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// The value's length goes on in the byte after the block, which the entry must not read.
#[test]
fn a_number_cannot_reach_past_its_blocks_size() {
    let input = [block_of_size(1, 2, &[0, MORE]), vec![END, END]].concat();
    let refused = Err(DecodeError::Truncated {
        offset: 3,
        end: 4,
        what: "value",
    });
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// The block ends where the value's length would start.
#[test]
fn a_number_cannot_start_at_its_blocks_end() {
    let input = [block_of_size(1, 2, &sized(b"k")), vec![END, END]].concat();
    let refused = Err(DecodeError::Truncated {
        offset: 4,
        end: 4,
        what: "value",
    });
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

#[test]
fn a_negative_block_size_is_refused() {
    let refused = Err(DecodeError::NegativeLength {
        offset: 1,
        value: -1,
        what: "map block size",
    });
    assert_eq!(read_map(&block_of_size(1, -1, &[0; 9]), NO_LIMIT), refused);
}

#[test]
fn a_block_size_past_the_end_is_refused() {
    let refused = Err(DecodeError::LengthExceedsInput {
        offset: 1,
        length: 5,
        available: 4,
        what: "map block size",
    });
    let input = block_of_size(1, 5, &entry(b"k", b"v"));
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// Two entries of the least size, and one that is a byte short.
#[test]
fn a_count_that_the_bytes_cannot_hold_is_refused() {
    let input = [long(3), vec![0; 5]].concat();
    let refused = Err(DecodeError::MapCountExceedsData {
        offset: 0,
        count: 3,
        available: 5,
    });
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// The third entry would fit in the bytes after the block, but not in its five bytes.
#[test]
fn a_count_that_its_blocks_size_cannot_hold_is_refused() {
    let refused = Err(DecodeError::MapCountExceedsData {
        offset: 0,
        count: 3,
        available: 5,
    });
    assert_eq!(read_map(&block_of_size(3, 5, &[0; 9]), NO_LIMIT), refused);
}

/// Order: that is found before the block's size, a wrong one here, is read.
#[test]
fn a_count_whose_absolute_value_is_no_long_is_refused() {
    let refused = Err(DecodeError::MapCountOverflow { offset: 0 });
    let input = [long(i64::MIN), long(-1)].concat();
    assert_eq!(read_map(&input, NO_LIMIT), refused);
}

/// Two blocks of one entry each.
const TWO_BLOCKS: [u8; 7] = [2, 0, 0, 2, 0, 0, END];

#[test]
fn a_map_may_have_as_many_entries_as_its_limit() {
    let read = read_map(&TWO_BLOCKS, 2).map(|entries| entries.len());
    assert_eq!(read, Ok(2));
}

#[test]
fn a_map_over_its_limit_is_refused_at_the_block_that_goes_over() {
    let refused = Err(DecodeError::LimitExceeded {
        offset: 3,
        limit: LIMIT,
        value: 1,
    });
    assert_eq!(read_map(&TWO_BLOCKS, 1), refused);
}

/// The two counts add up to one more than the greatest `long`.
#[test]
fn the_entries_of_all_blocks_are_added_without_overflow() {
    let limit = i64::MAX.cast_unsigned();
    let input = [long(1), vec![0, 0], long(i64::MAX)].concat();
    let refused = Err(DecodeError::LimitExceeded {
        offset: 3,
        limit: LIMIT,
        value: limit,
    });
    assert_eq!(read_map(&input, limit), refused);
}

/// Order: a block's size is read before its count is compared with the limit.
#[test]
fn a_bad_block_size_comes_before_the_limit() {
    let refused = Err(DecodeError::NegativeLength {
        offset: 1,
        value: -1,
        what: "map block size",
    });
    assert_eq!(read_map(&block_of_size(2, -1, &[0; 9]), 1), refused);
}

/// Order: the limit comes before the check that the bytes can hold the count.
#[test]
fn the_limit_comes_before_a_count_that_the_bytes_cannot_hold() {
    let refused = Err(DecodeError::LimitExceeded {
        offset: 0,
        limit: LIMIT,
        value: 1,
    });
    assert_eq!(read_map(&long(2), 1), refused);
}

#[test]
fn a_block_with_a_size_counts_towards_the_limit_too() {
    let refused = Err(DecodeError::LimitExceeded {
        offset: 0,
        limit: LIMIT,
        value: 1,
    });
    let input = [block_of_size(2, 4, &[0; 4]), vec![END]].concat();
    assert_eq!(read_map(&input, 1), refused);
}

proptest! {
    /// A map has the same entries however it is cut into blocks.
    ///
    /// **What this proves:** the blocks of a map, and whether a block gives its size, change none of its
    /// entries, nor their order.
    ///
    /// **Why random inputs matter:** the reader carries state from one block to the next. Random cuts
    /// reach the changes between the two kinds of block that hand-written maps leave out.
    ///
    /// **Parameters:** `blocks`: 0 to 4 blocks, each with or without a size, of 1 to 3 entries, with keys
    /// of 0 to 3 bytes and values of 0 to 8.
    #[test]
    fn a_map_is_the_same_however_it_is_cut_into_blocks(
        blocks in prop::collection::vec(
            (any::<bool>(), prop::collection::vec(
                (prop::collection::vec(any::<u8>(), 0..=3), prop::collection::vec(any::<u8>(), 0..=8)),
                1..=3,
            )),
            0..=4,
        ),
    ) {
        let (mut input, mut expected) = (Vec::new(), Vec::new());
        for (with_size, entries) in blocks {
            let bytes: Vec<u8> = entries.iter().flat_map(|(key, value)| entry(key, value)).collect();
            if with_size {
                input.extend(block_of_size(count(entries.len()), count(bytes.len()), &bytes));
            } else {
                input.extend([long(count(entries.len())), bytes].concat());
            }
            expected.extend(entries);
        }
        input.push(END);
        prop_assert_eq!(read_map(&input, NO_LIMIT), Ok(expected));
    }
}
