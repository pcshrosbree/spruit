//! Where a failed request to storage stands among the errors with which a read can end (decision 0200), and which answers about a file end a search for the start.

use std::time::Duration;

use crate::capture::limits::Limits;
use crate::partition::Start;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::stored_files::StoredFiles;
use crate::partition::tests::numbered;
use crate::partition::tests::shelf::{Answers, Shelf};
use crate::partition::which_error::{Rank, Ranked};
use crate::retry::run::RequestError;
use crate::retry::steps::{EndReason, RequestEnd, WhyNoToken};
use crate::storage::Unusable;
use crate::storage::answer_error::AnswerError;
use crate::storage::partition_files::{NotFetched, unavailable_by};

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

/// These say nothing of the file. If they counted as its fault, the read could go past a file that is whole.
#[tokio::test]
async fn an_answer_that_is_no_fault_of_the_file_ends_the_search_at_once() {
    for (why, error) in [
        (
            Unusable::NoMemory,
            (|| lacks(Unusable::NoMemory)) as fn() -> _,
        ),
        (Unusable::TooLarge, || lacks(Unusable::TooLarge)),
        (Unusable::NoRequest, || lacks(Unusable::NoRequest)),
    ] {
        let fault = unavailable_by(AnswerError { why, head: None });
        assert!(fault.is_none(), "{why:?}");

        let shelf = Shelf::default();
        for number in [1, 2] {
            shelf.puts(u64::from(number) * 10, 0, Ok(numbered(&[&[number]])));
        }
        let last = Answers {
            second: 20,
            bytes: 0..1,
            fails: None,
            with: Some(error),
        };
        shelf.answers_by(vec![last], None);
        let mut read = StoredFiles::alone(2, Start::AtNumber(1), Limits::default(), &shelf);
        let list = shelf.list();
        let mut next = read.next(&shelf, &list);
        while matches!(next, FilesNext::AfterAPart) {
            read.are_there().await;
            next = read.next(&shelf, &list);
        }
        let FilesNext::Fail(NoMoreFiles::Request(NotFetched::Answer(answer))) = next else {
            panic!("{why:?}: the error of the request");
        };
        assert_eq!((answer.why, shelf.fetched().len()), (why, 1));
    }
}

fn lacks(why: Unusable) -> NotFetched {
    NotFetched::Answer(AnswerError { why, head: None })
}
