//! Proofs with Kani, run by hand. Each one holds for every input within the bounds that it states, read from its first
//! byte, and says nothing about longer ones.
//!
//! What is expected is worked out here from the specification, separately and with constants of its own, so that a fault
//! in the decoder is not repeated in what it is compared with.
//!
//! One proof at a time and under a memory limit, in a copy of `rust/` whose `rust-version` is lowered to Kani's own compiler
//! (`docs/contributing/rust.md`, "Kani", says why and how):
//!
//! ```sh
//! cargo kani -p spruit-eventhubs --jobs 1 --output-format terse --harness a_number_is_what_its_bytes_say
//! ```

use super::cursor::Cursor;
use super::error::DecodeError;
use super::limits::CaptureLimitName;
use super::map_blocks::MapBlocks;

/// The most bytes that a number may take (CAP-22).
const LONGEST_NUMBER: usize = 10;
/// The most that the last of them may be: the other nine hold 63 bits of 64.
const MOST_IN_LAST_BYTE: u8 = 1;
/// The bits of the number in one byte. The byte's highest bit says whether another byte follows.
const BITS_IN_A_BYTE: usize = 7;
/// One more than the largest value of those bits.
const BASE: u8 = 128;
/// The fewest bytes of a map's entry (CAP-26).
const SMALLEST_ENTRY: usize = 2;

/// One byte more than the longest number, so that a byte after it is seen to change nothing.
const NUMBER_INPUT: usize = LONGEST_NUMBER + 1;
/// The longest count, the longest size, and the smallest entry.
const BLOCK_INPUT: usize = 2 * LONGEST_NUMBER + SMALLEST_ENTRY;

/// What the decoder calls a map block's two numbers in its errors.
const COUNT: &str = "map block count";
const SIZE: &str = "map block size";

/// Any input of up to `N` bytes.
fn any_input<const N: usize>(bytes: &[u8; N]) -> &[u8] {
    let length: usize = kani::any();
    kani::assume(length <= N);
    &bytes[..length]
}

/// What the bytes of a `long` at `offset` say by the specification (CAP-22), worked out in 128 bits so that nothing is
/// lost: the value and where it ends.
fn expected_number(
    input: &[u8],
    offset: usize,
    what: &'static str,
) -> Result<(i64, usize), DecodeError> {
    let mut sum: u128 = 0;
    for index in 0..LONGEST_NUMBER {
        let Some(byte) = input.get(offset + index) else {
            return Err(DecodeError::Truncated {
                offset,
                end: input.len(),
                what,
            });
        };
        sum += u128::from(byte % BASE) << (BITS_IN_A_BYTE * index);
        // A last byte that says that another follows is too large as well.
        if index == LONGEST_NUMBER - 1 && *byte > MOST_IN_LAST_BYTE {
            break;
        }
        if *byte < BASE {
            let half = i128::try_from(sum / 2).unwrap();
            let value = if sum % 2 == 0 { half } else { -half - 1 };
            return Ok((i64::try_from(value).unwrap(), offset + index + 1));
        }
    }
    Err(DecodeError::VarintOverflow { offset })
}

/// What the bytes of a length at `offset` say by the specification (CAP-23): the length and where its number ends.
fn expected_length(
    input: &[u8],
    offset: usize,
    what: &'static str,
) -> Result<(usize, usize), DecodeError> {
    let (value, end) = expected_number(input, offset, what)?;
    let Ok(length) = u64::try_from(value) else {
        return Err(DecodeError::NegativeLength {
            offset,
            value,
            what,
        });
    };
    let available = input.len() - end;
    if length > u64::try_from(available).unwrap() {
        return Err(DecodeError::LengthExceedsInput {
            offset,
            length,
            available,
            what,
        });
    }
    Ok((usize::try_from(length).unwrap(), end))
}

/// What the start of a map's first block says by the specification (CAP-26, CAP-27, and CAP-32 for the limit), in the
/// order of its checks: the number of entries, where they start, and the bytes that they may take.
fn expected_block(input: &[u8], max_entries: u64) -> Result<(u64, usize, usize), DecodeError> {
    let offset = 0;
    let (count, end) = expected_number(input, offset, COUNT)?;
    if count == i64::MIN {
        return Err(DecodeError::MapCountOverflow { offset });
    }
    let (available, start) = if count < 0 {
        expected_length(input, end, SIZE)?
    } else {
        (input.len() - end, end)
    };
    let entries = count.unsigned_abs();
    if entries > max_entries {
        return Err(DecodeError::LimitExceeded {
            offset,
            limit: CaptureLimitName::MapEntries,
            value: max_entries,
        });
    }
    if entries > u64::try_from(available / SMALLEST_ENTRY).unwrap() {
        return Err(DecodeError::MapCountExceedsData {
            offset,
            count: entries,
            available,
        });
    }
    Ok((entries, start, available))
}

/// For every input of up to eleven bytes, reading a `long` gives the value that the specification gives it and moves past
/// its bytes, or gives the specification's error and has moved on by no more than ten bytes.
#[kani::proof]
#[kani::unwind(12)]
fn a_number_is_what_its_bytes_say() {
    let bytes: [u8; NUMBER_INPUT] = kani::any();
    let input = any_input(&bytes);
    let mut cursor = Cursor::new(input);
    let read = cursor.read_long("number");
    match expected_number(input, 0, "number") {
        Ok((value, end)) => {
            assert!(read == Ok(value));
            assert!(cursor.pos() == end);
        }
        Err(error) => {
            assert!(read == Err(error));
            assert!(cursor.pos() <= LONGEST_NUMBER);
        }
    }
}

/// For every input of up to eleven bytes, a length is accepted if and only if it is zero or more and no more than the
/// bytes after it, and then exactly those bytes can be taken. Any other gives the specification's error.
#[kani::proof]
#[kani::unwind(12)]
fn a_length_is_accepted_only_if_its_bytes_are_there() {
    let bytes: [u8; NUMBER_INPUT] = kani::any();
    let input = any_input(&bytes);
    let mut cursor = Cursor::new(input);
    let read = cursor.read_len("length");
    match expected_length(input, 0, "length") {
        Ok((length, end)) => {
            assert!(read == Ok(length));
            assert!(cursor.pos() == end);
            assert!(cursor.take(length, "data") == Ok(&input[end..end + length]));
            assert!(cursor.pos() == end + length);
        }
        Err(error) => assert!(read == Err(error)),
    }
}

/// For every input of up to 22 bytes and every limit, the first call on a new map accepts exactly the block headers that
/// CAP-26, CAP-27 and CAP-32 allow. The proof checks the number of entries, where they start and how many bytes they may
/// take. Any other header gives the specification's error. A count of zero ends the map.
///
/// 22 bytes hold a count and a size of any width and one entry. At most ten entries fit in them, so the decoder rejects
/// every header claiming more.
///
/// The loops' bound is higher than in the other two because comparing two errors compares the texts in them, of up to 15
/// bytes.
#[kani::proof]
#[kani::unwind(16)]
fn a_map_block_has_the_entries_that_it_may_claim() {
    let bytes: [u8; BLOCK_INPUT] = kani::any();
    let input = any_input(&bytes);
    let max_entries: u64 = kani::any();
    let mut cursor = Cursor::new(input);
    let mut blocks = MapBlocks::new(CaptureLimitName::MapEntries, max_entries);
    let read = blocks.next_entry(&mut cursor);
    match expected_block(input, max_entries) {
        Ok((entries, start, available)) => {
            assert!(read == Ok(entries > 0));
            assert!(cursor.pos() == start);
            assert!(cursor.remaining() == available);
            // If there is an entry, the call has moved to it, so the others are left.
            assert!(blocks.entries_left_in_block() == entries.saturating_sub(1));
        }
        Err(error) => assert!(read == Err(error)),
    }
}
