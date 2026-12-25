//! A moment in time.

use std::time::{Duration, SystemTime};

/// A moment in UTC, in whole milliseconds, in the years 1 to 9999.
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
}
