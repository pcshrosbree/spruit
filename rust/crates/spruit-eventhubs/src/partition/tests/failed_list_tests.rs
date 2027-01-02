//! Small lists of files as in `small_list_tests.rs`, with requests that fail for good (decisions 0130 and 0134). The README beside the lists says what the keys mean.

use std::fs;
use std::future::Future;
use std::ops::Range;
use std::path::Path;
use std::pin::pin;
use std::task::{Context, Waker};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::runtime::{Builder, Runtime};
use tokio::time;

use super::Files;
use super::made_files::FileMaker;
use super::shared_time_tests::{ended, tries_of};
use super::shelf::{Answers, FAILURES, LIMIT, Shelf, a_panic, no_memory};
use super::small_list_tests::{end_in_words, items_of, limits, start_of};
use super::stored_read::{FailingRead, PARTS, StoredRead};
use crate::ReadError;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::partition::by_steps::{Search, Wants};
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::fetched_search::{AfterAFailure, FetchedSearch, SearchNext};
use crate::partition::file_source::FileSource;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::Unavailable;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::search::Place;
use crate::partition::search::Start;
use crate::partition::search::not_heard::NotHeard;
use crate::partition::sought::Sought;
use crate::partition::stored_files::{FirstStep, StoredFiles};
use crate::partition::{GapReason, Item};
use crate::retry::run::RequestError;
use crate::retry::steps::EndReason;
use crate::storage::partition_files::NotFetched;
use crate::{CaptureFile, EventHubsEvent, Timestamp};

/// How many lists there were when they were last changed. There can be more, and each is read.
const AT_LEAST: usize = 4_942;

fn second_of(file: usize) -> u64 {
    (u64::try_from(file).unwrap() + 1) * 10
}

/// `[0,0,null]` fails twice, and `[0]` each time.
fn fails_of(row: &Value) -> Option<usize> {
    let row = row.as_array().unwrap();
    let fails = row.iter().filter(|one| !one.is_null()).count();
    (fails < row.len()).then_some(fails)
}

/// Plays each list of a file with requests for so many bytes, and gives those with another stream.
fn different(
    name: &str,
    part: usize,
    answers_of: impl Fn(&Value, &Files) -> Vec<Answers>,
) -> (usize, Vec<String>) {
    let folder = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/partition-lists");
    let lists = fs::read_to_string(folder.join(name)).unwrap();
    let maker = FileMaker::new();
    let runtime = paused();
    let mut different = Vec::new();
    for (index, line) in lists.lines().enumerate() {
        let list: Value = serde_json::from_str(line).unwrap();
        let made = list["files"].as_array().unwrap().iter();
        let files = Files::with_states(made.map(|file| maker.make(file)));
        let start = &list["start"];
        let read = StoredRead::new(&files, part, start_of(start), limits());
        let read = FailingRead(read, &runtime);
        let time_over = list.get("time_over").and_then(Value::as_u64);
        let time_over = time_over.map(|file| second_of(usize::try_from(file).unwrap()));
        read.shelf()
            .answers_by(answers_of(&list["files"], &files), time_over);
        let read = read.inspect(|item| {
            if let Ok(Item::Events(events)) = item {
                events
                    .events()
                    .for_each(|event| is_as_it_stands(&event, &list["files"]));
            }
        });
        let (items, end) = items_of(read, |error, last| match error {
            NoMoreFiles::File(error) => end_in_words(&error, last, start, &files),
            NoMoreFiles::Request(error) => {
                let file = tries_of(&error) / FAILURES / 10 - 1;
                json!({ "error": "request-failed", "file": file, "event": null, "new_start": null, "last_given": last })
            }
        });
        if (&items, &end) != (&list["items"], &list["end"]) {
            different.push(format!(
                "line {}: {line}\n  the read: {items} {end}",
                index + 1
            ));
        }
    }
    (lists.lines().count(), different)
}

/// An item of the lists has no offset. So this looks whether a file has just this event, with the offset that stands there, and not with the one of a checkpoint.
fn is_as_it_stands(event: &EventHubsEvent<'_>, files: &Value) {
    let files = files.as_array().unwrap().iter();
    let blocks = files.flat_map(|file| file["blocks"].as_array().unwrap());
    let mut events = blocks.flat_map(|block| block.as_array().unwrap());
    let time = event.enqueued_time().unix_milliseconds();
    let it = json!([event.sequence_number(), time, event.offset()]);
    assert!(events.any(|other| *other == it), "{it}");
}

fn paused() -> Runtime {
    let mut builder = Builder::new_current_thread();
    builder.enable_time().start_paused(true).build().unwrap()
}

fn none_differs((count, different): (usize, Vec<String>), at_least: usize) {
    assert!(count >= at_least);
    let first: Vec<_> = different.iter().take(8).map(String::as_str).collect();
    assert!(
        different.is_empty(),
        "{} lists differ, such as\n{}",
        different.len(),
        first.join("\n")
    );
}

#[test]
fn every_list_with_failed_requests_gives_its_expected_stream() {
    for part in PARTS {
        let lists = different("failed-requests.jsonl", part, |files, _| {
            let files = files.as_array().unwrap().iter().enumerate();
            files
                .filter_map(|(index, file)| {
                    Some(Answers {
                        second: second_of(index),
                        bytes: 0..1,
                        fails: fails_of(file.get("fails")?),
                        with: None,
                    })
                })
                .collect()
        });
        none_differs(lists, AT_LEAST);
    }
}

/// Where the blocks of a file begin and end, up to its first fault.
fn blocks_of(bytes: &[u8]) -> Vec<Range<usize>> {
    let mut events = CaptureFile::open_with(bytes, limits()).unwrap().events();
    let mut ends = Vec::new();
    while let Ok(true) = events.read_stored(&mut EventBatch::new()) {
        ends.push(events.block_offset());
    }
    let mut ends = ends.into_iter().peekable();
    let mut blocks = Vec::new();
    while let Some(begin) = ends.next() {
        blocks.push(begin..ends.peek().copied().unwrap_or(bytes.len()));
    }
    blocks
}

#[test]
fn every_list_with_failures_at_single_blocks_gives_its_expected_stream() {
    let lists = different("failed-blocks.jsonl", usize::MAX, |files, made| {
        let files = files.as_array().unwrap().iter().enumerate();
        files
            .flat_map(|(index, file)| {
                let second = second_of(index);
                let whole = file.get("fails").map(|fails| Answers {
                    second,
                    bytes: 0..1,
                    fails: fails_of(fails),
                    with: None,
                });
                let single = file.get("block_fails").and_then(Value::as_array);
                let blocks = single.map(|rows| blocks_of(made.bytes(index)).into_iter().zip(rows));
                let blocks = blocks.into_iter().flatten();
                let blocks = blocks.filter(|(_, row)| !row.is_null());
                whole
                    .into_iter()
                    .chain(blocks.map(move |(bytes, row)| Answers {
                        second,
                        bytes,
                        fails: fails_of(row),
                        with: None,
                    }))
            })
            .collect()
    });
    none_differs(lists, 460);
}

/// The requests for this file fail so often, and then bring it.
fn failing(file: usize, fails: Option<usize>) -> Answers {
    Answers {
        second: second_of(file),
        bytes: 0..1,
        fails,
        with: None,
    }
}

/// Files with one event each.
fn one_each(numbers: &[i64]) -> Files {
    let maker = FileMaker::new();
    Files::with_states(numbers.iter().map(|number| {
        let event = json!([number, number * 1_000, number.to_string()]);
        maker.make(&json!({ "blocks": [[event]], "fault": null }))
    }))
}

/// A read of files alone that waits by hand, so that the test can let time pass between two requests.
async fn next_after(read: &mut StoredFiles, shelf: &Shelf, each: Duration) -> FilesNext {
    let list = shelf.list();
    loop {
        let next = read.next(shelf, &list);
        if !matches!(next, FilesNext::AfterAPart) {
            return next;
        }
        read.are_there().await;
        time::advance(each).await;
    }
}

fn number_of(next: &FilesNext) -> i64 {
    let FilesNext::Give(Item::Events(events)) = next else {
        panic!("no event");
    };
    events.events().next().unwrap().sequence_number()
}

/// The first failure begins the time that the further requests share, and a later one doesn't begin it anew. Once the start is found, each request has its own limit again.
#[tokio::test(start_paused = true)]
async fn the_requests_behind_the_first_failure_share_one_limit() {
    let second = Duration::from_secs(1);
    let shelf = Shelf::with(&one_each(&[5, 6, 7, 8]).listed());
    shelf.answers_by(vec![failing(1, Some(1)), failing(2, Some(1))], None);
    let mut read = StoredFiles::alone(4, Start::AtNumber(5), limits(), &shelf);
    for number in [5, 6, 7, 8] {
        let next = next_after(&mut read, &shelf, second * 10).await;
        assert_eq!(number_of(&next), number);
    }
    let seconds: Vec<_> = (shelf.limits().into_iter())
        .map(|(name, limit)| (name, limit.map(|limit| limit.as_secs())))
        .collect();
    let limits = [
        ("40.avro", Some(60)),
        ("30.avro", Some(60)),
        // Its failure was seen ten seconds after its request.
        ("20.avro", Some(60)),
        ("10.avro", Some(50)),
        ("20.avro", None),
        ("30.avro", None),
        ("40.avro", None),
    ];
    let limits = limits.map(|(name, limit)| (name.to_owned(), limit));
    assert_eq!(seconds, limits);
}

/// If the shared time is over, nobody asks for another file, and the error is that of the first failure.
#[tokio::test(start_paused = true)]
async fn once_the_shared_time_is_over_no_further_request_goes_out() {
    let shelf = Shelf::with(&one_each(&[5, 7, 8]).listed());
    shelf.answers_by(vec![failing(2, None), failing(1, None)], None);
    let mut read = StoredFiles::alone(3, Start::AtNumber(5), limits(), &shelf);
    let next = next_after(&mut read, &shelf, LIMIT).await;
    let FilesNext::Fail(NoMoreFiles::Request(error)) = next else {
        panic!("a failed request");
    };
    assert_eq!(tries_of(&error), second_of(2) * FAILURES + 1);
    assert_eq!(shelf.fetched(), ["30.avro", "20.avro"]);
}

/// Of several failures of one file, the last one gives the error. At the newest event, each file is asked for once, so there is one.
#[tokio::test(start_paused = true)]
async fn the_error_is_that_of_the_files_last_failure() {
    let resume = Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 6,
                enqueued_time: Timestamp::new(6_000),
            },
            offset: "6".to_owned(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    };
    for (start, failures) in [
        // On the way back, and in its one turn.
        (Start::AtNumber(6), 2),
        // For the first look too.
        (Start::Resume(resume), 3),
        (Start::Newest, 1),
    ] {
        let words = format!("{start:?}");
        let shelf = Shelf::with(&one_each(&[5, 7]).listed());
        shelf.answers_by(vec![failing(1, None)], None);
        let mut read = StoredFiles::alone(2, start, limits(), &shelf);
        let next = next_after(&mut read, &shelf, Duration::ZERO).await;
        let FilesNext::Fail(NoMoreFiles::Request(error)) = next else {
            panic!("{words}: a failed request");
        };
        assert_eq!(
            tries_of(&error),
            second_of(1) * FAILURES + failures,
            "{words}"
        );
        let list = shelf.list();
        assert!(
            matches!(read.next(&shelf, &list), FilesNext::End),
            "{words}"
        );
    }
}

/// The failure is no fault of the file, and no other try could help, so no start goes on without the file. Neither does a start at a time or at an offset, whatever the failed request. A file that storage refuses, or that Spruit can't ask for, is another matter: each search weighs it like a fault of that file.
#[tokio::test(start_paused = true)]
async fn these_failures_end_a_search_at_once() {
    let at_offset = Start::AtOffset {
        offset: "7".to_owned(),
        sequence_number: None,
    };
    for (start, can_help) in [
        (Start::AtNumber(5), false),
        (Start::Newest, false),
        (Start::AtTime(5_000), true),
        (at_offset, true),
    ] {
        let words = format!("{start:?}");
        let shelf = Shelf::with(&one_each(&[5, 7]).listed());
        if can_help {
            shelf.answers_by(vec![failing(0, Some(1)), failing(1, Some(1))], None);
        } else {
            shelf.fails();
        }
        let mut read = StoredFiles::alone(2, start, limits(), &shelf);
        let next = next_after(&mut read, &shelf, Duration::ZERO).await;
        assert!(
            matches!(next, FilesNext::Fail(NoMoreFiles::Request(_))),
            "{words}"
        );
        assert_eq!(shelf.fetched().len(), 1, "{words}");
    }
}

/// The files of a read that the hub's reader begins: there the first failed request ends each search.
#[tokio::test(start_paused = true)]
async fn a_read_that_the_hub_goes_on_with_ends_at_the_first_failure() {
    let shelf = Shelf::with(&one_each(&[5, 7]).listed());
    shelf.answers_by(vec![failing(1, Some(1))], None);
    let mut read = StoredFiles::new(2, Start::AtNumber(5), limits());
    let next = next_after(&mut read, &shelf, Duration::ZERO).await;
    assert!(matches!(next, FilesNext::Fail(NoMoreFiles::Request(_))));
    assert_eq!(shelf.fetched(), ["20.avro"]);
}

/// The shared time is over when the last failure is seen. If that is storage's, the first one counts. But the program hears of a panic of its strategy, of a lack of memory and of a mistake of
/// Spruit's own.
#[tokio::test(start_paused = true)]
async fn these_failures_are_heard_although_the_shared_time_is_over() {
    let mistake = || NotFetched::Request(RequestError::SpruitIsAtFault);
    for (with, comes) in [
        (
            None,
            format!(
                "{:?}",
                ended(EndReason::GivenUp, second_of(2) * FAILURES + 1)
            ),
        ),
        (
            Some(a_panic as fn() -> NotFetched),
            format!("{:?}", a_panic()),
        ),
        (Some(no_memory), format!("{:?}", no_memory())),
        (Some(mistake), format!("{:?}", mistake())),
    ] {
        let shelf = Shelf::with(&one_each(&[5, 6, 7]).listed());
        let last = Answers {
            with,
            ..failing(1, None)
        };
        shelf.answers_by(vec![failing(2, None), last], None);
        let mut read = StoredFiles::alone(3, Start::AtNumber(5), limits(), &shelf);
        let FilesNext::Fail(NoMoreFiles::Request(error)) =
            next_after(&mut read, &shelf, LIMIT).await
        else {
            panic!("{comes}: a failed request");
        };
        assert_eq!(format!("{error:?}"), comes);
        assert_eq!(shelf.fetched(), ["30.avro", "20.avro"]);
    }
}

/// A search that has no memory to note a file that hasn't answered.
struct WithoutMemory;

impl Search for WithoutMemory {
    type Found = ();

    fn has_read(&mut self, _: &mut Place<'_>) -> Result<Wants<()>, FilesError> {
        Ok(Wants::Nothing(()))
    }

    fn file_is_over(&mut self) -> Wants<()> {
        Wants::Nothing(())
    }

    fn has_failed(&mut self, error: FilesError) -> Result<Wants<()>, FilesError> {
        Err(error)
    }

    fn is_not_heard(&mut self) -> Result<Option<Wants<()>>, FilesError> {
        Err(ReadError::OutOfMemory.into())
    }
}

#[tokio::test(start_paused = true)]
async fn a_panic_is_heard_although_there_is_no_memory_to_note_its_file() {
    for (with, is_a_panic) in [(Some(a_panic as fn() -> NotFetched), true), (None, false)] {
        let shelf = Shelf::with(&one_each(&[5]).listed());
        let answer = Answers {
            with,
            ..failing(0, None)
        };
        shelf.answers_by(vec![answer], None);
        let (list, mut sought) = (shelf.list(), Sought::among(1));
        let begins = (WithoutMemory, Wants::File(0));
        let search = FetchedSearch::new(begins, AfterAFailure::GoesOn(shelf.limit_of_a_request()));
        let SearchNext::AfterAPart(mut search) = search.next(&mut sought, &shelf, &list, limits())
        else {
            panic!("it waits for the file");
        };
        search.are_there().await;
        let SearchNext::Fails(error) = search.next(&mut sought, &shelf, &list, limits()) else {
            panic!("it fails");
        };
        if is_a_panic {
            assert!(matches!(
                error,
                NoMoreFiles::Request(NotFetched::Request(RequestError::StrategyPanicked(_)))
            ));
        } else {
            let NoMoreFiles::File(FilesError::Read(ReadError::OutOfMemory)) = error else {
                panic!("no memory");
            };
        }
    }
}

/// More files than the lists have, two that never answer, and no limit, however long it takes. Each of the two is asked for once on the way back and once before the gap item. The error is that of
/// the first one in their order, and its last one.
#[tokio::test(start_paused = true)]
async fn of_several_files_that_never_answer_the_first_gives_its_last_error() {
    let day = Duration::from_secs(86_400);
    let shelf = Shelf::with(&one_each(&[5, 6, 7, 8, 9, 10, 11]).listed());
    shelf.has_no_limit();
    shelf.answers_by(vec![failing(3, None), failing(5, None)], None);
    let mut read = StoredFiles::alone(7, Start::AtNumber(4), limits(), &shelf);
    let FilesNext::Fail(NoMoreFiles::Request(error)) = next_after(&mut read, &shelf, day).await
    else {
        panic!("a failed request");
    };
    // The failures: 60 and 40 on the way back, then 40 and 60.
    assert_eq!(tries_of(&error), second_of(3) * FAILURES + 3);
    let back = [70, 60, 50, 40, 30, 20, 10];
    let asked = back.iter().chain(&[40, 60]);
    let asked: Vec<_> = asked.map(|second| format!("{second}.avro")).collect();
    assert_eq!(shelf.fetched(), asked);
    assert!(shelf.limits().iter().all(|(_, limit)| limit.is_none()));
}

/// One look at whether the bytes are there, and then the program gives up the wait.
fn gives_up_a_wait(read: &mut StoredFiles) {
    let mut wait = pin!(read.are_there());
    let looks = wait.as_mut().poll(&mut Context::from_waker(Waker::noop()));
    assert!(looks.is_pending());
}

/// The program gives up a wait that has begun, and asks again before the bytes are there. The request stays the same one, in the step of the first checkpoint, in a search and behind it.
#[tokio::test(start_paused = true)]
async fn who_asks_again_while_a_request_is_under_way_gets_no_second_one() {
    let shelf = Shelf::with(&one_each(&[5, 6]).listed());
    let list = shelf.list();
    shelf.answers_so_many_fetches(0);
    let mut at_the_end = StoredFiles::alone(2, Start::Newest, limits(), &shelf);
    for _ in 0..2 {
        let step = at_the_end.finds_the_first_checkpoint(&shelf, &list);
        assert!(matches!(step, FirstStep::AfterAPart));
        gives_up_a_wait(&mut at_the_end);
        let next = at_the_end.next(&shelf, &list);
        assert!(matches!(next, FilesNext::AfterAPart));
        gives_up_a_wait(&mut at_the_end);
    }
    assert_eq!(shelf.fetched(), ["20.avro"]);
    shelf.answers_so_many_fetches(1);
    at_the_end.are_there().await;
    let step = at_the_end.finds_the_first_checkpoint(&shelf, &list);
    assert!(matches!(step, FirstStep::Done));
    assert!(at_the_end.first_checkpoint().is_some());

    // The search for number 5 looks at both files. Then the read goes on into the second one.
    let mut behind_it = StoredFiles::alone(2, Start::AtNumber(5), limits(), &shelf);
    shelf.answers_so_many_fetches(3);
    let next = next_after(&mut behind_it, &shelf, Duration::ZERO).await;
    assert_eq!(number_of(&next), 5);
    for _ in 0..2 {
        let next = behind_it.next(&shelf, &list);
        assert!(matches!(next, FilesNext::AfterAPart));
        gives_up_a_wait(&mut behind_it);
    }
    assert_eq!(
        shelf.fetched(),
        ["20.avro", "20.avro", "10.avro", "20.avro"]
    );
    shelf.answers_so_many_fetches(4);
    behind_it.are_there().await;
    assert_eq!(number_of(&behind_it.next(&shelf, &list)), 6);
}

/// The files go on right behind the checkpoint's event, but what they have shown before would end the read: another history, or a file that has gone. So the last file, which has failed twice, is
/// asked once more. It has the checkpoint's event itself, and then nothing of that counts. No list has this.
#[tokio::test(start_paused = true)]
async fn the_right_next_number_is_not_enough_if_the_read_would_end_all_the_same() {
    let gone = json!({ "blocks": [], "fault": "file-gone" });
    let before = json!({ "blocks": [[[4, 4_000, "4"]]], "fault": null });
    let of_another_history = json!({ "blocks": [[[4, 1_000_000, "4"]]], "fault": null });
    for (case, first) in [
        ("another history", vec![of_another_history]),
        ("a file that has gone", vec![before, gone]),
    ] {
        let next = json!({ "blocks": [[[6, 6_000, "other"]]], "fault": null });
        let last = json!({ "blocks": [[[5, 5_000, "5"], [6, 6_000, "6"]]], "fault": null });
        let maker = FileMaker::new();
        let files: Vec<_> = first.into_iter().chain([next, last]).collect();
        let count = files.len();
        let shelf =
            Shelf::with(&Files::with_states(files.iter().map(|file| maker.make(file))).listed());
        shelf.answers_by(vec![failing(count - 1, Some(2))], None);
        let resume = Resume {
            event: Reference {
                position: EventPosition {
                    sequence_number: 5,
                    enqueued_time: Timestamp::new(5_000),
                },
                offset: "5".to_owned(),
            },
            side: Side::After { merge_time: None },
            past_unreadable: false,
        };
        let mut read = StoredFiles::alone(count, Start::Resume(resume), limits(), &shelf);
        let next = next_after(&mut read, &shelf, Duration::ZERO).await;
        let FilesNext::Give(Item::Events(events)) = next else {
            panic!("{case}: no event");
        };
        let offsets: Vec<_> = (events.events())
            .map(|event| event.offset().to_owned())
            .collect();
        assert_eq!(offsets, ["6"], "{case}");
        // Its third request goes out only once the way forward has come to the other 6.
        let fetched = shelf.fetched();
        let last = format!("{count}0.avro");
        let before = format!("{}0.avro", count - 1);
        assert!(fetched.ends_with(&[before, last.clone()]), "{case}");
        let asked = fetched.iter().filter(|name| **name == last).count();
        assert_eq!(asked, 3, "{case}");
    }
}

/// A number falls in the first block of the file that the first look has chosen, and the request for its second block fails. The first look needed no more of that file. So only the one turn on
/// the way forward is left for it, and when that fails too, the file behind it that has gone decides. Had the first look asked as well, the third request would have brought the block.
#[tokio::test(start_paused = true)]
async fn the_first_look_does_not_ask_again_for_what_it_did_not_need() {
    let maker = FileMaker::new();
    let first =
        json!({ "blocks": [[[4, 4_000, "4"], [3, 3_000, "3"]], [[5, 5_000, "5"]]], "fault": null });
    let gone = json!({ "blocks": [], "fault": "file-gone" });
    let files = Files::with_states([&first, &gone].map(|file| maker.make(file)));
    let shelf = Shelf::with(&files.listed());
    let second_block = blocks_of(files.bytes(0))[1].clone();
    shelf.answers_by(
        vec![Answers {
            second: 10,
            bytes: second_block,
            fails: Some(2),
            with: None,
        }],
        None,
    );
    let resume = Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 5,
                enqueued_time: Timestamp::new(5_000),
            },
            offset: "5".to_owned(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    };
    let mut read = StoredFiles::alone(2, Start::Resume(resume), limits(), &shelf);
    let next = next_after(&mut read, &shelf, Duration::ZERO).await;
    let FilesNext::Fail(NoMoreFiles::File(FilesError::Unavailable(file))) = next else {
        panic!("the second file has gone");
    };
    assert_eq!(file.why, Unavailable::Gone);
    assert_eq!(
        shelf.fetched(),
        ["20.avro", "10.avro", "10.avro", "20.avro"]
    );
}

/// A file that has failed is asked once more on the way back, and once on the way forward or before a bad end, which is one turn together. Once it has had that one, no way back asks it
/// any more.
#[test]
fn a_file_that_has_not_answered_has_each_turn_only_once() {
    let failed = || {
        let mut files = NotHeard::default();
        files.fails(1).unwrap();
        files
    };

    let mut back = failed();
    assert_eq!(back.next_on_the_way_back(2), Some(1));
    back.fails(1).unwrap();
    assert!(!back.asks_on_the_way_back(1));
    assert!(back.asks_on_the_way_forward(1));
    assert!(!back.asks_on_the_way_forward(1));
    assert_eq!(back.next_turn(0, None), None);

    let mut forward = failed();
    assert_eq!(forward.next_turn(0, None), Some(1));
    assert!(!forward.asks_on_the_way_forward(1));
    assert!(!forward.asks_on_the_way_back(1));
    assert_eq!(forward.next_on_the_way_back(2), None);
}

/// Two files have an event with the checkpoint's number and time, and neither has its offset. The later one counts, though it answers only when it is asked again. It comes out with its own
/// offset, and not with that of the checkpoint or of the other file. The lists can't tell these apart.
#[tokio::test(start_paused = true)]
async fn the_event_has_the_offset_of_the_file_that_was_chosen() {
    let maker = FileMaker::new();
    let events = [(5, "a"), (5, "b"), (6, "c")];
    let files = events.map(|(number, offset)| {
        maker.make(&json!({ "blocks": [[[number, number * 1_000, offset]]], "fault": null }))
    });
    let shelf = Shelf::with(&Files::with_states(files).listed());
    shelf.answers_by(vec![failing(1, Some(1))], None);
    let resume = Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 5,
                enqueued_time: Timestamp::new(5_000),
            },
            offset: "checkpoint".to_owned(),
        },
        side: Side::At,
        past_unreadable: false,
    };
    let mut read = StoredFiles::alone(3, Start::Resume(resume), limits(), &shelf);
    let FilesNext::Give(Item::Gap(gap)) = next_after(&mut read, &shelf, Duration::ZERO).await
    else {
        panic!("it is a probable match");
    };
    assert_eq!(gap.reason, GapReason::PositionUnproven);
    let FilesNext::Give(Item::Events(events)) = next_after(&mut read, &shelf, Duration::ZERO).await
    else {
        panic!("the event");
    };
    let offsets: Vec<_> = events
        .events()
        .map(|event| event.offset().to_owned())
        .collect();
    assert_eq!(offsets, ["b"]);
    let asked = ["30.avro", "20.avro", "10.avro", "20.avro"];
    assert_eq!(shelf.fetched(), asked);
}
