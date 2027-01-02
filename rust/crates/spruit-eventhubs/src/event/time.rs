//! Times, as milliseconds since 1970-01-01T00:00:00Z.

#[cfg(any(test, feature = "storage"))]
use std::time::SystemTime;

/// 0001-01-01T00:00:00.000Z.
pub(crate) const FIRST: i64 = -62_135_596_800_000;
/// 9999-12-31T23:59:59.999Z.
const LAST: i64 = 253_402_300_799_999;

const DAYS_BEFORE_1970: i64 = 719_162;
const MILLISECONDS_IN_A_SECOND: i64 = 1000;
#[cfg(any(test, feature = "storage"))]
const NANOSECONDS_IN_A_MILLISECOND: u128 = 1_000_000;
const SECONDS_IN_A_MINUTE: i64 = 60;
const MINUTES_IN_AN_HOUR: i64 = 60;
const HOURS_IN_A_DAY: i64 = 24;
const DAYS_IN_A_YEAR: i64 = 365;
const FEBRUARY: i64 = 2;

/// Whether the time lies in the years 1 to 9999.
pub(crate) fn in_range(milliseconds: i64) -> bool {
    (FIRST..=LAST).contains(&milliseconds)
}

/// In milliseconds since 1970, or the greatest or least number if it is beyond those. No event has such a time.
#[cfg(any(test, feature = "storage"))]
pub(crate) fn rounded_up(time: SystemTime) -> i64 {
    match time.duration_since(SystemTime::UNIX_EPOCH) {
        Ok(after) => i64::try_from(after.as_nanos().div_ceil(NANOSECONDS_IN_A_MILLISECOND))
            .unwrap_or(i64::MAX),
        // Rounded towards 1970, which is up.
        Err(before) => {
            i64::try_from(before.duration().as_millis()).map_or(i64::MIN, i64::wrapping_neg)
        }
    }
}

/// The time that a text such as `2026-12-20T10:00:00.1230000Z` gives. The form is exact: seven digits after the second,
/// of which the last four are zeros (EVENT-10). `None` for any other text, and for a date or time that does not exist.
pub(crate) fn parse(text: &str) -> Option<i64> {
    let [
        y1,
        y2,
        y3,
        y4,
        b'-',
        mo1,
        mo2,
        b'-',
        d1,
        d2,
        b'T',
        h1,
        h2,
        b':',
        mi1,
        mi2,
        b':',
        s1,
        s2,
        b'.',
        f1,
        f2,
        f3,
        b'0',
        b'0',
        b'0',
        b'0',
        b'Z',
    ] = *text.as_bytes()
    else {
        return None;
    };
    let (year, month, day) = (
        number(&[y1, y2, y3, y4])?,
        number(&[mo1, mo2])?,
        number(&[d1, d2])?,
    );
    let (hour, minute, second) = (number(&[h1, h2])?, number(&[mi1, mi2])?, number(&[s1, s2])?);
    let exists = year > 0
        && (1..=days_in_month(year, month)?).contains(&day)
        && hour < HOURS_IN_A_DAY
        && minute < MINUTES_IN_AN_HOUR
        && second < SECONDS_IN_A_MINUTE;
    if !exists {
        return None;
    }
    Some(milliseconds(
        days_before(year, month, day),
        [hour, minute, second, number(&[f1, f2, f3])?],
    ))
}

/// The year, month, day, hour, minute, second and millisecond of a time in the years 1 to 9999.
#[expect(
    clippy::arithmetic_side_effects,
    reason = "the days are fewer than four million, and every divisor is a constant"
)]
pub(crate) fn date_and_time(milliseconds: i64) -> [i64; 7] {
    let seconds = milliseconds.div_euclid(MILLISECONDS_IN_A_SECOND);
    let minutes = seconds.div_euclid(SECONDS_IN_A_MINUTE);
    let hours = minutes.div_euclid(MINUTES_IN_AN_HOUR);
    let days = hours.div_euclid(HOURS_IN_A_DAY) + DAYS_BEFORE_1970;
    let [year, month, day] = date(days);
    [
        year,
        month,
        day,
        hours.rem_euclid(HOURS_IN_A_DAY),
        minutes.rem_euclid(MINUTES_IN_AN_HOUR),
        seconds.rem_euclid(SECONDS_IN_A_MINUTE),
        milliseconds.rem_euclid(MILLISECONDS_IN_A_SECOND),
    ]
}

/// The date that is so many days after 0001-01-01.
#[expect(
    clippy::arithmetic_side_effects,
    reason = "the days are fewer than four million"
)]
fn date(days: i64) -> [i64; 3] {
    const YEARS_IN_A_CYCLE: i64 = 400;
    const DAYS_IN_A_CYCLE: i64 = 146_097;
    // By the length of an average year. The years before any date are at most 0.72 days longer than so many average ones, and
    // at most 1.48 days shorter. So this is never one too many, and at most one too few.
    let mut year = days * YEARS_IN_A_CYCLE / DAYS_IN_A_CYCLE + 1;
    if days >= days_before(year + 1, 1, 1) {
        year += 1;
    }
    let mut month = 1;
    let mut day = days - days_before(year, 1, 1) + 1;
    while let Some(length) = days_in_month(year, month)
        && day > length
    {
        day -= length;
        month += 1;
    }
    [year, month, day]
}

/// The number that these digits write. `None` if one is not an ASCII digit.
fn number(digits: &[u8]) -> Option<i64> {
    const BASE: i64 = 10;
    digits.iter().try_fold(0_i64, |value, digit| {
        let digit = digit.is_ascii_digit().then(|| digit.wrapping_sub(b'0'))?;
        value.checked_mul(BASE)?.checked_add(digit.into())
    })
}

fn is_leap(year: i64) -> bool {
    const FOUR: i64 = 4;
    const CENTURY: i64 = 100;
    const FOUR_CENTURIES: i64 = 400;
    let divides = |by: i64| year.checked_rem(by) == Some(0);
    divides(FOUR) && (!divides(CENTURY) || divides(FOUR_CENTURIES))
}

/// `None` for a month that does not exist.
fn days_in_month(year: i64, month: i64) -> Option<i64> {
    const LEAP_FEBRUARY: i64 = 29;
    const LENGTHS: [i64; 12] = [31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    if month == FEBRUARY && is_leap(year) {
        return Some(LEAP_FEBRUARY);
    }
    let index = usize::try_from(month.checked_sub(1)?).ok()?;
    LENGTHS.get(index).copied()
}

/// The days from 0001-01-01 to this date, which exists.
#[expect(
    clippy::arithmetic_side_effects,
    reason = "a year is at most 10,000 and a month has at most two digits"
)]
fn days_before(year: i64, month: i64, day: i64) -> i64 {
    let whole = year - 1;
    let leap_days = whole / 4 - whole / 100 + whole / 400;
    let months: i64 = (1..month)
        .filter_map(|earlier| days_in_month(year, earlier))
        .sum();
    whole * DAYS_IN_A_YEAR + leap_days + months + day - 1
}

#[expect(
    clippy::arithmetic_side_effects,
    reason = "the days are fewer than four million, and the rest is less than a day"
)]
fn milliseconds(days: i64, [hour, minute, second, fraction]: [i64; 4]) -> i64 {
    let hours = (days - DAYS_BEFORE_1970) * HOURS_IN_A_DAY + hour;
    let seconds = (hours * MINUTES_IN_AN_HOUR + minute) * SECONDS_IN_A_MINUTE + second;
    seconds * MILLISECONDS_IN_A_SECOND + fraction
}

#[cfg(test)]
#[allow(
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests {
    use std::time::Duration;

    use super::*;

    #[test]
    fn a_time_is_rounded_up_to_a_whole_millisecond_on_both_sides_of_1970() {
        let after = |nanoseconds| SystemTime::UNIX_EPOCH + Duration::from_nanos(nanoseconds);
        let before = |nanoseconds| SystemTime::UNIX_EPOCH - Duration::from_nanos(nanoseconds);

        assert_eq!(rounded_up(after(0)), 0);
        // Windows counts in steps of 100 nanoseconds.
        assert_eq!(rounded_up(after(100)), 1);
        assert_eq!(rounded_up(after(1_000_000)), 1);
        assert_eq!(rounded_up(after(1_000_100)), 2);
        assert_eq!(rounded_up(before(100)), 0);
        assert_eq!(rounded_up(before(1_000_000)), -1);
        assert_eq!(rounded_up(before(1_999_900)), -1);
    }
}
