//! Makes real Capture files of the small lists. What stands for a missing value and for each fault is said in the README beside the lists, and .NET
//! makes the same files.

use serde_json::value::Index;
use serde_json::{Value, json};

use super::file;
use crate::partition::listed_file::{Answered, Unavailable};

/// The limit on the records of a block for these lists. No list has a block with more events than that.
pub(super) const MOST_RECORDS: u64 = 8;

/// The marker behind the header and behind each block.
const MARKER: &[u8; 16] = b"spruit-test-sync";

const WRONG_MARKER: &[u8; 16] = b"another-sync-mrk";

/// Makes the files of one test. All have the header of the same shared case.
pub(super) struct FileMaker {
    header: Vec<u8>,
}

impl FileMaker {
    pub(super) fn new() -> Self {
        let mut header = file("no-new-start-at-a-damaged-file", "1.avro");
        let end = place_of(MARKER, &header) + MARKER.len();
        header.truncate(end);
        Self { header }
    }

    /// The bytes of a file, or why there are none.
    pub(super) fn make(&self, listed: &Value) -> Result<Vec<u8>, Unavailable> {
        let fault = unless_null(listed, "fault").map(|fault| fault.as_str().unwrap());
        let blocks = listed["blocks"].as_array().unwrap();
        if let Some(why) = fault.and_then(|fault| unavailable(fault, blocks)) {
            return Err(why);
        }
        let mut bytes = self.header.clone();
        for block in blocks {
            add_block(&mut bytes, block.as_array().unwrap(), MARKER);
        }
        match fault {
            Some(fault) => add_fault(&mut bytes, fault, blocks),
            // A header alone would be a file that is cut off.
            None if blocks.is_empty() => add_block(&mut bytes, &[], MARKER),
            None => {}
        }
        Ok(bytes)
    }
}

/// `None` for `null`. A value that is not there at all is a mistake in the list.
pub(super) fn unless_null(from: &Value, key: impl Index) -> Option<&Value> {
    let value = from.get(key).expect("a list says it, if only by null");
    (!value.is_null()).then_some(value)
}

fn unavailable(fault: &str, blocks: &[Value]) -> Option<Unavailable> {
    let why = match fault {
        "file-gone" => Unavailable::Gone,
        "file-changed" => Unavailable::Changed,
        "file-in-archive-tier" => Unavailable::InArchiveTier,
        "file-refused" => Unavailable::Refused(Answered::default()),
        "not-what-was-asked-for" => Unavailable::NotWhatWasAskedFor(Answered::default()),
        "file-length-unknown" => Unavailable::LengthNotKnown,
        _ => return None,
    };
    assert!(blocks.is_empty(), "nothing of such a file can be read");
    Some(why)
}

fn add_fault(bytes: &mut Vec<u8>, fault: &str, blocks: &[Value]) {
    match fault {
        "bad-sync-marker" => {
            // The block with the wrong marker gives nothing. If its event came out, no list would have the number.
            let nowhere = json!([777_777, 1, "nowhere"]);
            add_block(bytes, &[nowhere], WRONG_MARKER);
        }
        "limit-exceeded" => {
            let many = (0..=MOST_RECORDS).map(|number| json!([number, 1, "many"]));
            add_block(bytes, &many.collect::<Vec<_>>(), MARKER);
        }
        "unsupported-codec" => {
            assert!(blocks.is_empty(), "a codec is refused before any block");
            // The key, the length of the value in Avro's form, and the value.
            let codec = b"avro.codec\x08null";
            let place = place_of(codec, bytes);
            for (byte, other) in bytes.iter_mut().skip(place).zip(*b"avro.codec\x08lzma") {
                *byte = other;
            }
        }
        other => panic!("{other}"),
    }
}

fn place_of<const LENGTH: usize>(part: &[u8; LENGTH], bytes: &[u8]) -> usize {
    let mut parts = bytes.array_windows();
    parts.position(|other| other == part).unwrap()
}

/// Each event is its number, its time in milliseconds since 1970, and its offset.
fn add_block(bytes: &mut Vec<u8>, events: &[Value], marker: &[u8]) {
    let mut records = Vec::new();
    for event in events {
        add_number(&mut records, event[0].as_i64().unwrap());
        // An empty offset cannot be used.
        let offset = unless_null(event, 2).map_or("", |offset| offset.as_str().unwrap());
        add_text(&mut records, offset);
        // Spruit does not use the time in this field.
        add_text(&mut records, "12/17/2026 10:21:14 PM");
        if let Some(time) = unless_null(event, 1) {
            add_number(&mut records, 1);
            add_text(&mut records, "x-opt-enqueued-time");
            // The first type that such a value can have is a number.
            add_number(&mut records, 0);
            add_number(&mut records, time.as_i64().unwrap());
        }
        // The end of the system properties, no application properties, and a body of one byte.
        records.extend([0, 0, 2, 2, b'b']);
    }
    add_length(bytes, events.len());
    add_length(bytes, records.len());
    bytes.extend(records);
    bytes.extend(marker);
}

fn add_text(bytes: &mut Vec<u8>, text: &str) {
    add_length(bytes, text.len());
    bytes.extend(text.as_bytes());
}

fn add_length(bytes: &mut Vec<u8>, length: usize) {
    add_number(bytes, i64::try_from(length).unwrap());
}

/// Avro's form of a number: the sign in the lowest bit, then seven bits in each byte, the lowest first.
fn add_number(bytes: &mut Vec<u8>, number: i64) {
    let mut rest = ((number << 1) ^ (number >> 63)).cast_unsigned();
    while rest >= 0x80 {
        bytes.push(u8::try_from(rest & 0x7f).unwrap() | 0x80);
        rest >>= 7;
    }
    bytes.push(u8::try_from(rest).unwrap());
}
