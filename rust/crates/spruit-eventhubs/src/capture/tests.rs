//! Tests of the decoder, and what writes their input. The tests of an order break two rules at once, on purpose, and the
//! property tests damage their input at random. The others break one rule at most.

mod batch;
mod blocks;
mod format_error;
mod header;
mod inflate;
mod inflate_codes;
mod json;
mod map_blocks;
mod pieces;
mod reader;
mod schema;
mod shared_cases;
pub(crate) mod stored;
mod values;

use std::fmt::Debug;

use miniz_oxide::deflate::compress_to_vec;

use super::header::SYNC_BYTES;
use super::pieces::Pieces;

const MAGIC: &[u8] = b"Obj\x01";
const SYNC: [u8; SYNC_BYTES] = *b"spruit-sync-mark";
pub(crate) const SCHEMA_KEY: &[u8] = b"avro.schema";
pub(crate) const CODEC_KEY: &[u8] = b"avro.codec";
/// The end of a map: a block of no entries.
const END: u8 = 0;

/// The bits of value in each byte of a number, and the bit that says that another byte follows.
const VALUE_BITS: u32 = 7;
const VALUE: u64 = 0x7f;
const MORE: u8 = 0x80;

/// The three sources of `testdata/capture/README.md`: memory, one that brings only what it is asked for, and one that
/// reads ahead.
fn sources(file: &[u8]) -> [Pieces<'_>; 3] {
    const AHEAD: usize = 100;
    [
        Pieces::whole(file),
        Pieces::arriving(file, 0),
        Pieces::arriving(file, AHEAD),
    ]
}

/// What all three sources gave.
fn same<T: PartialEq + Debug>([memory, exact, ahead]: [T; 3]) -> T {
    assert_eq!(exact, memory, "only what was asked for");
    assert_eq!(ahead, memory, "read ahead");
    memory
}

/// Zigzag-encodes a `long` in as few bytes as it takes.
fn long(value: i64) -> Vec<u8> {
    let sign = value >> (i64::BITS - 1);
    let mut rest = ((value << 1) ^ sign).cast_unsigned();
    let mut bytes = Vec::new();
    while rest > VALUE {
        bytes.push(u8::try_from(rest & VALUE).unwrap() | MORE);
        rest >>= VALUE_BITS;
    }
    bytes.push(u8::try_from(rest).unwrap());
    bytes
}

pub(crate) fn count(of: usize) -> i64 {
    i64::try_from(of).unwrap()
}

/// A length and the bytes: an Avro string or byte string.
fn sized(bytes: &[u8]) -> Vec<u8> {
    [long(count(bytes.len())), bytes.to_vec()].concat()
}

/// `data` as one raw deflate stream.
pub(crate) fn deflate(data: &[u8]) -> Vec<u8> {
    const USUAL_LEVEL: u8 = 6;
    compress_to_vec(data, USUAL_LEVEL)
}

/// A block that claims `count` records, with `data` as it is stored.
pub(crate) fn block(records: i64, data: &[u8]) -> Vec<u8> {
    [long(records), sized(data), SYNC.to_vec()].concat()
}

/// A header with this codec, then the blocks. The schema is not looked at.
fn file(codec: &[u8], blocks: &[Vec<u8>]) -> Vec<u8> {
    let header = header(&[entry(SCHEMA_KEY, b"{}"), entry(CODEC_KEY, codec)]);
    [header, blocks.concat()].concat()
}

pub(crate) fn entry(key: &[u8], value: &[u8]) -> Vec<u8> {
    [sized(key), sized(value)].concat()
}

/// A header with these metadata entries in one map block, or in none if there are none.
pub(crate) fn header(entries: &[Vec<u8>]) -> Vec<u8> {
    let mut bytes = MAGIC.to_vec();
    if !entries.is_empty() {
        bytes.extend(long(count(entries.len())));
        bytes.extend(entries.concat());
    }
    bytes.push(END);
    bytes.extend(SYNC);
    bytes
}
