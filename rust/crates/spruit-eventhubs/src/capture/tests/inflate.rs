//! Decompression, and its limit.

use super::deflate;
use crate::capture::inflate::{InflateError, Inflater};

/// More than the first buffer holds, so that the buffer has to grow twice.
const LONG: usize = 200_000;

/// Bytes that differ from place to place, so that a piece in the wrong place shows.
fn long_data() -> Vec<u8> {
    (0..LONG)
        .map(|index| (index % 251).to_le_bytes()[0])
        .collect()
}

#[test]
fn a_stream_longer_than_the_buffer_comes_back_whole() {
    let data = long_data();
    assert_eq!(
        Inflater::new().inflate(&deflate(&data), LONG),
        Ok(&data[..])
    );
}

#[test]
fn a_stream_may_be_as_long_as_its_limit() {
    let stream = deflate(b"hello");
    assert_eq!(Inflater::new().inflate(&stream, 5), Ok(&b"hello"[..]));
}

#[test]
fn a_stream_over_its_limit_is_refused() {
    let stream = deflate(b"hello");
    assert_eq!(
        Inflater::new().inflate(&stream, 4),
        Err(InflateError::OverLimit)
    );
}

/// The buffer still has the room that the long stream needed. What is written there shows how far decompression went.
#[test]
fn decompression_stops_one_byte_over_its_limit() {
    let mut inflater = Inflater::new();
    assert!(inflater.inflate(&deflate(&long_data()), LONG).is_ok());
    for limit in [0, 1000] {
        let before = inflater.buffer().to_vec();
        let result = inflater.inflate(&deflate(&[0xff; LONG]), limit);
        assert_eq!(result, Err(InflateError::OverLimit));
        assert_eq!(inflater.buffer()[..=limit], vec![0xff; limit + 1]);
        assert_eq!(inflater.buffer()[limit + 1..], before[limit + 1..]);
    }
}

/// Whether bytes follow the end cannot matter once the limit is passed.
#[test]
fn a_whole_stream_over_its_limit_is_over_it_whatever_follows() {
    let stream = [deflate(b"hello"), vec![0; 3]].concat();
    let mut inflater = Inflater::new();
    assert_eq!(inflater.inflate(&stream, 4), Err(InflateError::OverLimit));
    assert_eq!(
        inflater.inflate(&stream, 5),
        Err(InflateError::TrailingData)
    );
}

/// One stored byte, and then a block of a type that deflate does not have, or nothing. With a limit of zero, both errors
/// are right (CAP-32).
#[test]
fn a_faulty_stream_is_corrupt_unless_it_goes_over_its_limit_too() {
    let one_byte = [0x00, 0x01, 0x00, 0xfe, 0xff, 0x41];
    let mut inflater = Inflater::new();
    for stream in [[&one_byte[..], &[0x07, 0x00]].concat(), one_byte.to_vec()] {
        assert!(matches!(
            inflater.inflate(&stream, 0),
            Err(InflateError::OverLimit | InflateError::Corrupt)
        ));
        for limit in [1, 2] {
            let result = inflater.inflate(&stream, limit);
            assert_eq!(result, Err(InflateError::Corrupt), "a limit of {limit}");
        }
    }
}

#[test]
fn a_short_stream_after_a_long_one_is_only_itself() {
    let mut inflater = Inflater::new();
    assert!(inflater.inflate(&deflate(&long_data()), LONG).is_ok());
    assert_eq!(
        inflater.inflate(&deflate(b"hello"), LONG),
        Ok(&b"hello"[..])
    );
}

#[test]
fn a_stream_cut_anywhere_is_corrupt() {
    let stream = deflate(b"hello, hello, hello");
    for end in 0..stream.len() {
        let mut inflater = Inflater::new();
        let result = inflater.inflate(&stream[..end], 100);
        assert_eq!(result, Err(InflateError::Corrupt), "cut at {end}");
    }
}

#[test]
fn bytes_after_the_stream_are_refused() {
    // One byte is the hardest to notice.
    for extra in [1, 20_000] {
        let input = [deflate(b"hello"), vec![0; extra]].concat();
        let mut inflater = Inflater::new();
        let result = inflater.inflate(&input, 100);
        assert_eq!(result, Err(InflateError::TrailingData), "{extra} bytes");
    }
}

/// The first three bits say that this is the last block, and of a type that deflate does not have.
#[test]
fn a_stream_of_no_known_type_is_corrupt() {
    assert_eq!(
        Inflater::new().inflate(&[0b111], 100),
        Err(InflateError::Corrupt)
    );
}

/// Its tables are large, and most files have no compressed block.
#[test]
fn the_state_takes_no_memory_before_the_first_stream_and_then_stays_where_it_is() {
    let mut inflater = Inflater::new();
    assert_eq!(inflater.state().capacity(), 0);

    assert!(inflater.inflate(&deflate(b"hello"), 100).is_ok());
    let place = inflater.state().as_ptr();
    assert_eq!(inflater.state().len(), 1);

    assert!(inflater.inflate(&[0b111], 100).is_err());
    assert_eq!(
        (inflater.state().len(), inflater.state().as_ptr()),
        (1, place)
    );

    assert!(inflater.inflate(&deflate(&long_data()), LONG).is_ok());
    assert_eq!(
        (inflater.state().len(), inflater.state().as_ptr()),
        (1, place)
    );
}

#[test]
fn a_fault_does_not_spoil_the_next_stream() {
    let mut inflater = Inflater::new();
    assert!(inflater.inflate(&[0b111], 100).is_err());
    assert_eq!(inflater.inflate(&deflate(b"hello"), 100), Ok(&b"hello"[..]));
}

/// A literal `a`, then a copy of three bytes from two bytes back, where there is only one. Some decompressors read a zero
/// there. The block has the fixed codes: `a` is 10010001, a length of three 0000001, a distance of two 00001 and the end
/// 0000000.
#[test]
fn a_distance_before_the_start_of_the_data_is_corrupt() {
    let too_far = [0x4b, 0x04, 0x42, 0x00];
    let mut inflater = Inflater::new();
    // The bytes of an earlier stream are not there to be read either.
    assert!(inflater.inflate(&deflate(b"hello"), 100).is_ok());
    assert_eq!(inflater.inflate(&too_far, 100), Err(InflateError::Corrupt));
    // One byte back is a sound stream, and the only bit that differs.
    let near_enough = [0x4b, 0x04, 0x02, 0x00];
    assert_eq!(inflater.inflate(&near_enough, 100), Ok(&b"aaaa"[..]));
}

/// The same fault in the decompressor's faster loop, which has a check of its own. That loop needs 14 more bytes of input
/// and room for 259 bytes. So forty more literals `a` follow the copy, and the limit is far off. The third byte has the bit
/// in which the two streams differ. Each of the repeated bytes ends one literal and begins the next.
#[test]
fn a_distance_before_the_start_of_the_data_is_corrupt_in_a_longer_stream_too() {
    const LIMIT: usize = 1000;
    const LITERALS: usize = 40;
    let stream = |third: u8| {
        [
            &[0x4b, 0x04, third][..],
            &[0xc4; LITERALS - 1],
            &[0x44, 0x00],
        ]
        .concat()
    };
    let mut inflater = Inflater::new();
    assert!(inflater.inflate(&deflate(b"hello"), LIMIT).is_ok());
    let (too_far, near_enough) = (stream(0xc2), stream(0x82));
    assert_eq!(
        inflater.inflate(&too_far, LIMIT),
        Err(InflateError::Corrupt)
    );
    // The first literal, the copy of three, and the others.
    let whole = [b'a'; 1 + 3 + LITERALS];
    assert_eq!(inflater.inflate(&near_enough, LIMIT), Ok(&whole[..]));
}

/// How a stream's first block gives its codes: bits 1 and 2 of the first byte.
fn first_block_type(stream: &[u8]) -> u8 {
    stream[0] >> 1 & 3
}

const FIXED_CODES: u8 = 1;
const OWN_CODES: u8 = 2;

#[test]
fn a_block_with_its_own_codes_can_follow_one_with_the_fixed_codes() {
    let data = long_data();
    let own = deflate(&data);
    assert_eq!(first_block_type(&own), OWN_CODES);
    // An empty block with the fixed codes, not the last, is ten bits: 0, then 01 from the lowest bit on, then 0000000 for its
    // end. Four of them are five whole bytes.
    let four_empty_blocks = [0b0000_0010, 0b0000_1000, 0b0010_0000, 0b1000_0000, 0];
    let stream = [&four_empty_blocks[..], &own].concat();
    assert_eq!(first_block_type(&stream), FIXED_CODES);
    assert_eq!(Inflater::new().inflate(&stream, LONG), Ok(&data[..]));
}

#[test]
fn a_stream_with_its_own_codes_can_follow_one_with_the_fixed_codes() {
    let data = long_data();
    let (fixed, own) = (deflate(b"hello"), deflate(&data));
    assert_eq!(first_block_type(&fixed), FIXED_CODES);
    assert_eq!(first_block_type(&own), OWN_CODES);
    let mut inflater = Inflater::new();
    assert_eq!(inflater.inflate(&fixed, LONG), Ok(&b"hello"[..]));
    assert_eq!(inflater.inflate(&own, LONG), Ok(&data[..]));
    assert_eq!(inflater.inflate(&fixed, LONG), Ok(&b"hello"[..]));
}

/// An empty block with codes of its own, of which one is for the block's end and one for a distance, each of one bit. Such
/// a set of codes is not complete, and deflate allows it all the same.
#[test]
fn a_block_can_have_the_code_for_its_end_alone() {
    let stream = [
        0x05, 0xc0, 0x81, 0x00, 0x00, 0x00, 0x00, 0x00, 0x90, 0xff, 0x6b, 0x00,
    ];
    assert_eq!(first_block_type(&stream), OWN_CODES);
    assert_eq!(Inflater::new().inflate(&stream, 100), Ok(&[][..]));
}
