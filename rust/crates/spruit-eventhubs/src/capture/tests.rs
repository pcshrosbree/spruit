//! Tests of the values, the map blocks and the header, and what writes their input. The tests of an order
//! break two rules at once, on purpose; the others break one at most.

mod header;
mod map_blocks;
mod shared_cases;
mod values;

use super::header::SYNC_BYTES;

const MAGIC: &[u8] = b"Obj\x01";
const SYNC: [u8; SYNC_BYTES] = *b"spruit-sync-mark";
const SCHEMA_KEY: &[u8] = b"avro.schema";
const CODEC_KEY: &[u8] = b"avro.codec";
/// The end of a map: a block of no entries.
const END: u8 = 0;

/// The bits of value in each byte of a number, and the bit that says that another byte follows.
const VALUE_BITS: u32 = 7;
const VALUE: u64 = 0x7f;
const MORE: u8 = 0x80;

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

fn count(of: usize) -> i64 {
    i64::try_from(of).unwrap()
}

/// A length and the bytes: an Avro string or byte string.
fn sized(bytes: &[u8]) -> Vec<u8> {
    [long(count(bytes.len())), bytes.to_vec()].concat()
}

fn entry(key: &[u8], value: &[u8]) -> Vec<u8> {
    [sized(key), sized(value)].concat()
}

/// A header with these metadata entries in one map block, or in none if there are none.
fn header(entries: &[Vec<u8>]) -> Vec<u8> {
    let mut bytes = MAGIC.to_vec();
    if !entries.is_empty() {
        bytes.extend(long(count(entries.len())));
        bytes.extend(entries.concat());
    }
    bytes.push(END);
    bytes.extend(SYNC);
    bytes
}
