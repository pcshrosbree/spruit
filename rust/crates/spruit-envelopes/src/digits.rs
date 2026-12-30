//! Numbers as texts. Each form is compared byte by byte (ENV-2), so that one value has one text.

/// How many digits a number has in `spruitnumber` and `spruitconfirmed`.
const PADDED: usize = 20;

/// A number in the form of `spruitnumber`: 20 digits with leading zeros. `None` also for a number above [`i64::MAX`].
pub(crate) fn padded(text: &str) -> Option<i64> {
    if text.len() != PADDED {
        return None;
    }
    decimal(text)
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

#[cfg(test)]
mod tests;
