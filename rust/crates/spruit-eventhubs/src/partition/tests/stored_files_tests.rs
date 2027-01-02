//! A read of files from storage gives the stream of the same files in memory, from any start and with parts of any size. The bytes come from a [`Shelf`].

use std::fmt::Write as _;
use std::future::Future;
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use proptest::collection::vec;
use proptest::prelude::*;
use serde_json::{Value, json};

use super::made_files::{FileMaker, MOST_RECORDS};
use super::random_lists::{a_file, a_start, made};
use super::shelf::{Break, Shelf};
use super::stored_read::StoredRead;
use super::{Files, ReadOfFiles};
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::file_source::NoMoreBytes;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::resume::{AtTheCheckpoint, Reference, Resume, Side};
use crate::partition::search::Start;
use crate::partition::stored_files::{FirstStep, Looked, StoredFiles};
use crate::partition::{FilesRead, GapReason, Item};
use crate::storage::partition_files::NotFetched;
use crate::{ReadError, Timestamp};

fn limits() -> Limits {
    Limits {
        max_block_records: MOST_RECORDS,
        ..Limits::default()
    }
}

/// One item, with all that the program sees of it, and the file of the last event.
fn shown(item: &Result<Item, FilesError>, last_event_in: Option<usize>) -> String {
    let mut words = String::new();
    match item {
        Ok(Item::Events(events)) => {
            for event in events.events() {
                let times = (event.enqueued_time(), event.merge_time());
                let offset = event.offset();
                write!(words, "{} {times:?} {offset} ", event.sequence_number()).unwrap();
            }
        }
        Ok(Item::Gap(gap)) => write!(words, "{gap:?}").unwrap(),
        Err(error) => write!(words, "{error:?} {error}").unwrap(),
    }
    write!(words, " in {last_event_in:?}").unwrap();
    words
}

fn from_memory(files: &[ListedFile<'_>], start: Start) -> Vec<String> {
    let mut read = FilesRead::new(files, start, limits());
    let mut all = Vec::new();
    while let Some(item) = read.next() {
        all.push(shown(&item, read.last_event_in()));
    }
    all
}

/// Each answer is there at once. A failed request ends it with one word.
fn from_storage(shelf: &Shelf, start: Start) -> Vec<String> {
    let list = shelf.list();
    let mut read = StoredFiles::new(list.len(), start, limits());
    let mut all = Vec::new();
    loop {
        let item = match read.next(shelf, &list) {
            FilesNext::AfterAPart => {
                let there = pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
                assert_eq!(there, Poll::Ready(()));
                continue;
            }
            FilesNext::Give(item) => Ok(item),
            FilesNext::Fail(NoMoreFiles::File(error)) => Err(error),
            FilesNext::Fail(NoMoreFiles::Request(_)) => {
                all.push("request failed".to_owned());
                continue;
            }
            FilesNext::End => return all,
        };
        all.push(shown(&item, read.last_event_in()));
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(6_000))]

    #[test]
    fn files_from_storage_give_the_stream_of_those_in_memory(
        files in vec(a_file(), 0..6),
        start in a_start(),
        part in prop_oneof![1_usize..40, 40_usize..600, Just(usize::MAX)],
    ) {
        let maker = FileMaker::new();
        let files = Files::with_states(made(&files).iter().map(|file| maker.make(file)));
        let listed = files.listed();
        let shelf = Shelf::with(&listed);
        shelf.gives_parts_of(part);
        prop_assert_eq!(
            from_storage(&shelf, start.clone()),
            from_memory(&listed, start)
        );
    }

    /// A start behind all events knows the last one of the files. A fault that it meets on its way ends the read.
    #[test]
    fn a_start_behind_the_files_knows_their_last_event(
        files in vec(a_file(), 0..6),
        part in prop_oneof![1_usize..40, 40_usize..600],
        is_a_time in any::<bool>(),
    ) {
        let maker = FileMaker::new();
        let files = made(&files);
        // A time has to be usable too, and the search for one goes over every file. The one for a number goes back to the last file with an event.
        let last_of = |file: &Value| {
            let blocks = file["blocks"].as_array().unwrap().iter();
            let events: Vec<_> = blocks.flat_map(|block| block.as_array().unwrap()).collect();
            let numbers = events.iter().map(|event| event[0].as_i64());
            let falls = !numbers.is_sorted_by(|one, next| one < next);
            let without_time = is_a_time && events.iter().any(|event| event[1].is_null());
            if falls || without_time || !file["fault"].is_null() {
                return Some("a fault".to_owned());
            }
            (events.last()).map(|last| {
                let time = last[1].as_i64().map(Timestamp::new);
                format!("{} {time:?} {}", last[0], last[2])
            })
        };
        let expected = if is_a_time {
            let all: Vec<_> = files.iter().filter_map(last_of).collect();
            let fault = all.iter().find(|one| *one == "a fault");
            fault.or(all.last()).cloned()
        } else {
            files.iter().rev().find_map(last_of)
        };
        let shelf = Shelf::with(&Files::with_states(files.iter().map(|file| maker.make(file))).listed());
        shelf.gives_parts_of(part);
        let list = shelf.list();
        let start = if is_a_time {
            Start::AtTime(1_000_000_000)
        } else {
            Start::AtNumber(1_000)
        };
        let mut read = StoredFiles::new(list.len(), start, limits());
        let last = match next_of(&mut read, &shelf) {
            FilesNext::End => {
                let last = read.take_their_last_event();
                last.map(|last| {
                    let (number, time) = (last.sequence_number, last.enqueued_time);
                    format!("{number} {time:?} {:?}", last.offset)
                })
            }
            FilesNext::Fail(NoMoreFiles::File(_)) => Some("a fault".to_owned()),
            FilesNext::Fail(NoMoreFiles::Request(_)) | FilesNext::Give(_) | FilesNext::AfterAPart => {
                panic!("no event is so late")
            }
        };
        prop_assert_eq!(last, expected);
    }

    /// From some place on, no byte of one file comes: the request fails for good, or the file has changed. The blocks that are whole count, and it makes no difference where a part ends.
    #[test]
    fn a_file_that_breaks_off_gives_the_same_with_parts_of_any_size(
        files in vec(a_file(), 1..6),
        start in a_start(),
        part in prop_oneof![1_usize..40, 40_usize..600],
        (which, place) in (any::<prop::sample::Index>(), any::<prop::sample::Index>()),
        fails in any::<bool>(),
    ) {
        let maker = FileMaker::new();
        let files = Files::with_states(made(&files).iter().map(|file| maker.make(file)));
        let listed = files.listed();
        let which = which.index(listed.len());
        let length = match listed[which].content {
            Content::Bytes(bytes) => bytes.len(),
            Content::Unavailable(_) => 1,
        };
        let with = if fails { Break::Fails } else { Break::Changed };
        let gives = |part| {
            let shelf = Shelf::with(&listed);
            shelf.gives_parts_of(part);
            shelf.breaks((u64::try_from(which).unwrap() + 1) * 10, place.index(length), with);
            from_storage(&shelf, start.clone())
        };
        prop_assert_eq!(gives(part), gives(usize::MAX));
    }
}

/// Files with these numbers. Each is a block of its own.
fn files_of<const N: usize>(numbers: [&[i64]; N]) -> Files {
    let maker = FileMaker::new();
    Files::with_states(numbers.map(|numbers| {
        let blocks = numbers
            .iter()
            .map(|number| json!([[number, number * 1_000, number.to_string()]]));
        maker.make(&json!({ "blocks": blocks.collect::<Vec<_>>(), "fault": null }))
    }))
}

/// Three files: 1 to 3, 5 to 7 and 9. Each number is a block of its own.
fn three_files() -> Shelf {
    Shelf::with(&files_of([&[1, 2, 3], &[5, 6, 7], &[9]]).listed())
}

/// The files that were asked for up to the first item, each once for as long as no other one came between.
fn asked_for(shelf: &Shelf, start: Start) -> Vec<String> {
    let list = shelf.list();
    let mut read = StoredFiles::new(list.len(), start, limits());
    while let FilesNext::AfterAPart = read.next(shelf, &list) {
        let there = pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
        assert_eq!(there, Poll::Ready(()));
    }
    let mut asked = shelf.fetched();
    asked.dedup();
    asked
}

fn behind(number: i64) -> Start {
    Start::Resume(Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: number,
                enqueued_time: Timestamp::new(number * 1_000),
            },
            offset: number.to_string(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    })
}

/// A file too many makes no difference to the stream. It costs a request, and a start near the end is to need few.
#[test]
fn each_search_asks_for_no_file_that_it_does_not_need() {
    let at_offset = |offset: &str| Start::AtOffset {
        offset: offset.to_owned(),
        sequence_number: None,
    };
    let (one, two, three) = ("10.avro", "20.avro", "30.avro");
    for (start, asked) in [
        (Start::Earliest, vec![one]),
        (Start::Newest, vec![three]),
        // The place is in the last file that begins early enough.
        (Start::AtNumber(9), vec![three]),
        (Start::AtNumber(6), vec![three, two]),
        // No event has it. The one behind it begins the next file.
        (Start::AtNumber(8), vec![three, two, three]),
        (Start::AtNumber(0), vec![three, two, one]),
        (behind(6), vec![three, two]),
        // The event is the last one of its file.
        (behind(7), vec![three, two, three]),
        // These begin at the first file, whatever comes.
        (Start::AtTime(6_000), vec![one, two]),
        (at_offset("9"), vec![one, two, three]),
    ] {
        let words = format!("{start:?}");
        assert_eq!(asked_for(&three_files(), start), asked, "{words}");
    }
}

/// No file that the search passes on its way back is read to its end: one part says where it begins. With the first file, the search is over.
#[test]
fn the_way_back_asks_for_one_part_of_each_file() {
    let files = files_of([&[1, 2, 3], &[5, 6, 7], &[9, 10, 11]]);
    let listed = files.listed();
    for start in [Start::AtNumber(0), behind(0)] {
        let words = format!("{start:?}");
        let shelf = Shelf::with(&listed);
        // A part holds the first block of each file, and no file fits into one.
        let lengths = [10, 20, 30].map(|second| shelf.length(second));
        shelf.gives_parts_of(lengths.into_iter().min().unwrap() - 1);
        asked_for(&shelf, start);
        assert_eq!(
            shelf.fetched(),
            ["30.avro", "20.avro", "10.avro"],
            "{words}"
        );
    }
}

/// The first file has lost its end, and the request for it says so. What the search finds in front of that comes out, and nobody asks a second time for the rest.
#[test]
fn a_file_that_has_broken_off_in_a_search_is_not_asked_for_again() {
    for with in [Break::Fails, Break::Changed] {
        let shelf = three_files();
        let list = shelf.list();
        shelf.breaks(10, shelf.length(10) - 1, with);
        let start = Start::AtTime(1_000);
        let mut read = StoredFiles::new(list.len(), start, limits());
        let given: Vec<_> = (0..2)
            .map(|_| numbers_of(next_of(&mut read, &shelf)))
            .collect();
        assert_eq!(given, [[1], [2]], "{with:?}");
        breaks_off(next_of(&mut read, &shelf), with, "10.avro", 2, Some(5));
        let fetched = shelf.fetched();
        let first = fetched.iter().filter(|name| *name == "10.avro").count();
        assert_eq!(first, 1, "{with:?}");
    }
}

/// The request for the last file fails behind its first event. That event alone says that the start lies further back, so the files before it are asked for as if nothing had happened.
#[test]
fn a_failure_that_the_way_back_does_not_need_stays_with_its_file() {
    for with in [Break::Fails, Break::Changed] {
        let shelf = Shelf::with(&files_of([&[1, 2], &[5, 6, 7], &[8, 9]]).listed());
        let list = shelf.list();
        shelf.breaks(30, shelf.length(30) - 1, with);
        let mut read = StoredFiles::new(list.len(), Start::AtNumber(6), limits());
        let given: Vec<_> = (0..3)
            .map(|_| numbers_of(next_of(&mut read, &shelf)))
            .collect();
        assert_eq!(given, [[6], [7], [8]], "{with:?}");
        breaks_off(next_of(&mut read, &shelf), with, "30.avro", 8, None);
        assert_eq!(
            shelf.fetched(),
            ["30.avro", "20.avro", "30.avro"],
            "{with:?}"
        );
    }
}

/// The read ends with what the request for this file has said.
fn breaks_off(next: FilesNext, with: Break, name: &str, last: i64, new_start: Option<i64>) {
    match (next, with) {
        (FilesNext::Fail(NoMoreFiles::Request(NotFetched::Circle)), Break::Fails) => {}
        (FilesNext::Fail(NoMoreFiles::File(FilesError::Unavailable(file))), Break::Changed) => {
            assert_eq!(file.why, Unavailable::Changed);
            assert_eq!(file.file.unwrap().to_string(), name);
            assert_eq!(
                (file.last_sequence_number, file.new_start),
                (Some(last), new_start)
            );
        }
        _ => panic!("{name}, {with:?}: another end"),
    }
}

/// Its first event is later than the checkpoint's and has a lower number, as after a step back of the clock. No file comes before it, so one request is enough to go on behind the event.
#[test]
fn a_first_file_that_begins_too_late_for_the_checkpoint_is_asked_for_once() {
    let file = json!({ "blocks": [[[4, 6_000, "4"], [6, 7_000, "6"]]], "fault": null });
    let shelf = Shelf::with(&Files::with_states([FileMaker::new().make(&file)]).listed());
    let mut read = StoredFiles::new(1, behind(5), limits());
    let FilesNext::Give(Item::Gap(gap)) = next_of(&mut read, &shelf) else {
        panic!("event 5 is missing");
    };
    assert_eq!(gap.reason, GapReason::FilesPositionMissing);
    assert_eq!(numbers_of(next_of(&mut read, &shelf)), [6]);
    assert!(matches!(next_of(&mut read, &shelf), FilesNext::End));
    assert_eq!(shelf.fetched(), ["10.avro"]);
}

/// The second file begins too late for the checkpoint too, but the first one holds the event and one more. So the second one counts only behind that.
#[test]
fn a_second_file_that_begins_too_late_for_the_checkpoint_hides_no_event_before_it() {
    let files = [
        json!({ "blocks": [[[5, 5_000, "5"], [6, 5_500, "6"]]], "fault": null }),
        json!({ "blocks": [[[4, 6_000, "4"]]], "fault": null }),
    ];
    let files = Files::with_states(files.map(|file| FileMaker::new().make(&file)));
    let shelf = Shelf::with(&files.listed());
    let mut read = StoredFiles::new(2, behind(5), limits());
    assert_eq!(numbers_of(next_of(&mut read, &shelf)), [6]);
    assert!(matches!(
        next_of(&mut read, &shelf),
        FilesNext::Fail(NoMoreFiles::File(_))
    ));
    assert_eq!(shelf.fetched(), ["20.avro", "10.avro", "20.avro"]);
}

/// What comes next, with each answer there at once.
fn next_of(read: &mut StoredFiles, shelf: &Shelf) -> FilesNext {
    let list = shelf.list();
    loop {
        let next = read.next(shelf, &list);
        let FilesNext::AfterAPart = next else {
            return next;
        };
        let there = pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
        assert_eq!(there, Poll::Ready(()));
    }
}

fn numbers_of(next: FilesNext) -> Vec<i64> {
    let FilesNext::Give(Item::Events(events)) = next else {
        panic!("no event");
    };
    events
        .events()
        .map(|event| event.sequence_number())
        .collect()
}

/// If the call is dropped while bytes are on their way, the next one goes on with the same request.
#[test]
fn a_dropped_call_loses_nothing_of_a_search() {
    let shelf = three_files();
    let list = shelf.list();
    shelf.answers_so_many_fetches(1);
    let mut read = StoredFiles::new(list.len(), Start::AtNumber(6), limits());
    let waits = |read: &mut StoredFiles| {
        pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()))
    };
    assert!(matches!(read.next(&shelf, &list), FilesNext::AfterAPart));
    assert_eq!(waits(&mut read), Poll::Ready(()));
    assert!(matches!(read.next(&shelf, &list), FilesNext::AfterAPart));
    for _ in ["one call", "another one"] {
        assert_eq!(waits(&mut read), Poll::Pending);
    }
    assert_eq!(shelf.fetched(), ["30.avro", "20.avro"]);
    shelf.answers_so_many_fetches(2);
    assert_eq!(waits(&mut read), Poll::Ready(()));
    let FilesNext::Give(Item::Events(events)) = read.next(&shelf, &list) else {
        panic!("no event");
    };
    let numbers: Vec<_> = events
        .events()
        .map(|event| event.sequence_number())
        .collect();
    assert_eq!(numbers, [6]);
    assert_eq!(shelf.fetched(), ["30.avro", "20.avro"]);
}

/// The list says that a file is in the archive tier. So nobody asks for it, and the stream is the one that comes if storage says so.
#[test]
fn a_search_asks_for_no_file_that_the_list_rules_out() {
    for second in [10, 20, 30] {
        for start in [
            Start::Newest,
            Start::AtNumber(6),
            Start::AtNumber(4),
            behind(6),
            behind(3),
        ] {
            let by_the_list = three_files();
            by_the_list.rules_out(second, || {
                NoMoreBytes::Unavailable(Unavailable::InArchiveTier)
            });
            let by_storage = three_files();
            by_storage.puts(second, 0, Err(Unavailable::InArchiveTier));
            let words = format!("{second}, {start:?}");
            assert_eq!(
                from_storage(&by_the_list, start.clone()),
                from_storage(&by_storage, start),
                "{words}"
            );
            assert!(
                !by_the_list.fetched().contains(&format!("{second}.avro")),
                "{words}"
            );
        }
    }
}

/// A request for the last file, where each of these searches begins, fails for good. The read ends with that failure, and no item comes before it. It does so too if
/// it can't even ask for the file, for a reason that is no fault of that file.
#[test]
fn a_failed_request_ends_a_search_and_nothing_comes_before_it() {
    for start in [
        Start::Newest,
        Start::AtNumber(0),
        Start::AtNumber(6),
        behind(6),
        behind(3),
    ] {
        let words = format!("{start:?}");
        let shelf = three_files();
        shelf.breaks(30, 0, Break::Fails);
        assert_eq!(
            from_storage(&shelf, start.clone()),
            ["request failed"],
            "{words}"
        );
        assert_eq!(shelf.fetched(), ["30.avro"], "{words}");
        let shelf = three_files();
        shelf.rules_out(30, || NoMoreBytes::Failed(NotFetched::Circle));
        assert_eq!(from_storage(&shelf, start), ["request failed"], "{words}");
        assert!(shelf.fetched().is_empty(), "{words}");
    }
}

/// Nothing has come out, and the event of the checkpoint is the last one.
#[test]
fn a_read_that_goes_on_behind_the_last_event_knows_its_file() {
    let shelf = Shelf::with(&files_of([&[5], &[]]).listed());
    let list = shelf.list();
    let Start::Resume(resume) = behind(5) else {
        panic!("a checkpoint");
    };
    let mut read = StoredFiles::not_begun(list.len(), limits());
    let comes = |read: &mut StoredFiles| {
        let there = pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
        assert_eq!(there, Poll::Ready(()));
    };
    let found = loop {
        match read.looks_for_the_checkpoint(&resume, &shelf, &list) {
            Looked::AfterAPart => comes(&mut read),
            Looked::Found(found) => break found,
            Looked::Ends => panic!("both files can be read"),
        }
    };
    assert!(matches!(found, AtTheCheckpoint::Settled));
    for _ in ["the first answer", "the one behind it"] {
        assert!(matches!(next_of(&mut read, &shelf), FilesNext::End));
    }
    // From the last file back to the one with the event, and on behind it.
    assert_eq!(shelf.fetched(), ["20.avro", "10.avro", "20.avro"]);
    assert_eq!(read.last_event_in(), Some(0));
}

/// The event has another offset than the checkpoint's and ends its file, and the next file is damaged. The item for that is known at once. So it comes before the look for the place where a
/// new read can start, which needs the third file.
#[test]
fn the_item_for_a_probable_match_does_not_wait_for_a_new_start() {
    let maker = FileMaker::new();
    let files = [
        json!({ "blocks": [[[5, 5_000, "another"]]], "fault": null }),
        json!({ "blocks": [], "fault": "bad-sync-marker" }),
        json!({ "blocks": [[[7, 7_000, "7"]]], "fault": null }),
    ];
    let files = Files::with_states(files.iter().map(|file| maker.make(file)));
    let shelf = Shelf::with(&files.listed());
    let mut read = StoredFiles::new(files.listed().len(), behind(5), limits());
    let FilesNext::Give(Item::Gap(gap)) = next_of(&mut read, &shelf) else {
        panic!("the item comes first");
    };
    assert_eq!(gap.reason, GapReason::PositionUnproven);
    let fetched = || {
        shelf
            .fetched()
            .iter()
            .filter(|name| *name == "30.avro")
            .count()
    };
    // Once on the way back.
    assert_eq!(fetched(), 1);
    assert!(matches!(
        next_of(&mut read, &shelf),
        FilesNext::Fail(NoMoreFiles::File(_))
    ));
    assert_eq!(fetched(), 2);
}

/// The numbers begin again in the second file, as in another history. Inside a file they rise, so that is no fault. The search for a time goes from the one into the other. The one for a
/// number begins with the last file that can hold it, and needs no other.
#[test]
fn numbers_that_begin_again_in_the_next_file_are_no_fault() {
    for (start, fetched) in [
        (Start::AtNumber(10), vec!["20.avro"]),
        (Start::AtTime(10_000), vec!["10.avro", "20.avro"]),
    ] {
        let shelf = Shelf::with(&files_of([&[5, 6], &[1, 2]]).listed());
        let words = format!("{start:?}");
        let mut read = StoredFiles::new(2, start, limits());
        assert!(
            matches!(next_of(&mut read, &shelf), FilesNext::End),
            "{words}"
        );
        let last = read.take_their_last_event().unwrap();
        assert_eq!(last.sequence_number, 2, "{words}");
        assert_eq!(shelf.fetched(), fetched, "{words}");
    }
}

/// As from memory: the error comes once, and nothing behind it.
#[test]
fn without_memory_for_the_first_checkpoint_a_read_from_storage_ends() {
    let files = files_of([&[1, 2]]);
    let mut read = StoredRead::new(&files, usize::MAX, Start::Earliest, limits());
    read.has_no_memory_for_the_first_checkpoint();
    assert!(matches!(
        read.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(read.next().is_none());
    assert_eq!(read.first_checkpoint(), Some(Start::Earliest));
}

/// The step looks for the end of the files, and a request fails on the way: that error comes once, and nobody can name a place.
#[test]
fn a_request_that_fails_in_the_first_step_ends_the_read() {
    let shelf = three_files();
    let list = shelf.list();
    shelf.fails();
    let mut read = StoredFiles::alone(list.len(), Start::Newest, limits(), &shelf);
    let mut step = || match read.finds_the_first_checkpoint(&shelf, &list) {
        FirstStep::AfterAPart => {
            let there = pin!(read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
            assert_eq!(there, Poll::Ready(()));
            None
        }
        over @ (FirstStep::Done | FirstStep::Fail(_)) => Some(over),
    };
    assert!(step().is_none());
    assert!(matches!(
        step(),
        Some(FirstStep::Fail(NoMoreFiles::Request(NotFetched::Circle)))
    ));
    assert!(matches!(step(), Some(FirstStep::Done)));
    assert_eq!(read.first_checkpoint(), None);
    assert!(matches!(read.next(&shelf, &list), FilesNext::End));
}

/// A listed file without an ETag is like a damaged one, and so is one of 0 bytes: a start can do without it where it could do without that, and the error says where a new read can start.
#[test]
fn a_start_goes_past_a_listed_file_that_cannot_be_read() {
    goes_past(Unavailable::WithoutEtag, || {
        NoMoreBytes::Unavailable(Unavailable::WithoutEtag)
    });
    goes_past(Unavailable::Empty, || {
        NoMoreBytes::Unavailable(Unavailable::Empty)
    });
}

/// Somebody has to act on each of these. So no start does without the file if it can matter, and the error names no new one. But a search weighs the fault only when it knows that: it can find
/// its event elsewhere first.
#[test]
fn a_file_on_which_somebody_has_to_act_ends_a_start_only_if_it_matters() {
    ends_a_start_only_if_it_matters(Unavailable::LengthNotKnown, || {
        NoMoreBytes::Unavailable(Unavailable::LengthNotKnown)
    });
    ends_a_start_only_if_it_matters(Unavailable::Refused(None), || {
        NoMoreBytes::Unavailable(Unavailable::Refused(None))
    });
    ends_a_start_only_if_it_matters(Unavailable::NotWhatWasAskedFor(None), || {
        NoMoreBytes::Unavailable(Unavailable::NotWhatWasAskedFor(None))
    });
    ends_a_start_only_if_it_matters(Unavailable::NoAddress, || {
        NoMoreBytes::Unavailable(Unavailable::NoAddress)
    });
    ends_a_start_only_if_it_matters(Unavailable::TooLong { length: 9 }, || {
        NoMoreBytes::Unavailable(Unavailable::TooLong { length: 9 })
    });
}

fn ends_a_start_only_if_it_matters(why: Unavailable, ruled_out: fn() -> NoMoreBytes) {
    let ruling_out = |second| {
        let shelf = three_files();
        shelf.rules_out(second, ruled_out);
        shelf
    };
    let fails = |read: &mut StoredFiles, shelf: &Shelf, words: &str| {
        let FilesNext::Fail(NoMoreFiles::File(FilesError::Unavailable(file))) =
            next_of(read, shelf)
        else {
            panic!("{words}: the file's error");
        };
        assert_eq!((file.why, file.new_start), (why, None), "{words}");
    };
    let Start::Resume(resume) = behind(4) else {
        panic!("a checkpoint");
    };
    let past = Start::Resume(Resume {
        past_unreadable: true,
        ..resume
    });
    for (second, start) in [(30, Start::Newest), (20, past), (20, behind(4))] {
        let words = format!("{start:?} {why:?}");
        let shelf = ruling_out(second);
        fails(&mut StoredFiles::new(3, start, limits()), &shelf, &words);
    }

    // On the way back to a number or a checkpoint's event, and on the way forward to an offset, the search meets the file before it finds the event.
    let at_offset = Start::AtOffset {
        offset: "9".to_owned(),
        sequence_number: None,
    };
    for (start, numbers, comes_to_it) in [
        (Start::AtNumber(2), &[2, 3][..], true),
        (behind(2), &[3], true),
        (at_offset, &[9], false),
    ] {
        let words = format!("{start:?} {why:?}");
        let shelf = ruling_out(20);
        let mut read = StoredFiles::new(3, start, limits());
        for number in numbers {
            assert_eq!(numbers_of(next_of(&mut read, &shelf)), [*number], "{words}");
        }
        if comes_to_it {
            fails(&mut read, &shelf, &words);
        }
    }
}

fn goes_past(why: Unavailable, ruled_out: fn() -> NoMoreBytes) {
    let ruling_out = |second| {
        let shelf = three_files();
        shelf.rules_out(second, ruled_out);
        shelf
    };
    let gap_of = |next| {
        let FilesNext::Give(Item::Gap(gap)) = next else {
            panic!("no gap item");
        };
        gap.reason
    };
    // The last event can be in it.
    let shelf = ruling_out(30);
    let mut read = StoredFiles::new(3, Start::Newest, limits());
    assert_eq!(
        gap_of(next_of(&mut read, &shelf)),
        GapReason::FileUnreadable
    );
    assert!(matches!(next_of(&mut read, &shelf), FilesNext::End));

    // So can the checkpoint's. The program has chosen to go past files that can't be read.
    let shelf = ruling_out(20);
    let Start::Resume(resume) = behind(4) else {
        panic!("a checkpoint");
    };
    let past = Start::Resume(Resume {
        past_unreadable: true,
        ..resume
    });
    let mut read = StoredFiles::new(3, past, limits());
    assert_eq!(
        gap_of(next_of(&mut read, &shelf)),
        GapReason::FileUnreadable
    );
    assert_eq!(numbers_of(next_of(&mut read, &shelf)), [9]);

    // Without that choice, and wherever the read comes to the file.
    for start in [behind(4), behind(3)] {
        let shelf = ruling_out(20);
        let mut read = StoredFiles::new(3, start, limits());
        let FilesNext::Fail(NoMoreFiles::File(FilesError::Unavailable(file))) =
            next_of(&mut read, &shelf)
        else {
            panic!("the file's error");
        };
        assert_eq!((file.why, file.new_start), (why, Some(9)));
        assert!(!shelf.fetched().contains(&"20.avro".to_owned()));
    }
}
