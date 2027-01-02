//! Which failed requests let a search go on, and how long its further requests may take (decision 0130, points 8 to 10).

use std::time::Duration;

use tokio::time::Instant;

use crate::partition::shared_time::SharedTime;
use crate::retry::run::{NoRuntime, RequestError, caught};
use crate::retry::steps::{EndReason, RequestEnd, WhyNoToken};
use crate::storage::partition_files::NotFetched;

const LIMIT: Duration = Duration::from_secs(60);
const SECOND: Duration = Duration::from_secs(1);

/// So that a test can tell which one comes out.
pub(super) fn ended(reason: EndReason, tries: u64) -> NotFetched {
    let end = RequestEnd {
        reason,
        elapsed: SECOND,
        tries,
        last_failure: None,
    };
    NotFetched::Request(RequestError::Ended { end, head: None })
}

pub(super) fn tries_of(error: &NotFetched) -> u64 {
    let NotFetched::Request(RequestError::Ended { end, .. }) = error else {
        panic!("another kind of error");
    };
    end.tries
}

#[test]
fn a_search_goes_on_only_if_another_try_could_have_helped() {
    for (reason, goes_on) in [
        (EndReason::TimeIsUp, true),
        (EndReason::WaitTooLong, true),
        (EndReason::Refused, true),
        (EndReason::GivenUp, true),
        (EndReason::NoToken(WhyNoToken::Refused), true),
        (EndReason::NoToken(WhyNoToken::GivenUp), true),
        (EndReason::NoToken(WhyNoToken::Failed), true),
        (EndReason::NoToken(WhyNoToken::StrategyPanicked), false),
        (EndReason::NoToken(WhyNoToken::SpruitIsAtFault), false),
        (EndReason::Failed, false),
        (EndReason::StrategyPanicked, false),
        (EndReason::Cancelled, false),
        (EndReason::Answered, false),
    ] {
        let mut time = SharedTime::new(Some(LIMIT));
        let gives = time.has_failed(ended(reason, 1), Instant::now());
        assert_eq!(gives.is_ok(), goes_on, "{reason:?}");
    }
}

/// Somebody has to act, or the process is in trouble.
#[test]
fn any_other_failure_ends_the_search_at_once() {
    let panic = caught(|| std::panic::resume_unwind(Box::new(1))).unwrap_err();
    for error in [
        NotFetched::Circle,
        NotFetched::Request(RequestError::StrategyPanicked(panic)),
        NotFetched::Request(RequestError::TaskIsGone),
        NotFetched::Request(RequestError::SpruitIsAtFault),
        NotFetched::Runtime(NoRuntime),
    ] {
        assert!(!error.another_try_could_help(), "{error:?}");
        let mut time = SharedTime::new(Some(LIMIT));
        assert!(time.has_failed(error, Instant::now()).is_err());
        assert_eq!(time.for_a_request(Instant::now()).unwrap(), Some(LIMIT));
    }
}

#[test]
fn the_first_failure_begins_a_time_that_all_further_requests_share() {
    let begun = Instant::now();
    let mut time = SharedTime::new(Some(LIMIT));
    // Until then, each request has the whole limit, however long the search takes.
    assert_eq!(time.for_a_request(begun).unwrap(), Some(LIMIT));
    let failed = begun + LIMIT * 3;
    assert_eq!(time.for_a_request(failed).unwrap(), Some(LIMIT));
    time.has_failed(ended(EndReason::GivenUp, 1), failed)
        .unwrap();
    assert_eq!(time.for_a_request(failed).unwrap(), Some(LIMIT));
    let later = failed + SECOND * 20;
    assert_eq!(time.for_a_request(later).unwrap(), Some(SECOND * 40));
    // Another failure doesn't begin it anew.
    time.has_failed(ended(EndReason::GivenUp, 2), later)
        .unwrap();
    assert_eq!(time.for_a_request(later).unwrap(), Some(SECOND * 40));
    let error = time.for_a_request(failed + LIMIT).unwrap_err();
    assert_eq!(tries_of(&error), 1);
}

/// The last request fails as the time ends. The program hears of the first one, whatever storage has done to the last one.
#[test]
fn once_the_shared_time_is_over_the_first_failure_counts() {
    for last in [EndReason::TimeIsUp, EndReason::Failed] {
        let begun = Instant::now();
        let mut time = SharedTime::new(Some(LIMIT));
        time.has_failed(ended(EndReason::GivenUp, 1), begun)
            .unwrap();
        let error = time.has_failed(ended(last, 2), begun + LIMIT).unwrap_err();
        assert_eq!(tries_of(&error), 1, "{last:?}");
    }
}

/// While time is left, a failure after which somebody has to act is the one that the program hears of.
#[test]
fn a_failure_that_ends_the_search_goes_before_the_first_one() {
    let begun = Instant::now();
    let mut time = SharedTime::new(Some(LIMIT));
    time.has_failed(ended(EndReason::GivenUp, 1), begun)
        .unwrap();
    let error = time.has_failed(ended(EndReason::Failed, 2), begun + SECOND);
    assert_eq!(tries_of(&error.unwrap_err()), 2);
}

#[test]
fn without_a_limit_there_is_no_shared_one() {
    let begun = Instant::now();
    let mut time = SharedTime::new(None);
    time.has_failed(ended(EndReason::GivenUp, 1), begun)
        .unwrap();
    assert_eq!(time.for_a_request(begun + LIMIT * 1_000).unwrap(), None);
}

/// No program can set such a limit. Each request ends by itself then, and no error is there before one has.
#[test]
fn a_limit_of_no_time_ends_the_search_with_its_first_failure() {
    let now = Instant::now();
    let mut time = SharedTime::new(Some(Duration::ZERO));
    assert_eq!(time.for_a_request(now).unwrap(), Some(Duration::ZERO));
    time.has_failed(ended(EndReason::TimeIsUp, 1), now).unwrap();
    assert_eq!(tries_of(&time.for_a_request(now).unwrap_err()), 1);
}
