//! A read of files and hub whose first files come from storage request by request: what happens if the program drops a call at any of them, or if any of them fails. The other tests of
//! the joined read show what comes out otherwise.

use std::time::{Duration, UNIX_EPOCH};

use serde_json::{Value, json};

use super::joined_checkpoint_tests::{checkpoint, numbers, reads as from_five};
use super::joined_number_tests::{Stage, TIMES, event};
use super::made_files::FileMaker;
use super::shelf::{Break, Shelf};
use super::{Files, written_error};
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::live::live_read::OffsetStart;
use crate::live::number_start::SoughtStart;
use crate::live::tests::messages::time_of;
use crate::live::time_start::first_millisecond;
use crate::partition::joined_read::{JoinedRead, JoinedReadError};
use crate::partition::resume::Side;
use crate::storage::partition_files::NotFetched;

const AFTER: Side = Side::After { merge_time: None };

fn at_number(number: i64, files: &[&[i64]], hub: [i64; 2]) -> Stage {
    Stage::reads(
        files.iter().map(|them| numbers(them)),
        hub,
        |later, hub, access| {
            let start = SoughtStart::at(Some(number)).unwrap();
            JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
        },
    )
}

fn at_time(number: i64, files: &[&[i64]], hub: [i64; 2]) -> Stage {
    let milliseconds = u64::try_from(time_of(number)).unwrap();
    let time = first_millisecond(UNIX_EPOCH + Duration::from_millis(milliseconds)).unwrap();
    Stage::reads(
        files.iter().map(|them| numbers(them)),
        hub,
        |later, hub, access| JoinedRead::at_a_time(later, time, hub, 10, TIMES, access),
    )
}

fn at_offset(start: OffsetStart, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    Stage::reads(files, hub, |later, hub, access| {
        JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
    })
}

/// A start of each kind that looks for something in the files, and what comes from there on.
type Start = (&'static str, fn() -> Stage, &'static str);

const BEHIND_ANOTHER_OFFSET: &str = "behind an event with another offset, and a damaged file";

const STARTS: [Start; 13] = [
    (
        "a number that the files hold",
        || at_number(5, &[&[3, 4], &[5, 6], &[7]], [0, 8]),
        "5f 6f 7f live-at-7 8l ",
    ),
    (
        "a number before all that the two hold",
        || at_number(3, &[&[5, 6], &[7]], [7, 8]),
        "start-unavailable[-..5] 5f 6f 7f live-at-7 8l ",
    ),
    (
        "a number behind the files",
        || at_number(8, &[&[3, 4], &[5, 6]], [0, 8]),
        "8l ",
    ),
    (
        "a time in the files",
        || at_time(5, &[&[3, 4], &[5, 6]], [0, 7]),
        "5f 6f live-at-6 7l ",
    ),
    (
        "a time behind the files",
        || at_time(8, &[&[3, 4], &[5, 6]], [0, 8]),
        "8l ",
    ),
    (
        "a checkpoint that the files hold",
        || {
            from_five(
                AFTER,
                [numbers(&[3, 4]), numbers(&[5, 6]), numbers(&[7])],
                [0, 8],
            )
        },
        "6f 7f live-at-7 8l ",
    ),
    (
        "a checkpoint whose event neither has",
        || from_five(AFTER, [numbers(&[3, 4]), numbers(&[6, 7])], [7, 8]),
        "files-position-missing[5..6] 6f 7f live-at-7 8l ",
    ),
    (
        "a checkpoint whose event the hub has",
        || from_five(AFTER, [numbers(&[3, 4])], [0, 7]),
        "6l 7l ",
    ),
    (
        "an offset that both have",
        || {
            at_offset(
                OffsetStart::at("5".to_owned(), None),
                [numbers(&[4, 5, 6])],
                [0, 7],
            )
        },
        "5f 6f live-at-6 7l ",
    ),
    (
        "behind an offset that ends its file",
        || {
            let start = OffsetStart::after("5".to_owned(), None);
            at_offset(start, [numbers(&[4, 5]), numbers(&[6])], [0, 7])
        },
        "6f live-at-6 7l ",
    ),
    (
        BEHIND_ANOTHER_OFFSET,
        || {
            let other = json!({ "blocks": [[[5, time_of(5), "another"]]], "fault": null });
            let damaged = json!({ "blocks": [], "fault": "bad-sync-marker" });
            let start = OffsetStart::after("5".to_owned(), None);
            at_offset(start, [other, damaged, numbers(&[7])], [0, 7])
        },
        "position-unproven[5..-] files",
    ),
    (
        "an offset that the files alone have",
        || {
            let start = OffsetStart::after("5".to_owned(), None);
            at_offset(
                start,
                [numbers(&[3, 4]), numbers(&[5]), numbers(&[6])],
                [7, 7],
            )
        },
        "6f ",
    ),
    (
        "an offset that only a later event of the files can have hidden",
        || {
            let more = json!({ "blocks": [[event(5, Some(time_of(5)))], [event(6, None)]], "fault": null });
            at_offset(OffsetStart::at("5".to_owned(), None), [more], [7, 7])
        },
        "5f files",
    ),
];

/// With every request held back once, so that the program drops its call there. The stream is the same, and no part is asked for twice.
#[tokio::test(start_paused = true)]
async fn a_dropped_call_at_any_request_of_a_start_loses_nothing() {
    for (start, begins, expected) in STARTS {
        let mut whole = begins();
        assert_eq!(whole.now().await, expected, "{start}");
        let requests = whole.shelf.fetched();
        assert!(requests.len() > 1, "{start}");
        let mut held = begins();
        let mut words = String::new();
        for answered in 0..=requests.len() {
            held.shelf.answers_so_many_fetches(answered);
            for _ in ["a call", "another one"] {
                words += &held.now().await;
            }
            assert!(held.shelf.fetched().len() <= answered + 1, "{start}");
        }
        assert_eq!(words, expected, "{start}");
        assert_eq!(held.shelf.fetched(), requests, "{start}");
    }
}

/// The first request that fails for good ends the read with its own error, whatever the start was looking for. No event comes before it, and no receiver stays open. If a damaged file has
/// ended the read before that, its error stands, and the item that is due comes first.
#[tokio::test(start_paused = true)]
async fn a_request_that_fails_before_the_first_item_ends_the_read() {
    for (start, begins, _) in STARTS {
        let mut whole = begins();
        whole.read.next().await.unwrap().unwrap();
        let requests = whole.shelf.fetched();
        // The read has failed by then, and only looks in the last file for the place where a new one can start. Then its own error stands.
        let needed = if start == BEHIND_ANOTHER_OFFSET {
            let behind = requests.iter().rposition(|name| name != "30.avro");
            behind.unwrap() + 1
        } else {
            requests.len()
        };
        for answered in 0..requests.len() {
            let mut stage = begins();
            stage.shelf.answers_so_many_fetches(answered);
            assert_eq!(stage.now().await, "", "{start}, {answered}");
            stage.shelf.fails();
            // The search is over once all of this file is there, and has found an event that is probably the checkpoint's. Nobody knows yet which one comes behind it.
            let first_file = requests.iter().rposition(|name| name == "10.avro");
            let has_found = start == BEHIND_ANOTHER_OFFSET && Some(answered) > first_file;
            let expected = match (answered < needed, has_found) {
                (true, false) => "storage",
                (true, true) => "position-unproven[5..-] storage",
                (false, _) => "position-unproven[5..-] files",
            };
            assert_eq!(stage.now().await, expected, "{start}, {answered}");
            match &stage.error {
                Some(JoinedReadError::Storage(NotFetched::Circle)) if answered < needed => {}
                Some(JoinedReadError::Files(error)) if answered >= needed => {
                    assert_eq!(written_error(error), "bad-sync-marker");
                    assert!(stage.error().contains("20.avro"), "{}", stage.error());
                }
                other => panic!("{start}, {answered}: {other:?}"),
            }
            assert_eq!(stage.hub.still_open(), 0, "{start}, {answered}");
        }
        assert!(needed > 0 && (needed < requests.len()) == (start == BEHIND_ANOTHER_OFFSET));
    }
}

/// The search has met the last event on its way, so no file is read to its end twice for it. The last file here has no event.
#[tokio::test(start_paused = true)]
async fn a_start_behind_the_files_reads_their_end_once() {
    let files = || [numbers(&[3, 4]), numbers(&[5, 6]), numbers(&[])];
    let start = SoughtStart::at(Some(8)).unwrap();
    let time = Timestamp::new(time_of(8));
    for (mut stage, fetched) in [
        (
            Stage::reads(files(), [0, 8], |later, hub, access| {
                JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
            }),
            // One look on the way back, and then forward from the file that begins early enough.
            vec!["30.avro", "20.avro", "30.avro"],
        ),
        (
            Stage::reads(files(), [0, 8], |later, hub, access| {
                JoinedRead::at_a_time(later, time, hub, 10, TIMES, access)
            }),
            vec!["10.avro", "20.avro", "30.avro"],
        ),
    ] {
        stage.shelf.gives_parts_of(usize::MAX);
        assert_eq!(stage.now().await, "8l ");
        assert_eq!(stage.shelf.fetched(), fetched);
    }
}

/// The files are searched before the hub, so nobody asks it or opens it for a start whose search has failed.
#[tokio::test(start_paused = true)]
async fn a_failed_search_asks_the_hub_nothing() {
    let begins: [fn() -> Stage; 4] = [
        || at_number(3, &[&[5, 6]], [7, 8]),
        || at_number(8, &[&[5, 6]], [0, 8]),
        || at_time(8, &[&[5, 6]], [0, 8]),
        || from_five(AFTER, [numbers(&[4]), numbers(&[6])], [7, 8]),
    ];
    for begins in begins {
        let mut stage = begins();
        stage.shelf.fails();
        assert_eq!(stage.now().await, "storage");
        assert_eq!((stage.hub.openings(), stage.hub.questions()), (0, 0));
    }
}

/// The file has lost its end, and the request in which the search found the next event says so. Nobody asks for the rest once more.
#[tokio::test(start_paused = true)]
async fn a_file_that_has_broken_off_in_the_search_for_a_checkpoint_is_not_asked_for_again() {
    let blocks = [4, 6, 7].map(|number| json!([event(number, Some(time_of(number)))]));
    let mut stage = from_five(AFTER, [json!({ "blocks": blocks, "fault": null })], [7, 8]);
    stage.shelf.gives_parts_of(usize::MAX);
    let end = stage.shelf.length(10) - 1;
    stage.shelf.breaks(10, end, Break::Fails);
    let words = stage.now().await;
    assert_eq!(words, "files-position-missing[5..6] 6f storage");
    assert_eq!(stage.shelf.fetched(), ["10.avro"]);
}

/// A block of two events is more than the program allows, and somebody has to act on that.
#[tokio::test(start_paused = true)]
async fn the_limits_of_the_program_hold_at_every_start() {
    let limits = Limits {
        max_block_records: 1,
        ..Limits::default()
    };
    let files = || [numbers(&[5, 6])];
    let later = || {
        let files = files().map(|file| FileMaker::new().make(&file));
        Shelf::with(&Files::with_states(files).listed()).read_by(limits)
    };
    let hub = [0, 8];
    for mut stage in [
        Stage::reads(files(), hub, |_, hub, access| {
            let start = SoughtStart::at(Some(5)).unwrap();
            JoinedRead::at_a_number(later(), start, hub, 10, TIMES, access)
        }),
        Stage::reads(files(), hub, |_, hub, access| {
            let time = Timestamp::new(time_of(5));
            JoinedRead::at_a_time(later(), time, hub, 10, TIMES, access)
        }),
        Stage::reads(files(), hub, |_, hub, access| {
            JoinedRead::from_a_checkpoint(later(), checkpoint(AFTER), hub, 10, TIMES, access)
        }),
        Stage::reads(files(), hub, |_, hub, access| {
            let start = OffsetStart::at("5".to_owned(), None);
            JoinedRead::at_an_offset(later(), start, hub, 10, TIMES, access)
        }),
    ] {
        assert_eq!(stage.now().await, "files");
        assert!(stage.error().contains("10.avro"), "{}", stage.error());
    }
}

/// The files hold an event that is probably the checkpoint's, and the request for what comes behind it fails for good. That the match was only a probable one comes out first, with no next
/// event, and then the failure.
#[tokio::test(start_paused = true)]
async fn a_probable_match_is_told_before_a_failed_request() {
    let another = json!({ "blocks": [[[5, time_of(5), "another"]]], "fault": null });
    let mut stage = from_five(AFTER, [another, numbers(&[6])], [7, 8]);
    stage.shelf.gives_parts_of(usize::MAX);
    // One look at the last file, one at the file with the event, and then on into the last one.
    stage.shelf.answers_so_many_fetches(2);
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.shelf.fetched(), ["20.avro", "10.avro", "20.avro"]);
    stage.shelf.fails();
    assert_eq!(stage.now().await, "position-unproven[5..-] storage");
}
