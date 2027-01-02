//! Which error ends a read that has several in hand (decision 0200). The tests of each read show where it has them.

use serde_json::{Value, json};

use super::joined_checkpoint_tests::{AFTER, numbers, reads};
use super::joined_number_tests::{SECOND, Stage, TIMES};
use super::made_files::FileMaker;
use super::shelf::Break;
use crate::live::hub::{Ending, EndingKind, Step};
use crate::live::live_read::{LiveReadError, OffsetStart};
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message_with, time_of};
use crate::partition::files_error::FilesError;
use crate::partition::joined_read::{JoinedRead, JoinedReadError};
use crate::partition::which_error::{Rank, Ranked, first_of};
use crate::retry::run::RequestError;
use crate::storage::partition_files::NotFetched;
use crate::{CaptureErrorKind, ReadError};

fn of_storage(error: NotFetched) -> JoinedReadError {
    JoinedReadError::Storage(error)
}

fn ended(kind: EndingKind) -> JoinedReadError {
    let ending = Ending {
        kind,
        step: Step::Receiving,
        condition: None,
        connection: None,
    };
    LiveReadError::Ended {
        ending,
        last_sequence_number: None,
    }
    .into()
}

fn no_memory() -> NotFetched {
    let too_much = Vec::<u8>::new().try_reserve(usize::MAX);
    NotFetched::NoMemory(too_much.unwrap_err())
}

/// From the one that comes first to the last one.
fn each_kind() -> [(JoinedReadError, Rank); 8] {
    let panic = a_panic().1.take().unwrap();
    let panicked = NotFetched::Request(RequestError::StrategyPanicked(panic));
    [
        (ended(EndingKind::PlaceRefused), Rank::Sign),
        (of_storage(panicked), Rank::Strategy),
        (
            LiveReadError::StrategyPanicked(a_panic().1).into(),
            Rank::Strategy,
        ),
        (of_storage(no_memory()), Rank::Memory),
        (ended(EndingKind::OutOfMemory), Rank::Memory),
        (
            FilesError::from(ReadError::OutOfMemory).into(),
            Rank::Memory,
        ),
        (ended(EndingKind::TakenOver), Rank::Other),
        (of_storage(NotFetched::Circle), Rank::Other),
    ]
}

#[test]
fn each_error_has_its_rank() {
    for (error, rank) in each_kind() {
        assert_eq!(error.rank(), rank, "{error:?}");
    }
}

/// It makes no difference which of two came first, unless they have one rank.
#[test]
fn the_error_with_the_lower_rank_comes() {
    let count = each_kind().len();
    for first in 0..count {
        for second in 0..count {
            let pick = |at| each_kind().into_iter().nth(at).unwrap();
            let ((one, its_rank), (other, other_rank)) = (pick(first), pick(second));
            let expected = if other_rank < its_rank { &other } else { &one };
            let expected = format!("{expected:?}");
            assert_eq!(format!("{:?}", first_of(one, Some(other))), expected);
        }
    }
    assert!(matches!(
        first_of(of_storage(NotFetched::Circle), None),
        JoinedReadError::Storage(NotFetched::Circle)
    ));
}

// Memory runs out for a copy of an event of the files.

/// How a read has ended, and the last event that its error names.
#[derive(Debug, PartialEq, Eq)]
pub(super) enum Ends {
    NotRising(Option<i64>),
    Panic,
    LackOfMemory,
}

pub(super) fn end_of(stage: &Stage) -> Ends {
    let error = stage.error.as_ref().unwrap();
    if let JoinedReadError::Files(FilesError::Read(ReadError::Capture(error))) = error {
        assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
        return Ends::NotRising(error.last_sequence_number());
    }
    match error.rank() {
        Rank::Strategy => Ends::Panic,
        Rank::Memory => Ends::LackOfMemory,
        Rank::Sign | Rank::Other => panic!("another error: {error:?}"),
    }
}

/// The only file has one block with these events. The request that brings it asks for more, and ends like this.
fn breaks_off(stage: &Stage, them: &[i64], with: Break) {
    breaks_off_behind(stage, &numbers(them), with);
}

fn breaks_off_behind(stage: &Stage, file: &Value, with: Break) {
    let mut bytes = FileMaker::new().make(file).unwrap();
    let length = bytes.len();
    bytes.extend([0; 40]);
    stage.shelf.gives_parts_of(bytes.len());
    stage.shelf.puts(10, 0, Ok(bytes));
    stage.shelf.breaks(10, length, with);
}

/// What waits in the files behind a copy, and what the read ends with if there is no memory for that copy. `last` is the last event that has come out by then.
fn each_wait(last: Option<i64>) -> [(&'static [i64], Break, Ends); 4] {
    [
        (&[5, 4], Break::Panics, Ends::NotRising(last)),
        (&[5], Break::Panics, Ends::Panic),
        (&[5], Break::LacksMemory, Ends::LackOfMemory),
        (&[5], Break::Fails, Ends::LackOfMemory),
    ]
}

/// The hub has no event before those of the files.
fn from_the_earliest(them: &[i64], oldest: i64) -> Stage {
    Stage::reads([numbers(them)], [oldest, 8], |later, hub, access| {
        JoinedRead::new(later, hub, 10, TIMES, access)
    })
}

#[tokio::test(start_paused = true)]
async fn without_memory_for_the_first_checkpoint_what_waits_in_the_files_comes() {
    for (them, with, end) in each_wait(None) {
        let mut stage = from_the_earliest(them, 7);
        breaks_off(&stage, them, with);
        stage.read.has_no_memory_for_the_first_checkpoint();
        let words = stage.now().await;
        assert!(matches!(&*words, "files" | "storage"), "{words}");
        assert_eq!(end_of(&stage), end, "{them:?} {with:?}");
        assert!(stage.read.next().await.is_none());
    }
}

/// The events are out already, so the error names the last one of them.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_files_last_event_what_waits_in_them_comes() {
    for (them, with, end) in each_wait(Some(5)) {
        let mut stage = from_the_earliest(them, 7);
        breaks_off(&stage, them, with);
        stage.read.has_no_memory_for_the_last_event = true;
        let words = stage.now().await;
        assert!(matches!(&*words, "5f files" | "5f storage"), "{words}");
        assert_eq!(end_of(&stage), end, "{them:?} {with:?}");
        assert!(stage.read.next().await.is_none());
    }
}

/// There is no memory for either copy of the same event. It doesn't come out, so the error names none.
#[tokio::test(start_paused = true)]
async fn of_an_event_that_stays_away_no_error_knows() {
    let mut stage = from_the_earliest(&[5, 4], 7);
    stage.read.has_no_memory_for_the_first_checkpoint();
    stage.read.has_no_memory_for_the_last_event = true;
    assert_eq!(stage.now().await, "files");
    assert_eq!(end_of(&stage), Ends::NotRising(None));
    assert!(stage.read.next().await.is_none());
}

/// The hub has shown 7, so the block is split in front of 8. The gap item is due, and 8 isn't.
#[tokio::test(start_paused = true)]
async fn without_memory_in_front_of_a_gap_item_what_waits_in_the_files_comes_behind_it() {
    let mut stage = from_the_earliest(&[5, 6, 8, 4], 7);
    stage.read.has_no_memory_for_the_last_event = true;
    let words = stage.now().await;
    assert_eq!(words, "5f 6f known-event-missing[6..8] files");
    assert_eq!(end_of(&stage), Ends::NotRising(Some(6)));
}

/// The file has come since the read has listed them.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_last_event_of_a_new_file_what_waits_in_it_comes() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [7, 8]);
    assert_eq!(stage.waits(SECOND * 5).await, "");
    stage.shelf.gets(FileMaker::new().make(&numbers(&[6, 3])));
    stage.read.has_no_memory_for_the_last_event = true;
    assert_eq!(stage.waits(SECOND).await, "6f files");
    assert_eq!(end_of(&stage), Ends::NotRising(Some(6)));
}

/// Only the files have the event behind which the read begins, and the checkpoint needs a copy of it.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_event_at_an_offset_what_waits_in_the_files_comes() {
    for (them, with, end) in each_wait(None) {
        let mut stage = Stage::reads([numbers(them)], [7, 8], |later, hub, access| {
            let start = OffsetStart::after("5".to_owned(), None);
            JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
        });
        breaks_off(&stage, them, with);
        stage.read.has_no_memory_for_the_first_checkpoint();
        let words = stage.now().await;
        assert!(matches!(&*words, "files" | "storage"), "{words}");
        assert_eq!(end_of(&stage), end, "{them:?} {with:?}");
    }
}

/// The hub refuses the offset, and the only file is damaged, so nobody has found the event. The search needed what the file couldn't give, so a failure of its request goes before that.
#[tokio::test(start_paused = true)]
async fn a_panic_behind_a_damaged_file_goes_before_an_offset_that_was_not_found() {
    let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    for (with, end) in [
        (Break::Panics, Some(Ends::Panic)),
        (Break::LacksMemory, Some(Ends::LackOfMemory)),
        (Break::Fails, None),
    ] {
        let mut stage = Stage::reads([numbers(&[4])], [0, 8], |later, hub, access| {
            let start = OffsetStart::at("5".to_owned(), None);
            JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
        });
        stage.hub.fails_openings([refusal]);
        let damaged = json!({ "blocks": [], "fault": "bad-sync-marker" });
        breaks_off_behind(&stage, &damaged, with);
        let words = stage.now().await;
        if let Some(end) = end {
            assert_eq!(end_of(&stage), end, "{words}");
        } else {
            assert_eq!(words, "not-found");
        }
        assert!(stage.read.next().await.is_none());
    }
}

/// The hub has another event under the number of the files' first one. So nobody needs what is behind that one in the file, and the read ends as it would without it (decision 0130,
/// point 11): the strategy has panicked over the rest of the file, or a number doesn't rise.
#[tokio::test(start_paused = true)]
async fn what_nobody_needs_behind_the_files_first_event_changes_nothing() {
    for (them, breaks) in [(&[5][..], true), (&[5, 3], false)] {
        let mut stage = from_the_earliest(them, 5);
        if breaks {
            breaks_off(&stage, them, Break::Panics);
        }
        let another = message_with(5, time_of(5) + 1, "secret");
        stage.hub.holds_another(5, another);
        let words = stage.now().await;
        assert_eq!(words, "position-mismatch[-..-] two-events", "{them:?}");
    }
}
