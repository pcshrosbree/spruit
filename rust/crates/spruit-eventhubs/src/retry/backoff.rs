//! The waits between the tries of a request, as decisions 0093 (points 5 to 7) and 0094 (points 4 to 9) have them.

use std::collections::hash_map::RandomState;
use std::fmt;
use std::hash::{BuildHasher, Hasher};
use std::time::Duration;

use super::RetryContext;

/// What a last try should have before the limit.
const FOR_LAST_TRY: Duration = Duration::from_secs(10);

/// With less than this for the wait itself, a wait is not shortened: tries would follow each other at once.
const LEAST_WHEN_SHORTENED: Duration = Duration::from_millis(500);

/// So many steps take a nanosecond to the longest time, by doubling and by adding the two before. More change nothing.
const MOST_STEPS: u64 = 150;

/// Each way to make one gives a ceiling. The wait is first drawn at random, between half of the ceiling and the whole. What storage
/// asks for, and the time that is left, can then change it.
///
/// It keeps nothing of a request, so any number of threads can use one at once.
#[derive(Debug)]
pub(crate) struct Backoff {
    ceiling: Ceiling,
    /// No ceiling is longer.
    longest: Duration,
}

/// Where the ceilings come from.
enum Ceiling {
    /// It doubles with each failed try. This is the first one.
    Exponential(Duration),
    /// The multiples of this unit are 1, 1, 2, 3, 5 and so on, each the sum of the two before it.
    Fibonacci(Duration),
    /// The program's function gives it.
    Function(Box<dyn Fn(&RetryContext) -> Duration + Send + Sync>),
}

impl fmt::Debug for Ceiling {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Exponential(first) => f.debug_tuple("Exponential").field(first).finish(),
            Self::Fibonacci(unit) => f.debug_tuple("Fibonacci").field(unit).finish(),
            Self::Function(_) => f.debug_tuple("Function").finish_non_exhaustive(),
        }
    }
}

impl Default for Backoff {
    /// The one that Spruit uses if the program gives no other: 1 second at first, and 30 at most.
    fn default() -> Self {
        Self::exponential(Duration::from_secs(1), Duration::from_secs(30))
    }
}

impl Backoff {
    pub(super) fn exponential(first: Duration, longest: Duration) -> Self {
        Self {
            ceiling: Ceiling::Exponential(first),
            longest,
        }
    }

    pub(super) fn fibonacci(unit: Duration, longest: Duration) -> Self {
        Self {
            ceiling: Ceiling::Fibonacci(unit),
            longest,
        }
    }

    /// The function is asked once for each wait.
    pub(super) fn from_fn(
        function: impl Fn(&RetryContext) -> Duration + Send + Sync + 'static,
        longest: Duration,
    ) -> Self {
        Self {
            ceiling: Ceiling::Function(Box::new(function)),
            longest,
        }
    }

    /// How long to wait before the next try. It can be too long for the time that is left. Then the request has failed, which is for
    /// the caller to see.
    pub(super) fn wait_before(&self, next: &RetryContext) -> Duration {
        self.wait_with(next, draw(), draw())
    }

    /// The same with given random numbers, each from the whole range of its type. `less` says how much shorter than the ceiling the
    /// wait is: with 0, it is the ceiling. `more` says how much longer than storage's own wait it is, if that one counts: with 0, it
    /// is that wait.
    pub(super) fn wait_with(&self, next: &RetryContext, less: u32, more: u32) -> Duration {
        if next.failed_tries == 0 {
            return Duration::ZERO;
        }
        let ceiling = match &self.ceiling {
            Ceiling::Exponential(first) => doubled(*first, next.failed_tries),
            Ceiling::Fibonacci(unit) => summed(*unit, next.failed_tries),
            Ceiling::Function(function) => function(next),
        }
        .min(self.longest);
        let mut wait = ceiling.saturating_sub(part_of(share(ceiling, 2), less));
        let requested = next.requested_wait.unwrap_or(Duration::ZERO);
        // How long a wait can be so that the last try has its time. `None` if there is no limit.
        let room = next.time_left.map(|left| left.saturating_sub(FOR_LAST_TRY));
        if requested > wait {
            let fifth = share(requested, 5);
            let most = room.map_or(fifth, |room| fifth.min(room.saturating_sub(requested)));
            wait = requested.saturating_add(part_of(most, more));
        }
        match room {
            Some(room) if room >= LEAST_WHEN_SHORTENED && wait > room => room.max(requested),
            _ => wait,
        }
    }
}

/// `first`, doubled after each failed try but the first one. It stops at the longest time that there is.
fn doubled(first: Duration, failed_tries: u64) -> Duration {
    (1..failed_tries.min(MOST_STEPS)).fold(first, |now, _| now.saturating_mul(2))
}

/// `unit` times the Fibonacci number with this place. It stops at the longest time that there is.
fn summed(unit: Duration, place: u64) -> Duration {
    let (_, sum) = (1..place.min(MOST_STEPS)).fold((Duration::ZERO, unit), |(before, now), _| {
        (now, before.saturating_add(now))
    });
    sum
}

/// One of so many equal parts.
fn share(whole: Duration, parts: u32) -> Duration {
    whole.checked_div(parts).unwrap_or_default()
}

/// From nothing to `whole`, which is half of the longest time at most.
pub(crate) fn part_of(whole: Duration, draw: u32) -> Duration {
    // The product has 126 bits at most. What is left of it is no more than `whole`.
    let product = whole
        .as_nanos()
        .saturating_add(1)
        .saturating_mul(u128::from(draw));
    Duration::from_nanos_u128(product >> u32::BITS)
}

/// A number that differs from call to call, since each `RandomState` hashes in another way. That is enough to keep requests from coming
/// at the same moment. Nothing secret depends on it.
pub(crate) fn draw() -> u32 {
    let bits = RandomState::new().build_hasher().finish() >> u32::BITS;
    u32::try_from(bits).unwrap_or(u32::MAX)
}
