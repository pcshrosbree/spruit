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
