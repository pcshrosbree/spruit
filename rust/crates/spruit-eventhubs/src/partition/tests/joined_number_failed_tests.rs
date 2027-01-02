//! A start at the sequence number 5 in a read of files and hub, if requests for files fail for good (decision 0201).
//!
//! Each file is written as its numbers, `!` standing behind one whose event has no time that can be used. `damaged` is a file without a readable event, and `refused` one that storage refuses. The hub holds 5 to 9.

use serde_json::{Value, json};
use tokio::time::Duration;

use super::joined_checkpoint_tests::checkpoint;
use super::joined_number_tests::{Stage, TIMES, event, written};
use super::shared_time_tests::tries_of;
use super::shelf::{Answers, FAILURES, LIMIT, a_panic};
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::OffsetStart;
use crate::live::number_start::SoughtStart;
use crate::live::tests::messages::time_of;
use crate::live::tests::stand_in::StandIn;
use crate::partition::Start;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::joined_read::{JoinedRead, JoinedReadError};
use crate::partition::resume::Side;
use crate::partition::stored_files::StoredFiles;

const DAMAGED: &str = "damaged";
const REFUSED: &str = "refused";
/// What the error says of the 7 without a time.
const UNUSABLE: &str = "the event with the sequence number 7 has no usable enqueued time";
/// What comes if the files leave the start to the hub.
const FROM_THE_HUB: &str = "5l 6l 7l 8l 9l ";
/// The requests for a file fail each time.
const EVER: Option<usize> = None;
/// Only the first one does.
const ONCE: Option<usize> = Some(1);

fn file(numbers: &str) -> Value {
    if numbers == DAMAGED {
        return json!({ "blocks": [], "fault": "bad-sync-marker" });
    }
    if numbers == REFUSED {
        return json!({ "blocks": [], "fault": "file-refused" });
    }
    let events = numbers.split_whitespace().map(|word| {
        let number = word.trim_end_matches('!').parse().unwrap();
        event(number, (!word.ends_with('!')).then(|| time_of(number)))
    });
    json!({ "blocks": [events.collect::<Vec<_>>()], "fault": null })
}

/// The place on the shelf of the file with this index.
fn second(index: usize) -> u64 {
    10 * (u64::try_from(index).unwrap() + 1)
}

/// A read by `start` in which the requests for the files with these indexes fail, each so often.
fn stage(
    files: impl IntoIterator<Item = Value>,
    failing: &[(usize, Option<usize>)],
    start: impl FnOnce(LaterFiles, StandIn, HubAccess) -> JoinedRead<StandIn>,
) -> Stage {
    let stage = Stage::reads(files, [5, 9], start);
    let answers = failing.iter().map(|(index, fails)| Answers {
        second: second(*index),
        bytes: 0..1,
        fails: *fails,
        with: None,
    });
    stage.shelf.answers_by(answers.collect(), None);
    stage
}

fn at_the_number(later: LaterFiles, hub: StandIn, access: HubAccess) -> JoinedRead<StandIn> {
    let start = SoughtStart::at(Some(5)).unwrap();
    JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
}

fn reads(files: &[&str], failing: &[(usize, Option<usize>)]) -> Stage {
    stage(files.iter().map(|one| file(one)), failing, at_the_number)
}

/// How often the file with this index was asked for.
fn requests_for(stage: &Stage, index: usize) -> usize {
    let name = format!("{}.avro", second(index));
    let all = stage.shelf.fetched();
    all.iter().filter(|one| **one == name).count()
}

/// The index of the file whose request has ended the read.
fn failed_file(stage: &Stage) -> usize {
    let Some(JoinedReadError::Storage(error)) = &stage.error else {
        panic!("the error of a request");
    };
    usize::try_from(tries_of(error) / FAILURES / 10 - 1).unwrap()
}

/// The first table of the record. What doesn't say "storage" is as without a failure.
#[tokio::test(start_paused = true)]
async fn a_file_that_never_answers_ends_the_read_before_the_hub_is_asked() {
    for (files, failing, expected, asks_the_hub) in [
        (&["3 5", "6"][..], 1, "5f storage", false),
        (&["7", "8"], 1, "storage", false),
        (&["3", "4", "7"], 1, "storage", false),
        (&["3", "4"], 1, "storage", false),
        (&["3 7", "8"], 1, "storage", false),
        (&["3", "4 7"], 0, FROM_THE_HUB, true),
    ] {
        let mut stage = reads(files, &[(failing, EVER)]);
        assert_eq!(stage.now().await, expected, "{files:?}");
        assert_eq!(stage.asked() != (0, 0), asks_the_hub, "{files:?}");
        if !asks_the_hub {
            assert_eq!(failed_file(&stage), failing, "{files:?}");
            let behind_the_start = usize::from(expected.starts_with("5f "));
            assert_eq!(
                stage.shelf.searches_of(second(failing)),
                2 - behind_the_start,
                "{files:?}"
            );
        }
    }
}

/// The second table: a file that can't be read for another reason has answered.
#[tokio::test(start_paused = true)]
async fn a_file_that_cannot_be_read_counts_only_in_front_of_the_place_where_the_search_ends() {
    for (bad, why) in [(DAMAGED, "marker"), (REFUSED, "refused")] {
        for (files, fails) in [
            ([bad, "7"], Some(0)),
            (["3", bad], Some(1)),
            (["3 7", bad], None),
        ] {
            let mut stage = reads(&files, &[]);
            let words = stage.now().await;
            let Some(index) = fails else {
                assert_eq!(words, FROM_THE_HUB, "{files:?}");
                continue;
            };
            assert_eq!((&*words, stage.asked()), ("files", (0, 0)), "{files:?}");
            let error = stage.error();
            let name = format!("{}.avro", second(index));
            assert!(error.contains(&name) && error.contains(why), "{error}");
        }
    }
}

#[tokio::test(start_paused = true)]
async fn the_second_answer_of_a_file_counts_like_a_first_one() {
    const FROM_THE_FILE: &str = "5f 6f live-at-6 7l 8l 9l ";
    for (files, expected) in [
        (["7", "5 6"], FROM_THE_FILE),
        (["3 7", "5 6"], FROM_THE_FILE),
        (["7!", "5 6"], FROM_THE_FILE),
        (["7", "4 6"], FROM_THE_HUB),
        // It begins early enough, so nothing in front of it counts.
        (["7!", "4 6"], FROM_THE_HUB),
        (["7", "8"], FROM_THE_HUB),
        (["7!", "8"], "files"),
        (["3", "4"], FROM_THE_HUB),
    ] {
        let mut stage = reads(&files, &[(1, ONCE)]);
        assert_eq!(stage.now().await, expected, "{files:?}");
        assert!(requests_for(&stage, 1) > 1, "{files:?}");
    }
}

/// No gap item can be due before the hub has been asked. So the first fault in the order of the files gives the error, also if that is the event with which the read would begin.
#[tokio::test(start_paused = true)]
async fn of_several_faults_the_first_in_the_order_of_the_files_ends_the_read() {
    for (files, failing, expected) in [
        (&["7!", "8"][..], &[1][..], None),
        (&["6", "7!"], &[0], Some(0)),
        (&["3", DAMAGED, "8"], &[2], None),
        (&["3", "4", DAMAGED], &[1], Some(1)),
        // This damaged file stands behind the place where the search ends.
        (&["7", DAMAGED, "8"], &[2], Some(2)),
        (&["7", "8", "9"], &[1, 2], Some(1)),
        (&["3", "4", "8"], &[1, 2], Some(1)),
    ] {
        let fails: Vec<_> = failing.iter().map(|index| (*index, EVER)).collect();
        let mut stage = reads(files, &fails);
        let word = expected.map_or("files", |_| "storage");
        assert_eq!(stage.now().await, word, "{files:?}");
        if let Some(index) = expected {
            assert_eq!(failed_file(&stage), index, "{files:?}");
        }
        for index in failing {
            assert_eq!(
                stage.shelf.searches_of(second(*index)),
                2,
                "{files:?}: each once more"
            );
        }
        assert_eq!(stage.asked(), (0, 0), "{files:?}");
    }
}

/// In files alone, a gap item is due in front of 7, so the request goes first. Beside a hub none can be due yet, so the event does.
#[tokio::test(start_paused = true)]
async fn an_event_that_cannot_be_used_goes_before_a_later_request_only_beside_a_hub() {
    let files = ["7!", "8"];
    let mut stage = reads(&files, &[(1, EVER)]);
    assert_eq!(stage.now().await, "files");
    assert!(stage.error().contains(UNUSABLE), "{}", stage.error());
    assert_eq!(
        (stage.shelf.searches_of(second(1)), stage.asked()),
        (2, (0, 0))
    );

    let shelf = reads(&files, &[(1, EVER)]).shelf;
    let mut alone = StoredFiles::alone(2, Start::AtNumber(5), Limits::default(), &shelf);
    let list = shelf.list();
    let mut next = alone.next(&shelf, &list);
    while matches!(next, FilesNext::AfterAPart) {
        alone.are_there().await;
        next = alone.next(&shelf, &list);
    }
    let FilesNext::Fail(NoMoreFiles::Request(error)) = next else {
        panic!("no item comes, and the request gives the error");
    };
    // It is that of the second request, and not of the first one.
    assert_eq!(tries_of(&error), second(1) * FAILURES + 2);
}

/// The strategy fails once behind the block with the event. As the later file is silent, the reader comes back and asks for the first one anew. That works, and the event gives the error.
#[tokio::test(start_paused = true)]
async fn a_file_that_is_asked_for_anew_leaves_an_older_failure_behind() {
    let later: Vec<_> = (8..30)
        .map(|number| event(number, Some(time_of(number))))
        .collect();
    let first = json!({ "blocks": [[event(7, None)], later], "fault": null });
    let mut stage = stage([first, file("8")], &[], at_the_number);
    let length = stage.shelf.length(second(0));
    let panics = Answers {
        second: second(0),
        bytes: length - 1..length,
        fails: ONCE,
        with: Some(a_panic),
    };
    let silent = Answers {
        second: second(1),
        bytes: 0..1,
        fails: EVER,
        with: None,
    };
    stage.shelf.answers_by(vec![panics, silent], None);
    stage.shelf.gives_parts_of(usize::MAX);
    assert_eq!(stage.now().await, "files");
    assert!(stage.error().contains(UNUSABLE), "{}", stage.error());
    // The later file, the first one, whose strategy fails, and each of them again. The last request looks for a number where a new read can start.
    let files = ["20.avro", "10.avro", "20.avro", "10.avro", "20.avro"];
    assert_eq!(stage.shelf.fetched(), files);
    assert_eq!(stage.shelf.failures(), 4);
}

/// The first block of the second file says all that the search needs of it, and only the rest never comes.
#[tokio::test(start_paused = true)]
async fn a_failed_request_behind_all_that_the_search_needs_does_not_count() {
    let later: Vec<_> = (8..30)
        .map(|number| event(number, Some(time_of(number))))
        .collect();
    let second_one = json!({ "blocks": [[event(6, Some(time_of(6)))], later], "fault": null });
    let mut stage = stage([file("3"), second_one], &[], at_the_number);
    let length = stage.shelf.length(second(1));
    let answers = Answers {
        second: second(1),
        bytes: length - 1..length,
        fails: EVER,
        with: None,
    };
    stage.shelf.answers_by(vec![answers], None);
    // One request for the whole file brings all but its last byte.
    stage.shelf.gives_parts_of(usize::MAX);
    assert_eq!(stage.now().await, FROM_THE_HUB);
    assert!(stage.shelf.failures() > 0);
}

/// Every list of three such files, one of which never answers: that one, and its index.
fn lists_with_a_silent_file() -> impl Iterator<Item = ([&'static str; 3], usize)> {
    const FILES: [&str; 7] = ["", "3", "5", "7", "3 7", "4 5", "7!"];
    let pairs = FILES
        .iter()
        .flat_map(|one| FILES.iter().map(move |other| (*one, *other)));
    pairs.flat_map(|(one, other)| {
        [
            (["5", one, other], 0),
            ([one, "5", other], 1),
            ([one, other, "5"], 2),
        ]
    })
}

/// The promise of the record: the hub is asked only if a later file rules the silent one out. Otherwise nothing comes but 5 or an error.
#[tokio::test(start_paused = true)]
async fn the_hub_is_asked_only_if_no_silent_file_can_hold_the_event() {
    let (mut from_the_hub, mut count) = (0, 0);
    for (files, silent) in lists_with_a_silent_file() {
        // Each read has a turn of the runtime to itself.
        tokio::task::yield_now().await;
        count += 1;
        let mut stage = reads(&files, &[(silent, EVER)]);
        let first = stage.read.next().await.unwrap();
        let asked = stage.asked();
        let item = match first {
            Ok(item) => item,
            Err(JoinedReadError::Files(_) | JoinedReadError::Storage(_)) => {
                assert_eq!(asked, (0, 0), "{files:?}, {silent}");
                continue;
            }
            Err(error) => panic!("{files:?}, {silent}: {error}"),
        };
        let mut words = String::new();
        written(&item, &mut words);
        if asked == (0, 0) {
            assert!(words.starts_with("5f "), "{files:?}, {silent}: {words}");
            continue;
        }
        from_the_hub += 1;
        let mut later = files.iter().skip(silent + 1);
        let is_ruled_out = later.any(|file| file.starts_with(['3', '4', '5']));
        assert!(is_ruled_out, "{files:?}, {silent}: {words}");
        words += &stage.now().await;
        assert_eq!(words, FROM_THE_HUB, "{files:?}, {silent}");
    }
    assert_eq!(count, 147);
    assert!(from_the_hub > 0, "some of them leave the start to the hub");
}

/// The error is that of the request that began the time, whichever file is asked for as it ends (decision 0130, point 10).
#[tokio::test(start_paused = true)]
async fn the_requests_of_the_search_share_one_limit() {
    let mut stage = reads(&["3", "7", "8"], &[]);
    let never = Answers {
        second: second(2),
        bytes: 0..1,
        fails: EVER,
        with: None,
    };
    stage.shelf.answers_by(vec![never], Some(second(1)));
    assert_eq!(stage.waits(LIMIT + Duration::from_secs(1)).await, "storage");
    assert_eq!((failed_file(&stage), stage.asked()), (2, (0, 0)));
    // There was no time left to ask for it again.
    assert_eq!(requests_for(&stage, 2), 1);
}

/// What holds for them is not settled, so the first failed request ends their searches.
#[tokio::test(start_paused = true)]
async fn any_other_start_ends_with_the_first_failed_request() {
    type Begins = fn(LaterFiles, StandIn, HubAccess) -> JoinedRead<StandIn>;
    let starts: [(&str, Begins); 3] = [
        ("a time", |later, hub, access| {
            let time = Timestamp::new(time_of(5));
            JoinedRead::at_a_time(later, time, hub, 10, TIMES, access)
        }),
        ("an offset", |later, hub, access| {
            let start = OffsetStart::at("5".to_owned(), None);
            JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
        }),
        ("a checkpoint", |later, hub, access| {
            JoinedRead::from_a_checkpoint(later, checkpoint(Side::At), hub, 10, TIMES, access)
        }),
    ];
    for (name, start) in starts {
        let mut stage = stage([file("3 5"), file("6")], &[(0, ONCE)], start);
        assert_eq!(stage.now().await, "storage", "{name}");
        assert_eq!(requests_for(&stage, 0), 1, "{name}");
    }
}
