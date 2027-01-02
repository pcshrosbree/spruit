//! Where a failed request to storage stands among the errors with which a read can end (decision 0200).

use std::time::Duration;

use crate::partition::which_error::{Rank, Ranked};
use crate::retry::run::RequestError;
use crate::retry::steps::{EndReason, RequestEnd, WhyNoToken};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::partition_files::NotFetched;

/// Another request that waited for the same token passes a panic on, and this one has failed of it too. Spruit's own mistakes and whatever storage says are like any other error.
#[test]
fn each_end_of_a_request_has_its_rank() {
    let ended = |reason| {
        let end = RequestEnd {
            reason,
            elapsed: Duration::ZERO,
            tries: 1,
            last_failure: None,
        };
        NotFetched::Request(RequestError::Ended { end, head: None })
    };
    let answer = |why| NotFetched::Answer(AnswerError { why, head: None });
    for (error, rank) in [
        (ended(EndReason::StrategyPanicked), Rank::Strategy),
        (
            ended(EndReason::NoToken(WhyNoToken::StrategyPanicked)),
            Rank::Strategy,
        ),
        (
            ended(EndReason::NoToken(WhyNoToken::SpruitIsAtFault)),
            Rank::Other,
        ),
        (ended(EndReason::GivenUp), Rank::Other),
        (answer(Unusable::NoMemory), Rank::Memory),
        (answer(Unusable::Refused), Rank::Other),
        (
            NotFetched::Request(RequestError::SpruitIsAtFault),
            Rank::Other,
        ),
        (NotFetched::Request(RequestError::TaskIsGone), Rank::Other),
    ] {
        assert_eq!(error.rank(), rank, "{error:?}");
    }
}
