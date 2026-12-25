//! A moment in time.

use std::fmt;
use std::io::Write as _;
use std::time::{Duration, SystemTime};

use crate::event::time;

/// A moment in UTC, in whole milliseconds, in the years 1 to 9999.
///
/// It prints as a date and time in UTC, always in the form `2026-12-17T22:21:14.123Z`: four digits for the year and three
/// after the second. So the printed times sort as the times do. A width, a fill, an alignment and a precision work as for a
/// text: `{:>30}` pads it, and `{:.10}` gives the date alone.
///
/// It has a type of its own because [`SystemTime`] cannot hold all of these years on every platform.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct Timestamp(i64);

impl Timestamp {
    /// For a number that is known to be in range.
    pub(crate) fn new(unix_milliseconds: i64) -> Self {
        Self(unix_milliseconds)
    }

    /// The milliseconds since 1970-01-01T00:00:00Z, less than 0 for an earlier time.
    #[must_use]
    pub fn unix_milliseconds(self) -> i64 {
        self.0
    }

    /// The same moment as a [`SystemTime`], or `None` if this platform's cannot hold it. On Windows, that is so before the
    /// year 1601.
    #[must_use]
    pub fn to_system_time(self) -> Option<SystemTime> {
        let distance = Duration::from_millis(self.0.unsigned_abs());
        if self.0 < 0 {
            SystemTime::UNIX_EPOCH.checked_sub(distance)
        } else {
            SystemTime::UNIX_EPOCH.checked_add(distance)
        }
    }
}

impl fmt::Display for Timestamp {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        const LENGTH: usize = "2026-12-17T22:21:14.123Z".len();
        let [year, month, day, hour, minute, second, fraction] = time::date_and_time(self.0);
        // Written here first, since `pad` takes a whole text.
        let mut text = [0; LENGTH];
        let mut rest = text.as_mut_slice();
        write!(
            rest,
            "{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{fraction:03}Z"
        )
        .map_err(|_| fmt::Error)?;
        f.pad(str::from_utf8(&text).map_err(|_| fmt::Error)?)
    }
}

#[cfg(test)]
mod tests {
    use super::{Duration, SystemTime, Timestamp};

    #[test]
    fn a_time_before_1970_is_before_the_epoch() {
        let expected = SystemTime::UNIX_EPOCH.checked_sub(Duration::from_millis(1_500));
        assert_eq!(Timestamp::new(-1_500).to_system_time(), expected);
        assert!(expected.is_some());
    }

    #[test]
    fn a_time_before_1601_is_none_on_windows_alone() {
        let year_1 = Timestamp::new(-62_135_596_800_000).to_system_time();
        let expected = SystemTime::UNIX_EPOCH.checked_sub(Duration::from_secs(62_135_596_800));
        assert_eq!(year_1, expected);
        assert_eq!(year_1.is_none(), cfg!(windows));
    }

    #[test]
    fn a_time_prints_as_a_date_and_time_in_utc() {
        for (milliseconds, printed) in [
            (1_797_546_074_123, "2026-12-17T22:21:14.123Z"),
            (0, "1970-01-01T00:00:00.000Z"),
            (-1, "1969-12-31T23:59:59.999Z"),
            (951_782_400_000, "2000-02-29T00:00:00.000Z"),
            (3_723_004, "1970-01-01T01:02:03.004Z"),
            (-2_203_891_200_001, "1900-02-28T23:59:59.999Z"),
            (-62_135_596_800_000, "0001-01-01T00:00:00.000Z"),
            (253_402_300_799_999, "9999-12-31T23:59:59.999Z"),
        ] {
            assert_eq!(Timestamp::new(milliseconds).to_string(), printed);
        }
    }

    /// The days are counted here from the first one on, with a calendar that shares nothing with the code under test: each day
    /// of the first 400 years, and the first and last day of each month after them.
    #[test]
    fn each_date_prints_as_itself() {
        const DAY: i64 = 86_400_000;
        let mut midnight = -62_135_596_800_000;
        for year in 1..=9999 {
            let leap = (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
            let february = if leap { 29 } else { 28 };
            let lengths = [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
            for (month, length) in (1..).zip(lengths) {
                for day in 1..=length {
                    if year <= 400 || day == 1 || day == length {
                        let printed = Timestamp::new(midnight).to_string();
                        let expected = format!("{year:04}-{month:02}-{day:02}T00:00:00.000Z");
                        assert_eq!(printed, expected);
                    }
                    midnight += DAY;
                }
            }
        }
        assert_eq!(midnight - 1, 253_402_300_799_999, "the last time of all");
    }

    #[test]
    fn a_printed_time_is_padded_to_a_width() {
        let time = Timestamp::new(0);
        assert_eq!(format!("{time:26}|"), "1970-01-01T00:00:00.000Z  |");
        assert_eq!(format!("{time:*>26}"), "**1970-01-01T00:00:00.000Z");
    }

    #[test]
    fn a_printed_time_is_cut_to_a_precision() {
        assert_eq!(format!("{:.10}", Timestamp::new(0)), "1970-01-01");
    }
}
