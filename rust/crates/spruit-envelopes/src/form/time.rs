//! Times by RFC 3339, section 5.6, in the narrower form that a writer takes.

const LAST_HOUR: u8 = 23;
const LAST_MINUTE: u8 = 59;

/// A second 60 is refused, since no library can know every leap second.
const LAST_SECOND: u8 = 59;

/// Whether a text is a `date-time` with a capital `T`, a capital `Z` if it ends in that letter, and no second 60.
pub(crate) fn is_time(text: &str) -> bool {
    let [
        y1,
        y2,
        y3,
        y4,
        b'-',
        m1,
        m2,
        b'-',
        d1,
        d2,
        b'T',
        hour1,
        hour2,
        b':',
        minute1,
        minute2,
        b':',
        second1,
        second2,
        rest @ ..,
    ] = text.as_bytes()
    else {
        return false;
    };
    let (Some(century), Some(year), Some(month), Some(day)) = (
        two_digits(*y1, *y2),
        two_digits(*y3, *y4),
        two_digits(*m1, *m2),
        two_digits(*d1, *d2),
    ) else {
        return false;
    };
    (1..=days_of(century, year, month)).contains(&day)
        && is_up_to(LAST_HOUR, *hour1, *hour2)
        && is_up_to(LAST_MINUTE, *minute1, *minute2)
        && is_up_to(LAST_SECOND, *second1, *second2)
        && without_fraction(rest).is_some_and(is_offset)
}

/// How many days a month has, and none if there is no such month. The year comes as its first two digits and its last two.
fn days_of(century: u8, year: u8, month: u8) -> u8 {
    // Of the years that end a century, only every fourth is a leap year.
    let is_leap_year = if year == 0 {
        century.is_multiple_of(4)
    } else {
        year.is_multiple_of(4)
    };
    match month {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 if is_leap_year => 29,
        2 => 28,
        _ => 0,
    }
}

/// The value of two digits.
fn two_digits(first: u8, second: u8) -> Option<u8> {
    if !first.is_ascii_digit() || !second.is_ascii_digit() {
        return None;
    }
    // Digits stand from 0x30 on, where the lowest four bits are their value. So this is 99 at most.
    (first & 0xF).checked_mul(10)?.checked_add(second & 0xF)
}

fn is_up_to(last: u8, first: u8, second: u8) -> bool {
    two_digits(first, second).is_some_and(|value| value <= last)
}

/// What is behind the fraction of a second, if there is one. A dot needs a digit behind it.
fn without_fraction(rest: &[u8]) -> Option<&[u8]> {
    let Some(digits) = rest.strip_prefix(b".") else {
        return Some(rest);
    };
    let end = digits.iter().position(|byte| !byte.is_ascii_digit())?;
    let (fraction, behind) = digits.split_at_checked(end)?;
    (!fraction.is_empty()).then_some(behind)
}

/// `Z`, or a sign, hours and minutes.
fn is_offset(text: &[u8]) -> bool {
    match text {
        b"Z" => true,
        [b'+' | b'-', hour1, hour2, b':', minute1, minute2] => {
            is_up_to(LAST_HOUR, *hour1, *hour2) && is_up_to(LAST_MINUTE, *minute1, *minute2)
        }
        _ => false,
    }
}

#[cfg(test)]
mod tests;
