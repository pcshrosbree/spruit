//! Encodes test input by hand, independently of the decoder.

pub(in crate::live) const NULL: &[u8] = &[0x40];
pub(in crate::live) const TRUE: &[u8] = &[0x41];

/// The bytes that these digits stand for. Spaces are for the reader.
pub(in crate::live) fn hex(digits: &str) -> Vec<u8> {
    let digits: Vec<u8> = digits.bytes().filter(|byte| *byte != b' ').collect();
    let (pairs, rest) = digits.as_chunks::<2>();
    assert!(rest.is_empty(), "a digit is missing");
    pairs
        .iter()
        .map(|pair| u8::from_str_radix(std::str::from_utf8(pair).unwrap(), 16).unwrap())
        .collect()
}

pub(in crate::live) fn string(text: &str) -> Vec<u8> {
    short(0xa1, text.as_bytes())
}

pub(in crate::live) fn symbol(name: &str) -> Vec<u8> {
    short(0xa3, name.as_bytes())
}

pub(in crate::live) fn binary(bytes: &[u8]) -> Vec<u8> {
    short(0xa0, bytes)
}

/// A value whose length has one byte.
fn short(code: u8, bytes: &[u8]) -> Vec<u8> {
    [&[code, u8::try_from(bytes.len()).unwrap()], bytes].concat()
}

/// The short form of a list, `c0`, or of a map, `c1`.
pub(in crate::live) fn short_compound(code: u8, values: &[&[u8]]) -> Vec<u8> {
    let inside = values.concat();
    let size = u8::try_from(inside.len() + 1).unwrap();
    let count = u8::try_from(values.len()).unwrap();
    [&[code, size, count], inside.as_slice()].concat()
}

/// The long form: `d0` or `d1`.
pub(in crate::live) fn long_compound(code: u8, values: &[&[u8]]) -> Vec<u8> {
    let inside = values.concat();
    let size = u32::try_from(inside.len() + 4).unwrap().to_be_bytes();
    let count = u32::try_from(values.len()).unwrap().to_be_bytes();
    [&[code], size.as_slice(), &count, &inside].concat()
}

pub(in crate::live) fn list(values: &[&[u8]]) -> Vec<u8> {
    short_compound(0xc0, values)
}

pub(in crate::live) fn map(keys_and_values: &[&[u8]]) -> Vec<u8> {
    short_compound(0xc1, keys_and_values)
}

/// A section with the shortest descriptor, as senders write it.
pub(in crate::live) fn section(code: u8, value: &[u8]) -> Vec<u8> {
    [&[0x00, 0x53, code], value].concat()
}
