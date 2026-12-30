//! The check value of an event (ENV-5).

use crate::EnvelopeFailure;
use crate::crc32c::Crc32c;
use crate::digits;
use crate::field::{
    CLOSING, CONFIRMED, Covered, ENDED, Field, ID, NUMBER, PARTITION_KEY, RUN, SOURCE, Texts,
};
use crate::short_text::ShortText;

/// What a check value of this version of the format begins with.
const VERSION: &str = "1-";

/// The first line of what the checksum is taken over.
const VERSION_LINE: &[u8] = b"1\n";

/// How many digits stand behind the version.
const DIGITS: usize = 8;

/// How many characters a check value has.
pub(crate) const LENGTH: usize = VERSION.len() + DIGITS;

/// Compares the event's check value with the one that its fields give.
pub(crate) fn compare(texts: &Texts<'_>) -> Result<(), EnvelopeFailure> {
    let Some(digits) = texts.check.strip_prefix(VERSION) else {
        return Err(EnvelopeFailure::UnknownVersion);
    };
    if digits.len() != DIGITS
        || digits::small_hexadecimal(digits) != Some(checksum(&texts.covered).into())
    {
        return Err(EnvelopeFailure::WrongCheckValue);
    }
    Ok(())
}

/// The check value that the fields give.
pub(crate) fn of(covered: &Covered<'_>) -> ShortText<LENGTH> {
    let digits = digits::to_small_hexadecimal::<DIGITS>(checksum(covered).into());
    ShortText::joined(&[VERSION, digits.as_str()])
}

/// The checksum over one line for each covered field that is there, in the order of ENV-5.
fn checksum(covered: &Covered<'_>) -> u32 {
    let lines = [
        (SOURCE, Some(covered.source)),
        (ID, Some(covered.id)),
        (NUMBER, Some(covered.number)),
        (PARTITION_KEY, covered.partition_key),
        (RUN, Some(covered.run)),
        (CONFIRMED, Some(covered.confirmed)),
        (ENDED, covered.ended),
        (CLOSING, covered.closing),
    ];
    let mut crc = Crc32c::new();
    crc.add(VERSION_LINE);
    for (field, value) in lines {
        if let Some(value) = value {
            add_line(&mut crc, &field, value);
        }
    }
    crc.value()
}

/// The length comes before the value, so that a character can't move from one field to the next unnoticed.
fn add_line(crc: &mut Crc32c, field: &Field, value: &str) {
    crc.add(field.name.as_bytes());
    crc.add(b":");
    add_number(crc, value.len());
    crc.add(b":");
    crc.add(value.as_bytes());
    crc.add(b"\n");
}

/// Adds the decimal digits of a number, without leading zeros. It calls itself once for each further digit, so 19 times at most.
fn add_number(crc: &mut Crc32c, number: usize) {
    if number >= 10 {
        add_number(crc, number / 10);
    }
    let [digit, ..] = (number % 10).to_le_bytes();
    // The digits stand from 0x30 on, where the lowest four bits are free.
    crc.add(&[b'0' | digit]);
}
