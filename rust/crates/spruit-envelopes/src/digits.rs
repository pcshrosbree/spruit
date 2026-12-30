//! Numbers as texts. Each form is compared byte by byte (ENV-2), so that one value has one text.

use crate::short_text::ShortText;

/// How many digits a number has in `spruitnumber` and `spruitconfirmed`.
pub(crate) const PADDED: usize = 20;

/// A number in the form of `spruitnumber`: 20 digits with leading zeros. `None` also for a number above [`i64::MAX`].
pub(crate) fn padded(text: &str) -> Option<i64> {
    if text.len() != PADDED {
        return None;
    }
    decimal(text)
}

/// The text that [`padded`] reads. No number of an event is negative, and a sign would be lost.
pub(crate) fn to_padded(number: i64) -> ShortText<PADDED> {
    let mut rest = number.unsigned_abs();
    ShortText::from_last(|| {
        let [digit, ..] = (rest % 10).to_le_bytes();
        rest /= 10;
        digit
    })
}

/// A number in the form that `spruitended` has: no leading zero, and `0` for zero itself. `None` also for a number above [`i64::MAX`].
pub(crate) fn plain(text: &str) -> Option<i64> {
    if text.len() > 1 && text.starts_with('0') {
        return None;
    }
    decimal(text)
}

/// One digit or more, and nothing else. The library's own function would also take a sign.
fn decimal(text: &str) -> Option<i64> {
    if !text.bytes().all(|byte| byte.is_ascii_digit()) {
        return None;
    }
    text.parse().ok()
}

/// The value of hexadecimal digits in small letters. The caller has checked that there are 32 at most: the bits of more would be lost.
pub(crate) fn small_hexadecimal(text: &str) -> Option<u128> {
    text.bytes().try_fold(0, |value, byte| {
        if byte.is_ascii_uppercase() {
            return None;
        }
        let digit = char::from(byte).to_digit(16)?;
        Some((value << 4) | u128::from(digit))
    })
}

/// The lowest `N` hexadecimal digits of a value, in small letters.
pub(crate) fn to_small_hexadecimal<const N: usize>(value: u128) -> ShortText<N> {
    let mut rest = value;
    ShortText::from_last(|| {
        let [lowest, ..] = rest.to_le_bytes();
        rest >>= 4;
        lowest & 0xF
    })
}

#[cfg(test)]
mod tests;
