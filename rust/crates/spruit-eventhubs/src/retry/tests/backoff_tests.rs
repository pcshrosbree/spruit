//! How long Spruit waits before the next try. The numbers in the tables are those of decisions 0093 and 0094.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use proptest::option;
use proptest::prelude::*;

use crate::retry::backoff::Backoff;
use crate::retry::{RequestKind, RetryContext};

const MOST: u32 = u32::MAX;
const HALF: u32 = 1 << 31;
const DAY: Duration = Duration::from_hours(24);

fn after(
    failed_tries: u64,
    time_left: Option<Duration>,
    requested_wait: Option<Duration>,
) -> RetryContext {
    RetryContext {
        request_number: 1,
        kind: RequestKind::ReadFile,
        failed_tries,
        last_failure: None,
        http_status: None,
        elapsed: Duration::ZERO,
        time_left,
        requested_wait,
    }
}

fn tenths(count: u64) -> Duration {
    Duration::from_millis(100 * count)
}

fn seconds(count: u64) -> Duration {
    Duration::from_secs(count)
}

/// With a draw of 0, the wait is the ceiling.
fn ceiling_after(backoff: &Backoff, failed_tries: u64) -> Duration {
    backoff.wait_with(&after(failed_tries, None, None), 0, 0)
}

fn is_about(found: Duration, expected: Duration) -> bool {
    found.abs_diff(expected) < Duration::from_micros(1)
}

#[test]
fn the_default_doubles_up_to_thirty_seconds() {
    for (failed_tries, expected) in [
        (1, 1),
        (2, 2),
        (3, 4),
        (4, 8),
        (5, 16),
        (6, 30),
        (7, 30),
        (63, 30),
        (64, 30),
        (65, 30),
        (u64::from(u32::MAX) + 1, 30),
        (u64::MAX, 30),
    ] {
        let found = ceiling_after(&Backoff::default(), failed_tries);
        assert_eq!(found, seconds(expected), "{failed_tries}");
    }
}

#[test]
fn fibonacci_adds_the_two_before() {
    let backoff = Backoff::fibonacci(tenths(2), seconds(20));
    for (failed_tries, expected) in [
        (1, 2),
        (2, 2),
        (3, 4),
        (4, 6),
        (5, 10),
        (6, 16),
        (7, 26),
        (8, 42),
        (9, 68),
        (10, 110),
        (11, 178),
        (12, 200),
        (13, 200),
        (u64::from(u32::MAX) + 1, 200),
        (u64::MAX, 200),
    ] {
        let found = ceiling_after(&backoff, failed_tries);
        assert_eq!(found, tenths(expected), "{failed_tries}");
    }
}

/// The longest time of the type is allowed too, and no ceiling goes beyond it or below the one before.
#[test]
fn up_to_the_longest_time_of_all_nothing_overflows() {
    let least = Duration::from_nanos(1);
    for backoff in [
        Backoff::exponential(least, Duration::MAX),
        Backoff::fibonacci(least, Duration::MAX),
    ] {
        let mut before = Duration::ZERO;
        for failed_tries in 1..=200 {
            let ceiling = ceiling_after(&backoff, failed_tries);
            assert!(ceiling >= before, "{backoff:?} {failed_tries}");
            before = ceiling;
        }
        assert_eq!(before, Duration::MAX, "{backoff:?}");
    }
}

/// 2 to the power of 93 nanoseconds is the last power of two that a time can hold.
#[test]
fn the_last_doubling_is_still_counted() {
    let backoff = Backoff::exponential(Duration::from_nanos(1), Duration::MAX);
    assert_eq!(ceiling_after(&backoff, 94).as_nanos(), 1 << 93);
}

#[test]
fn a_first_time_over_the_longest_is_cut_to_that() {
    for backoff in [
        Backoff::exponential(seconds(5), seconds(3)),
        Backoff::fibonacci(seconds(5), seconds(3)),
        Backoff::from_fn(|_| seconds(5), seconds(3)),
    ] {
        for failed_tries in [1, 2, 40] {
            assert_eq!(
                ceiling_after(&backoff, failed_tries),
                seconds(3),
                "{backoff:?}"
            );
        }
    }
}

#[test]
fn with_a_zero_the_wait_is_zero_and_still_keeps_to_storage() {
    for backoff in [
        Backoff::exponential(Duration::ZERO, DAY),
        Backoff::exponential(DAY, Duration::ZERO),
        Backoff::fibonacci(Duration::ZERO, DAY),
        Backoff::fibonacci(DAY, Duration::ZERO),
        Backoff::from_fn(|_| Duration::ZERO, DAY),
    ] {
        for failed_tries in [1, 2, u64::MAX] {
            let alone = after(failed_tries, None, None);
            assert_eq!(backoff.wait_with(&alone, MOST, MOST), Duration::ZERO);
            let asked = after(failed_tries, None, Some(seconds(3)));
            assert_eq!(backoff.wait_with(&asked, MOST, 0), seconds(3));
        }
    }
}

#[test]
fn a_draw_gives_half_of_the_ceiling_to_the_whole() {
    for (less, expected) in [(0, 8), (HALF, 6), (MOST, 4)] {
        let found = Backoff::default().wait_with(&after(4, None, None), less, 0);
        assert!(is_about(found, seconds(expected)), "{less}: {found:?}");
    }
}

/// The table of decision 0093, point 6, in tenths of a second. Where the request fails there, the wait does not end before the limit.
#[test]
fn near_the_limit_a_wait_leaves_ten_seconds_if_it_can() {
    let backoff = Backoff::from_fn(|_| seconds(28), seconds(30));
    for (left, requested, expected) in [
        (320, None, 220),
        (250, None, 150),
        (250, Some(120), 150),
        (250, Some(180), 180),
        (250, Some(250), 250),
        (105, None, 5),
        (104, None, 280),
        (100, None, 280),
        (1000, Some(280), 280),
        (80, Some(50), 280),
        (380, None, 280),
        (379, None, 279),
    ] {
        let next = after(1, Some(tenths(left)), requested.map(tenths));
        assert_eq!(
            backoff.wait_with(&next, 0, 0),
            tenths(expected),
            "{left} {requested:?}"
        );
    }
}

/// To storage's wait, up to a fifth is added, and no more than what still leaves ten seconds.
#[test]
fn a_longer_wait_of_storage_goes_first_with_a_little_more() {
    for (left, more, expected) in [
        (None, 0, 600),
        (None, HALF, 660),
        (None, MOST, 720),
        (Some(82), MOST, 720),
        (Some(75), MOST, 650),
        (Some(75), HALF, 625),
        (Some(70), MOST, 600),
        (Some(65), MOST, 600),
        (Some(5), MOST, 600),
    ] {
        let next = after(9, left.map(seconds), Some(seconds(60)));
        let found = Backoff::default().wait_with(&next, 0, more);
        assert!(
            is_about(found, tenths(expected)),
            "{left:?} {more}: {found:?}"
        );
    }
}

/// A wait of storage that is as long as the one drawn is not longer, so nothing is added.
#[test]
fn a_wait_of_storage_like_the_one_drawn_adds_nothing() {
    let next = after(4, None, Some(seconds(8)));
    assert_eq!(Backoff::default().wait_with(&next, 0, MOST), seconds(8));
}

#[test]
fn the_longest_wait_of_storage_does_not_overflow() {
    let almost = Duration::MAX.saturating_sub(seconds(1));
    let backoff = Backoff::default();
    let alone = after(1, None, Some(almost));
    // The addition is drawn from the whole fifth, and what goes over is cut then.
    assert_eq!(backoff.wait_with(&alone, 0, HALF), Duration::MAX);
    let with_limit = after(1, Some(Duration::MAX), Some(Duration::MAX));
    assert_eq!(backoff.wait_with(&with_limit, 0, MOST), Duration::MAX);
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(10_000))]

    /// What an observer can say of a wait without the rule's own steps, for any times.
    #[test]
    fn any_wait_keeps_what_the_rule_promises(
        failed_tries in 1_u64..=9,
        left in option::of((0_u64..=900).prop_map(tenths)),
        requested in option::of((0_u64..=900).prop_map(tenths)),
        less in any::<u32>(),
        more in any::<u32>(),
    ) {
        let ceiling = seconds(30.min(1 << (failed_tries - 1)));
        let asked = requested.unwrap_or_default();

        let next = after(failed_tries, left, requested);
        let wait = Backoff::default().wait_with(&next, less, more);

        prop_assert!(wait >= asked, "never less than storage asks for");
        prop_assert!(wait >= tenths(5));
        prop_assert!(wait <= ceiling.max(asked + asked / 5));
        if let Some(limit) = left && limit >= tenths(105) && wait > asked {
            prop_assert!(limit.saturating_sub(wait) >= seconds(10));
        }
        if left.is_none_or(|limit| limit >= ceiling + seconds(10)) {
            prop_assert!(wait >= ceiling / 2, "shortened for nothing");
        }
    }
}

/// By chance, this fails less than once in 10 to the power of 40 runs.
#[test]
fn without_given_draws_each_wait_is_drawn_anew() {
    let backoff = Backoff::default();
    let waits_of = |next: RetryContext| -> (Duration, Duration) {
        let waits: Vec<Duration> = (0..1_000).map(|_| backoff.wait_before(&next)).collect();
        (*waits.iter().min().unwrap(), *waits.iter().max().unwrap())
    };

    let (least, most) = waits_of(after(9, None, None));
    assert!(least >= seconds(15) && least < seconds(18), "{least:?}");
    assert!(most <= seconds(30) && most > seconds(27), "{most:?}");

    let (least, most) = waits_of(after(1, None, Some(seconds(60))));
    assert!(least >= seconds(60) && least < tenths(624), "{least:?}");
    assert!(most <= seconds(72) && most > tenths(696), "{most:?}");
}

/// The two draws have nothing to do with each other. Storage asks for 0.9 seconds here, and four in five of the first draws, all
/// between 0.5 and 0.9, give way to that. If one draw served for both, no small addition would come. By chance, this fails less than
/// once in 10 to the power of 25 runs.
#[test]
fn the_addition_is_drawn_by_itself() {
    let backoff = Backoff::default();
    let next = after(1, None, Some(tenths(9)));
    let low = (0..10_000)
        .filter(|_| backoff.wait_before(&next) < Duration::from_millis(918))
        .count();
    // About 1,160 are expected, and 360 with one draw for both.
    assert!(low > 760, "{low}");
}

/// The function itself has nothing to show.
#[test]
fn what_it_was_made_with_can_be_printed() {
    for (backoff, expected) in [
        (Backoff::default(), "Exponential(1s)"),
        (Backoff::fibonacci(tenths(2), DAY), "Fibonacci(200ms)"),
        (Backoff::from_fn(|_| DAY, DAY), "Function(..)"),
    ] {
        let found = format!("{backoff:?}");
        assert!(found.contains(expected), "{found}");
    }
}

#[test]
fn a_function_is_asked_once_and_not_before_the_first_try() {
    let asked = Arc::new(Mutex::new(Vec::new()));
    let seen = Arc::clone(&asked);
    let backoff = Backoff::from_fn(
        move |next| {
            seen.lock().unwrap().push(*next);
            seconds(if next.kind == RequestKind::ListFiles {
                2
            } else {
                10
            })
        },
        seconds(30),
    );
    let list = RetryContext {
        kind: RequestKind::ListFiles,
        ..after(2, Some(seconds(100)), Some(seconds(1)))
    };
    let token = RetryContext {
        kind: RequestKind::GetToken,
        ..after(1, None, None)
    };

    assert_eq!(
        backoff.wait_with(&after(0, None, None), 0, 0),
        Duration::ZERO
    );
    assert_eq!(backoff.wait_with(&list, 0, 0), seconds(2));
    assert_eq!(backoff.wait_with(&token, 0, 0), seconds(10));

    assert_eq!(*asked.lock().unwrap(), [list, token]);
}
