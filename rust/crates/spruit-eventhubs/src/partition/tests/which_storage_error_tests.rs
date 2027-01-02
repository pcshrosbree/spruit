//! Which error ends a read of stored files that has several in hand (decision 0200). The bytes that came before a request ended lead to one of them, and the request itself is the other.

use serde_json::{Value, json};

use super::made_files::FileMaker;
use super::shelf::{Answers, Break, LIMIT, Shelf, a_panic, no_memory};
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::Unavailable;
use crate::partition::memory_read::MemoryRead;
use crate::partition::resume::{AtTheCheckpoint, Reference, Resume, Side};
use crate::partition::search::Start;
use crate::partition::stored_files::{Looked, StoredFiles};
use crate::partition::which_error::{Rank, Ranked};
use crate::partition::{FilesRead, GapReason, Item};
use crate::storage::partition_files::NotFetched;
use crate::{CaptureErrorKind, ReadError, Timestamp};
use tokio::time;

/// What comes of a read, in order.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Comes {
    Event(i64),
    Gap(GapReason),
    /// A number doesn't rise.
    Sign,
    Panic,
    LackOfMemory,
    /// Storage's error.
    Storage,
    Damaged,
    BadEvent,
    Gone,
    Mismatch,
    End,
}
use Comes::{
    BadEvent, Damaged, End, Event, Gap, Gone, LackOfMemory, Mismatch, Panic, Sign, Storage,
};

fn in_a_word(error: &NoMoreFiles) -> Comes {
    match error {
        NoMoreFiles::Request(NotFetched::Circle) => Storage,
        NoMoreFiles::Request(error) => match error.rank() {
            Rank::Strategy => Panic,
            Rank::Memory => LackOfMemory,
            Rank::Sign | Rank::Other => panic!("no such failure is made here"),
        },
        NoMoreFiles::File(FilesError::Read(ReadError::OutOfMemory)) => LackOfMemory,
        NoMoreFiles::File(FilesError::Read(ReadError::Capture(error))) => {
            let words = [
                (CaptureErrorKind::SequenceNumberNotRising, Sign),
                (CaptureErrorKind::BadSyncMarker, Damaged),
                (CaptureErrorKind::EnqueuedTimeUnusable, BadEvent),
            ];
            let mut words = words.into_iter();
            words.find(|(kind, _)| *kind == error.kind()).unwrap().1
        }
        NoMoreFiles::File(FilesError::Unavailable(file)) if file.why == Unavailable::Gone => Gone,
        NoMoreFiles::File(FilesError::PositionMismatch(_)) => Mismatch,
        NoMoreFiles::File(_) => panic!("no such error is made here"),
    }
}

fn words_of(item: &Item) -> Vec<Comes> {
    match item {
        Item::Gap(gap) => vec![Gap(gap.reason)],
        Item::Events(events) => (events.events())
            .map(|event| Event(event.sequence_number()))
            .collect(),
    }
}

/// A file with these blocks, as numbers. Every event has its number as its offset and a thousand times the number as its time.
fn file(blocks: &[&[i64]], fault: Option<&str>) -> Value {
    let event = |number: &i64| json!([number, number * 1_000, number.to_string()]);
    let blocks: Vec<Vec<_>> = (blocks.iter())
        .map(|block| block.iter().map(event).collect())
        .collect();
    json!({ "blocks": blocks, "fault": fault })
}

fn good(blocks: &[&[i64]]) -> Value {
    file(blocks, None)
}

/// Behind these blocks, one comes with a wrong marker.
fn damaged(blocks: &[&[i64]]) -> Value {
    file(blocks, Some("bad-sync-marker"))
}

/// The files of a partition. A request for more than the bytes of the one at this place brings them, and ends like this.
fn shelf_of(files: &[Value], broken: usize, with: Break) -> Shelf {
    let maker = FileMaker::new();
    let files = super::Files::with_states(files.iter().map(|file| maker.make(file)));
    let shelf = Shelf::with(&files.listed());
    let second = (u64::try_from(broken).unwrap() + 1) * 10;
    let mut bytes = files.bytes(broken).to_vec();
    let length = bytes.len();
    // More bytes than the blocks need, so that something is missing.
    bytes.extend([0; 40]);
    shelf.puts(second, 0, Ok(bytes));
    shelf.breaks(second, length, with);
    shelf
}

async fn next_of(read: &mut StoredFiles, shelf: &Shelf) -> FilesNext {
    let list = shelf.list();
    loop {
        let next = read.next(shelf, &list);
        if !matches!(next, FilesNext::AfterAPart) {
            return next;
        }
        read.are_there().await;
    }
}

/// Everything from here on.
async fn rest_of(read: &mut StoredFiles, shelf: &Shelf) -> Vec<Comes> {
    let mut all = Vec::new();
    loop {
        match next_of(read, shelf).await {
            FilesNext::Give(item) => all.extend(words_of(&item)),
            FilesNext::Fail(error) => {
                all.push(in_a_word(&error));
                assert!(matches!(next_of(read, shelf).await, FilesNext::End));
                return all;
            }
            FilesNext::End => {
                all.push(End);
                return all;
            }
            FilesNext::AfterAPart => panic!("it has waited"),
        }
    }
}

async fn stream_of(files: &[Value], broken: usize, with: Break, start: Start) -> Vec<Comes> {
    let shelf = shelf_of(files, broken, with);
    let mut read = StoredFiles::new(files.len(), start, Limits::default());
    rest_of(&mut read, &shelf).await
}

fn resume_at(number: i64, time: i64) -> Resume {
    Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: number,
                enqueued_time: Timestamp::new(time),
            },
            offset: number.to_string(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    }
}

#[tokio::test]
async fn the_sign_goes_before_the_panic_and_that_before_a_lack_of_memory_and_every_other_error() {
    let bad_event = json!({ "blocks": [[[5, 5_000, "5"]], [[6, null, "6"]]], "fault": null });
    for (made, with, end) in [
        (good(&[&[5]]), Break::Panics, Panic),
        (good(&[&[5], &[4]]), Break::Panics, Sign),
        (good(&[&[5], &[4]]), Break::LacksMemory, Sign),
        (good(&[&[5], &[4]]), Break::Fails, Sign),
        (damaged(&[&[5]]), Break::Panics, Panic),
        (damaged(&[&[5]]), Break::LacksMemory, LackOfMemory),
        (damaged(&[&[5]]), Break::Fails, Damaged),
        (bad_event.clone(), Break::Panics, Panic),
        (bad_event, Break::Fails, BadEvent),
    ] {
        let stream = stream_of(std::slice::from_ref(&made), 0, with, Start::Earliest).await;
        assert_eq!(stream, [Event(5), end], "{made} {with:?}");
    }
}

/// The error waits behind what is due from the block that came with it: a gap item between the files, and good events. If its first number doesn't rise, that is a sign.
#[tokio::test]
async fn what_the_next_file_brings_comes_before_the_panic() {
    let gap = Gap(GapReason::FilesContinuityUnproven);
    let first = || good(&[&[1]]);
    for (second, comes) in [
        (good(&[&[4]]), vec![Event(1), gap, Event(4), Panic]),
        (good(&[&[1]]), vec![Event(1), Sign]),
    ] {
        let files = [first(), second.clone()];
        let stream = stream_of(&files, 1, Break::Panics, Start::Earliest).await;
        assert_eq!(stream, comes, "{second}");
    }
}

/// A search needs the bytes that the request was to bring.
#[tokio::test]
async fn a_search_that_needs_the_bytes_ends_with_the_panic() {
    for start in [
        Start::Resume(resume_at(5, 5_000)),
        Start::AtNumber(5),
        Start::Newest,
    ] {
        let words = format!("{start:?}");
        let stream = stream_of(&[good(&[])], 0, Break::Panics, start).await;
        assert_eq!(stream, [Panic], "{words}");
    }
}

/// The search has left the last file, since it is damaged. The file before it has another event under the checkpoint's number, and that ends the read.
#[tokio::test]
async fn what_a_search_has_left_behind_comes_behind_a_gap_item_that_ends_the_read() {
    for (with, end) in [(Break::Panics, Panic), (Break::Fails, Mismatch)] {
        let files = [good(&[&[5]]), damaged(&[])];
        let start = Start::Resume(resume_at(5, 90_000));
        let stream = stream_of(&files, 1, with, start).await;
        assert_eq!(stream, [Gap(GapReason::PositionMismatch), end], "{with:?}");
    }
}

type Fails = fn() -> NotFetched;

/// Each file at these places breaks off behind its bytes, with a failure of its own.
fn shelf_that_breaks(files: &[Value], broken: &[(usize, Fails)]) -> (Shelf, Vec<Answers>) {
    let maker = FileMaker::new();
    let files = super::Files::with_states(files.iter().map(|file| maker.make(file)));
    let shelf = Shelf::with(&files.listed());
    let answers = broken.iter().map(|(place, with)| {
        let second = (u64::try_from(*place).unwrap() + 1) * 10;
        let mut bytes = files.bytes(*place).to_vec();
        let length = bytes.len();
        bytes.extend([0; 40]);
        shelf.puts(second, 0, Ok(bytes));
        Answers {
            second,
            bytes: length..length + 1,
            fails: None,
            with: Some(*with),
        }
    });
    let answers = answers.collect();
    (shelf, answers)
}

/// The search has left two files, and a failure waits for each.
#[tokio::test(start_paused = true)]
async fn of_two_failures_that_a_search_has_left_behind_the_panic_comes() {
    let files = [good(&[&[5]]), damaged(&[]), damaged(&[])];
    let ways: [Fails; 2] = [a_panic, no_memory];
    for (second, third) in [(ways[0], ways[1]), (ways[1], ways[0])] {
        let (shelf, answers) = shelf_that_breaks(&files, &[(1, second), (2, third)]);
        shelf.answers_by(answers, None);
        let start = Start::Resume(resume_at(5, 90_000));
        let mut read = StoredFiles::alone(3, start, Limits::default(), &shelf);
        let comes = [Gap(GapReason::PositionMismatch), Panic];
        assert_eq!(rest_of(&mut read, &shelf).await, comes);
    }
}

/// The search has left the last file, and ends with the damage of the one before, which is open. Of the two failures that came with these, the panic goes first.
#[tokio::test(start_paused = true)]
async fn of_a_failure_in_the_open_file_and_one_that_waits_the_panic_comes() {
    let files = [good(&[&[5]]), damaged(&[&[7]]), damaged(&[])];
    for (open, left) in [(a_panic as Fails, no_memory as Fails), (no_memory, a_panic)] {
        let (shelf, answers) = shelf_that_breaks(&files, &[(1, open), (2, left)]);
        shelf.answers_by(answers, None);
        let mut read = StoredFiles::alone(3, Start::AtNumber(8), Limits::default(), &shelf);
        assert_eq!(rest_of(&mut read, &shelf).await, [Panic]);
    }
}

/// The failed request for the third file begins the time that the further ones share, and it is over before the one for the first file. The program would get the error for the third one, but
/// the panic from the fourth goes before that.
#[tokio::test(start_paused = true)]
async fn a_panic_that_waits_goes_before_the_error_of_a_search_whose_time_is_over() {
    let files = [good(&[&[5]]), good(&[&[6]]), good(&[&[7]]), damaged(&[])];
    for (with, end) in [(a_panic as Fails, true), (|| NotFetched::Circle, false)] {
        let (shelf, mut answers) = shelf_that_breaks(&files, &[(3, with)]);
        answers.push(Answers {
            second: 30,
            bytes: 0..1,
            fails: None,
            with: None,
        });
        shelf.answers_by(answers, None);
        let mut read = StoredFiles::alone(4, Start::AtNumber(5), Limits::default(), &shelf);
        let list = shelf.list();
        let next = loop {
            let next = read.next(&shelf, &list);
            if !matches!(next, FilesNext::AfterAPart) {
                break next;
            }
            read.are_there().await;
            time::advance(LIMIT).await;
        };
        let FilesNext::Fail(NoMoreFiles::Request(error)) = next else {
            panic!("the time is over");
        };
        assert_eq!(error.rank() == Rank::Strategy, end);
        assert_eq!(shelf.fetched(), ["40.avro", "30.avro", "20.avro"]);
    }
}

/// The first event stays away, since there is no memory for the copy of it that the first checkpoint needs.
#[tokio::test]
async fn without_memory_for_the_first_checkpoint_what_goes_before_that_comes() {
    for (made, with, end) in [
        (good(&[&[5, 4]]), Break::Panics, Sign),
        (good(&[&[5]]), Break::Panics, Panic),
        (good(&[&[5]]), Break::Fails, LackOfMemory),
        (good(&[&[5]]), Break::LacksMemory, LackOfMemory),
    ] {
        let shelf = shelf_of(std::slice::from_ref(&made), 0, with);
        let mut read = StoredFiles::alone(1, Start::Earliest, Limits::default(), &shelf);
        read.has_no_memory_for_the_first_checkpoint();
        assert_eq!(rest_of(&mut read, &shelf).await, [end], "{made} {with:?}");
    }
}

/// The search has left the last file, and finds its start in the one before. That one needs another request for its second block, and the panic from before has nothing to do with it.
#[tokio::test]
async fn what_a_search_has_left_behind_is_forgotten_if_the_read_goes_on() {
    let files = [good(&[&[5], &[6, 7, 8]]), damaged(&[])];
    let shelf = shelf_of(&files, 1, Break::Panics);
    // Nearly all of the first file, and more than the second one has.
    let part = shelf.length(10) - 1;
    assert!(part > shelf.length(20));
    shelf.gives_parts_of(part);
    let mut read = StoredFiles::new(2, Start::AtNumber(5), Limits::default());
    let comes = [Event(5), Event(6), Event(7), Event(8), Panic];
    assert_eq!(rest_of(&mut read, &shelf).await, comes);
    assert_eq!(
        shelf.fetched(),
        ["20.avro", "10.avro", "10.avro", "20.avro"]
    );
}

/// While the read looks for a number at which a new one can start, it has its error already (decision 0130, point 12).
#[tokio::test]
async fn a_panic_in_the_search_for_a_new_start_changes_nothing() {
    for with in [Break::Panics, Break::LacksMemory, Break::Fails] {
        let files = [damaged(&[&[5]]), damaged(&[])];
        let stream = stream_of(&files, 1, with, Start::Earliest).await;
        assert_eq!(stream, [Event(5), Damaged], "{with:?}");
    }
}

/// The damaged file can hold the checkpoint's event, and none behind it goes on right there. So the search goes on into the last file, and then ends with the one that it has left.
#[tokio::test]
async fn the_same_order_ends_a_search_that_has_left_the_file() {
    for (with, end) in [
        (Break::Panics, Panic),
        (Break::LacksMemory, LackOfMemory),
        (Break::Fails, Damaged),
    ] {
        let files = [good(&[&[3]]), damaged(&[&[4]]), good(&[&[8]])];
        let start = Start::Resume(resume_at(5, 5_000));
        let stream = stream_of(&files, 1, with, start).await;
        assert_eq!(stream, [end], "{with:?}");
    }
}

#[tokio::test]
async fn the_same_order_ends_a_search_in_the_open_file() {
    for (last, with, end) in [
        (damaged(&[&[7]]), Break::Panics, Panic),
        (damaged(&[&[7]]), Break::LacksMemory, LackOfMemory),
        (damaged(&[&[7]]), Break::Fails, Damaged),
        (good(&[&[7], &[6]]), Break::Panics, Sign),
        (good(&[&[7], &[6]]), Break::LacksMemory, Sign),
    ] {
        let files = [good(&[&[5]]), last.clone()];
        let stream = stream_of(&files, 1, with, Start::AtNumber(8)).await;
        assert_eq!(stream, [end], "{last} {with:?}");
    }
}

/// The last file is sound, and the search needs no more of it than its first event (decision 0130, point 11). So the read ends with the damage of the file before it, whether the search has
/// left the last one by then, or has come back to it and has it open.
#[tokio::test]
async fn a_sound_file_changes_nothing_if_a_search_ends_with_another_ones_fault() {
    let first = || good(&[&[3]]);
    for (files, start) in [
        (vec![damaged(&[]), good(&[&[7]])], Start::AtNumber(5)),
        (
            vec![first(), damaged(&[&[4]]), good(&[&[8]])],
            Start::Resume(resume_at(5, 5_000)),
        ),
    ] {
        for with in [Break::Panics, Break::LacksMemory, Break::Fails] {
            let words = format!("{start:?} {with:?}");
            let stream = stream_of(&files, files.len() - 1, with, start.clone()).await;
            assert_eq!(stream, [Damaged], "{words}");
        }
    }
}

/// The same for a file whose request fails for good, in place of a damaged one. It is asked for once more, and so is the sound one behind it before that.
#[tokio::test(start_paused = true)]
async fn a_sound_file_changes_nothing_if_a_search_ends_with_another_ones_request() {
    let files = [good(&[&[6]]), good(&[&[7]])];
    for with in [a_panic as Fails, no_memory] {
        let (shelf, mut answers) = shelf_that_breaks(&files, &[(1, with)]);
        answers.push(Answers {
            second: 10,
            bytes: 0..1,
            fails: None,
            with: None,
        });
        shelf.answers_by(answers, None);
        let mut read = StoredFiles::alone(2, Start::AtNumber(5), Limits::default(), &shelf);
        let FilesNext::Fail(NoMoreFiles::Request(error)) = next_of(&mut read, &shelf).await else {
            panic!("the request for the first file");
        };
        assert_eq!(error.rank(), Rank::Other);
    }
}

/// The search for a checkpoint's event has come to it, and it can't be used. Before the search ends with that, it asks the later file again, and then it needs the first one anew. The request that
/// had brought the event still counts. At a number, the read would go on in that file, so nothing of the older request does.
#[tokio::test(start_paused = true)]
async fn an_event_that_cannot_be_used_keeps_the_failure_of_its_request() {
    let bad = json!({ "blocks": [[[5, null, "5"]]], "fault": null });
    let at_checkpoint = || Start::Resume(resume_at(5, 5_000));
    for (start, with, end) in [
        (at_checkpoint(), a_panic as Fails, Panic),
        (at_checkpoint(), no_memory, LackOfMemory),
        (Start::AtNumber(5), a_panic, BadEvent),
    ] {
        let words = format!("{start:?} {end:?}");
        let (shelf, mut answers) = shelf_that_breaks(&[bad.clone(), good(&[&[9]])], &[(0, with)]);
        answers[0].fails = Some(1);
        answers.push(Answers {
            second: 20,
            bytes: 0..1,
            fails: None,
            with: None,
        });
        shelf.answers_by(answers, None);
        let mut read = StoredFiles::alone(2, start, Limits::default(), &shelf);
        assert_eq!(rest_of(&mut read, &shelf).await, [end], "{words}");
    }
}

/// Here the search ends at the event itself, and the file is open.
#[tokio::test]
async fn an_event_that_ends_a_search_keeps_the_failure_of_its_request() {
    let bad = json!({ "blocks": [[[5, null, "5"]]], "fault": null });
    let at_offset = Start::AtOffset {
        offset: "5".to_owned(),
        sequence_number: None,
    };
    let behind_offset = Start::AfterOffset {
        offset: "5".to_owned(),
        sequence_number: None,
    };
    for start in [
        at_offset,
        behind_offset,
        Start::AtTime(5_000),
        Start::Resume(resume_at(5, 5_000)),
    ] {
        for (with, end) in [(Break::Panics, Panic), (Break::Fails, BadEvent)] {
            let words = format!("{start:?} {with:?}");
            let stream = stream_of(std::slice::from_ref(&bad), 0, with, start.clone()).await;
            assert_eq!(stream, [end], "{words}");
        }
    }
}

/// The program goes on without the bytes that are missing, so nobody needs them, and the panic has no effect (decision 0104).
#[tokio::test]
async fn a_panic_in_a_request_that_nobody_needs_ends_nothing() {
    let files = [good(&[&[5]]), good(&[&[7]])];
    let shelf = shelf_of(&files, 1, Break::Panics);
    let mut read = StoredFiles::new(2, Start::AtNumber(5), Limits::default());
    let FilesNext::Give(item) = next_of(&mut read, &shelf).await else {
        panic!("the start is there");
    };
    assert_eq!(words_of(&item), [Event(5)]);
}

/// The gap item has said that there is another history. So the panic comes in place of the error behind it.
#[tokio::test]
async fn a_gap_item_that_is_due_comes_before_the_panic() {
    for (with, end) in [
        (Break::Panics, Panic),
        (Break::LacksMemory, LackOfMemory),
        (Break::Fails, Mismatch),
    ] {
        let files = [good(&[&[5]])];
        let start = Start::Resume(resume_at(5, 90_000));
        let stream = stream_of(&files, 0, with, start).await;
        assert_eq!(stream, [Gap(GapReason::PositionMismatch), end], "{with:?}");
    }
}

/// The read of files and hub asks for the search, and ends with the damaged file that can hold the event. That is the open one, or the search has left it by then.
#[tokio::test]
async fn what_a_search_has_in_hand_counts_if_the_damaged_file_ends_the_read() {
    let files = [good(&[&[3]]), damaged(&[&[4]]), good(&[&[8]])];
    for (with, end, count) in [
        (Break::Panics, Panic, 2),
        (Break::Panics, Panic, 3),
        (Break::Fails, Damaged, 2),
        (Break::Fails, Damaged, 3),
    ] {
        for is_asked_first in [false, true] {
            let shelf = shelf_of(&files[..count], 1, with);
            let list = shelf.list();
            let mut read = StoredFiles::not_begun(count, Limits::default());
            let resume = resume_at(5, 5_000);
            let found = loop {
                match read.looks_for_the_checkpoint(&resume, &shelf, &list) {
                    Looked::AfterAPart => read.are_there().await,
                    Looked::Found(found) => break found,
                    Looked::Ends => panic!("the hub can still have the event"),
                }
            };
            let AtTheCheckpoint::WithoutIt {
                hidden_by: Some(hiding),
                ..
            } = found
            else {
                panic!("a damaged file hides it");
            };
            if is_asked_first {
                let first = read.take_what_has_ended_it(&shelf, &list);
                let first = first.as_ref().map(in_a_word);
                assert_eq!(first, (end == Panic).then_some(Panic));
                continue;
            }
            read.is_hidden(hiding);
            assert_eq!(rest_of(&mut read, &shelf).await, [end], "{with:?}");
        }
    }
}

/// The same search, and the request that has failed is the one for the sound file behind the damaged one. That one is open at the end.
#[tokio::test]
async fn a_sound_file_changes_nothing_if_the_damaged_file_ends_the_read_of_files_and_hub() {
    for with in [Break::Panics, Break::Fails] {
        let shelf = shelf_of(&[good(&[&[3]]), damaged(&[&[4]]), good(&[&[8]])], 2, with);
        let list = shelf.list();
        let mut read = StoredFiles::not_begun(3, Limits::default());
        let resume = resume_at(5, 5_000);
        let found = loop {
            match read.looks_for_the_checkpoint(&resume, &shelf, &list) {
                Looked::AfterAPart => read.are_there().await,
                Looked::Found(found) => break found,
                Looked::Ends => panic!("the hub can still have the event"),
            }
        };
        let AtTheCheckpoint::WithoutIt {
            hidden_by: Some(hiding),
            ..
        } = found
        else {
            panic!("a damaged file hides it");
        };
        read.is_hidden(hiding);
        assert_eq!(rest_of(&mut read, &shelf).await, [Damaged], "{with:?}");
    }
}

/// The first block has come out, and then there is no memory for what follows from it.
#[tokio::test]
async fn a_read_without_memory_says_what_it_knows_and_what_goes_before_that() {
    for (made, with, first) in [
        (good(&[&[5, 4]]), Break::Panics, Some(Sign)),
        (good(&[&[5]]), Break::Panics, Some(Panic)),
        (good(&[&[5]]), Break::Fails, None),
        (good(&[&[5]]), Break::LacksMemory, None),
    ] {
        let shelf = shelf_of(std::slice::from_ref(&made), 0, with);
        let mut read = StoredFiles::new(1, Start::Earliest, Limits::default());
        let next = next_of(&mut read, &shelf).await;
        assert!(matches!(next, FilesNext::Give(Item::Events(_))));
        let what = read.take_what_has_ended_it(&shelf, &shelf.list());
        if let Some(NoMoreFiles::File(error)) = &what {
            assert_eq!(last_number_of(error), None, "the event hasn't come out");
        }
        assert_eq!(what.as_ref().map(in_a_word), first, "{made} {with:?}");
        assert!(matches!(next_of(&mut read, &shelf).await, FilesNext::End));
        assert_eq!(shelf.fetched().len(), 1);
    }
}

/// A search has ended with the failure, and the program hasn't heard of it yet.
#[tokio::test]
async fn a_read_without_memory_knows_how_its_search_has_ended() {
    for (with, first) in [
        (Break::Panics, Some(Panic)),
        (Break::Fails, None),
        (Break::LacksMemory, None),
    ] {
        let shelf = shelf_of(&[good(&[])], 0, with);
        let list = shelf.list();
        let mut read = StoredFiles::not_begun(1, Limits::default());
        let resume = resume_at(5, 5_000);
        while let Looked::AfterAPart = read.looks_for_the_checkpoint(&resume, &shelf, &list) {
            read.are_there().await;
        }
        let what = read.take_what_has_ended_it(&shelf, &list);
        assert_eq!(what.as_ref().map(in_a_word), first, "{with:?}");
    }
}

/// The number of the last event that the program has had, as the error names it.
fn last_number_of(error: &FilesError) -> Option<i64> {
    let FilesError::Read(ReadError::Capture(error)) = error else {
        panic!("another error");
    };
    error.last_sequence_number()
}

/// Two blocks have come out, and the events of a third one stay away. A program that went on behind one of those would miss it without a sign.
#[tokio::test]
async fn the_sign_names_the_last_event_that_has_come_out() {
    let made = good(&[&[3], &[5], &[6, 7, 2]]);
    let shelf = shelf_of(&[made], 0, Break::Fails);
    let mut read = StoredFiles::new(1, Start::Earliest, Limits::default());
    for _ in 0..3 {
        let next = next_of(&mut read, &shelf).await;
        assert!(matches!(next, FilesNext::Give(Item::Events(_))));
    }
    let Some(NoMoreFiles::File(error)) = read.take_what_has_ended_it(&shelf, &shelf.list()) else {
        panic!("a number doesn't rise");
    };
    assert_eq!(last_number_of(&error), Some(5));
}

/// Memory runs out for the good events in front of it. They don't come out, but the sign does, and a gap item that was due has come before both.
#[test]
fn a_number_that_does_not_rise_goes_before_a_lack_of_memory() {
    let maker = FileMaker::new();
    let first = good(&[&[1]]);
    let second = good(&[&[4, 5, 3]]);
    let bad =
        json!({ "blocks": [[[4, 4_000, "4"], [5, 5_000, "5"], [6, null, "6"]]], "fault": null });
    // The reader doesn't know of the next block yet.
    let later = good(&[&[4, 5], &[3]]);
    for (second, end) in [(second, Sign), (bad, LackOfMemory), (later, LackOfMemory)] {
        let files = super::Files::with_states([&first, &second].map(|file| maker.make(file)));
        let listed = files.listed();
        let word = |error: FilesError| {
            if end == Sign {
                assert_eq!(last_number_of(&error), Some(1));
            }
            in_a_word(&NoMoreFiles::File(error))
        };

        let mut one = MemoryRead::from_the_earliest(&listed, Limits::default());
        assert!(matches!(one.next(), Some(Ok(Item::Events(_)))));
        // One event in front of it is ready by then.
        one.walk.given.no_memory_for = Some(5);
        assert!(matches!(one.next(), Some(Ok(Item::Gap(_)))));
        assert_eq!(word(one.next().unwrap().unwrap_err()), end);
        assert!(one.next().is_none());

        let mut other = FilesRead::new(&listed, Start::Earliest, Limits::default());
        other.no_memory_for = Some(5);
        assert!(matches!(other.next(), Some(Ok(Item::Events(_)))));
        assert!(matches!(other.next(), Some(Ok(Item::Gap(_)))));
        assert_eq!(word(other.next().unwrap().unwrap_err()), end);
        assert!(other.next().is_none());
    }
}
