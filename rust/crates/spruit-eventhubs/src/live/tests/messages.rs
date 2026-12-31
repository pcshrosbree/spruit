//! Whole messages for the tests of a read, made without the code under test.

use super::bytes::hex;

/// The time of the event with this number, in milliseconds.
pub(crate) const fn time_of(number: i64) -> i64 {
    1_000_000 + number
}

/// A message whose offset is its number, as the standard writes it. The number and the time are `long`s of eight bytes.
pub(crate) fn message(number: i64) -> Vec<u8> {
    message_with(number, time_of(number), &format!("{number}"))
}

pub(crate) fn message_with(number: i64, time: i64, offset: &str) -> Vec<u8> {
    let entry = |name: &str, value: Vec<u8>| {
        let mut entry = vec![0xa3, u8::try_from(name.len()).unwrap()];
        entry.extend(name.as_bytes());
        entry.extend(value);
        entry
    };
    let long = |code, value: i64| [&[code][..], &value.to_be_bytes()].concat();
    let text = [
        &[0xa1, u8::try_from(offset.len()).unwrap()][..],
        offset.as_bytes(),
    ]
    .concat();
    let entries = [
        entry("x-opt-sequence-number", long(0x81, number)),
        entry("x-opt-offset", text),
        entry("x-opt-enqueued-time", long(0x83, time)),
    ]
    .concat();
    let size = u32::try_from(entries.len() + 4).unwrap();
    [
        &hex("005372d1")[..],
        &size.to_be_bytes(),
        &6_u32.to_be_bytes(),
        &entries,
        &hex("005375a00100"),
    ]
    .concat()
}

/// The same with a byte behind it that begins no section.
pub(crate) fn unreadable(number: i64) -> Vec<u8> {
    [message(number), vec![0xff]].concat()
}

/// The reader knows its number and its time, but not the rest of its place.
pub(crate) fn without_an_offset(number: i64) -> Vec<u8> {
    let mut message = message(number);
    let bytes = message.array_windows::<12>();
    let at = bytes.into_iter().position(|name| name == b"x-opt-offset");
    message[at.unwrap()] = b'y';
    message
}
