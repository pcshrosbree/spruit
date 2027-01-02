//! Which epoch a message of the hub's has. Whoever gets a wrong one can come back to another history without a sign.

use super::super::reader::{epoch_of, number_and_offset_of};
use super::messages::message_of;

/// Behind the annotations: an empty body.
const BODY: usize = 6;

/// An `int` of one byte.
const SEVEN: &[u8] = &[0x54, 7];

/// The event 6 with these epochs. Then come these bytes, which add so much to the count, and the map's size is out by so much.
fn message(epochs: &[&[u8]], more: &[u8], count: i32, size: i32) -> Vec<u8> {
    let message = message_of(6, 6, "6", epochs);
    let end = message.len() - BODY;
    let mut message = [&message[..end], more, &message[end..]].concat();
    for (place, by) in [(4, size + i32::try_from(more.len()).unwrap()), (8, count)] {
        let field: &mut [u8; 4] = (&mut message[place..place + 4]).try_into().unwrap();
        *field = (i32::from_be_bytes(*field) + by).to_be_bytes();
    }
    message
}

fn without_its_body(mut message: Vec<u8>) -> Vec<u8> {
    message.truncate(message.len() - BODY);
    message
}

#[test]
fn a_sound_epoch_counts() {
    for (message, expected) in [
        (message(&[SEVEN], &[], 0, 0), Some(7)),
        // Another annotation behind it: a symbol, and `true`.
        (message(&[SEVEN], &[0xa3, 1, b'x', 0x41], 2, 0), Some(7)),
        // All of the map is there, and the fault is behind it.
        (without_its_body(message(&[SEVEN], &[], 0, 0)), Some(7)),
        (message(&[], &[], 0, 0), None),
    ] {
        assert_eq!(epoch_of(&message), expected, "{message:02x?}");
    }
}

/// Each of these has the epoch 7 at its place. The number and the offset stand before the fault, so they still count.
#[test]
fn an_epoch_is_missing_if_it_stands_twice_or_if_the_annotations_break_off() {
    for (what, message) in [
        ("twice", message(&[SEVEN, SEVEN], &[], 0, 0)),
        ("two of them", message(&[SEVEN, &[0x54, 8]], &[], 0, 0)),
        (
            "a key without a value",
            message(&[SEVEN], &[0xa3, 1, b'x'], 1, 0),
        ),
        (
            "a value that breaks off",
            without_its_body(message(&[SEVEN], &[0xa3, 1, b'x', 0x81], 2, 0)),
        ),
        (
            "bytes that the count leaves out",
            message(&[SEVEN], &[0x41], 0, 0),
        ),
        (
            "entries that the count announces",
            message(&[SEVEN], &[], 2, 0),
        ),
        (
            "a message that ends before the map does",
            without_its_body(message(&[SEVEN], &[], 0, 1)),
        ),
        (
            "a map that ends before its last entry",
            message(&[SEVEN], &[], 0, -1),
        ),
    ] {
        assert_eq!(epoch_of(&message), None, "{what}");
        assert_eq!(
            number_and_offset_of(&message),
            (Some(6), Some("6")),
            "{what}"
        );
    }
}
