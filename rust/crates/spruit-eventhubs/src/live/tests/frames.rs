//! Writes the frames of a hub by hand, independently of the code under test.

use super::bytes::{NULL, long_compound, map, string, symbol};

/// What the hub writes into every text that it can fill as it likes.
pub(in crate::live) const SECRET: &str = "made-up-secret";

pub(in crate::live) fn uint(number: u32) -> Vec<u8> {
    [&[0x70][..], &number.to_be_bytes()].concat()
}

pub(in crate::live) fn ushort(number: u16) -> Vec<u8> {
    [&[0x60][..], &number.to_be_bytes()].concat()
}

pub(in crate::live) fn int(number: i32) -> Vec<u8> {
    [&[0x71][..], &number.to_be_bytes()].concat()
}

pub(in crate::live) fn boolean(value: bool) -> Vec<u8> {
    vec![if value { 0x41 } else { 0x42 }]
}

pub(in crate::live) fn described(code: u8, fields: &[&[u8]]) -> Vec<u8> {
    [&[0x00, 0x53, code][..], &long_compound(0xd0, fields)].concat()
}

pub(in crate::live) fn frame(kind: u8, channel: u16, contents: &[u8]) -> Vec<u8> {
    let size = u32::try_from(contents.len() + 8).unwrap().to_be_bytes();
    let [high, low] = channel.to_be_bytes();
    [&size[..], &[2, kind, high, low], contents].concat()
}

pub(in crate::live) fn command(channel: u16, code: u8, fields: &[&[u8]]) -> Vec<u8> {
    frame(0, channel, &described(code, fields))
}

pub(in crate::live) fn ways(names: &[&str]) -> Vec<u8> {
    let names: Vec<u8> = names
        .iter()
        .flat_map(|name| [&[u8::try_from(name.len()).unwrap()], name.as_bytes()].concat())
        .collect();
    let size = u8::try_from(names.len() + 2).unwrap();
    // An array of symbols.
    let array = [&[0xe0, size, 2, 0xa3][..], &names].concat();
    frame(1, 0, &described(0x40, &[&array]))
}

pub(in crate::live) fn outcome(code: u8) -> Vec<u8> {
    frame(1, 0, &described(0x44, &[&[0x50, code]]))
}

pub(in crate::live) fn open_with(largest: u32, highest_channel: u16, time: u32) -> Vec<u8> {
    command(
        0,
        0x10,
        &[
            &string(SECRET),
            NULL,
            &uint(largest),
            &ushort(highest_channel),
            &uint(time),
        ],
    )
}

pub(in crate::live) fn open() -> Vec<u8> {
    open_with(65_536, 4_999, 120_000)
}

pub(in crate::live) fn error(name: &str) -> Vec<u8> {
    described(0x1d, &[&symbol(name), &string(SECRET)])
}

pub(in crate::live) fn answer(question: &str, status: &[u8]) -> Vec<u8> {
    let properties = described(0x73, &[NULL, NULL, NULL, NULL, NULL, &string(question)]);
    let more = map(&[
        &string("status-description"),
        &string(SECRET),
        &string("status-code"),
        status,
    ]);
    [&properties[..], &[0x00, 0x53, 0x74], &more].concat()
}
