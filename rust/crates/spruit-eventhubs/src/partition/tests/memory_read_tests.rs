//! The read that goes by the machine, over files in memory. It has to give what the shared cases say, and in everything that a program can see the same as
//! [`FilesRead`].

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use super::made_files::{FileMaker, MOST_RECORDS};
use super::{EventPosition, Files, Reference, Resume, Side, Timestamp, seen_of, start_of};
use crate::ReadError;
use crate::canonical_form::{cases, json_of, written};
use crate::capture::limits::Limits;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::{Answered, Unavailable};
use crate::partition::memory_read::MemoryRead;
use crate::partition::search::Start;
use crate::partition::steps::FailureKind;
use crate::partition::{FilesRead, GapReason, Item};

/// All that a program can see of a read, down to the words of its error.
pub(super) fn shown(items: impl Iterator<Item = Result<Item, FilesError>>) -> Vec<String> {
    let shown = items.map(|item| match item {
        Ok(Item::Gap(gap)) => format!("{gap:?}"),
        // An event prints little of itself, so its values are written down one by one.
        Ok(Item::Events(events)) => {
            let events = events.events();
            let written =
                events.map(|event| format!("{} {:?}", written(event, true), event.merge_time()));
            written.collect::<Vec<_>>().join("\n")
        }
        Err(error) => format!("{error:?}: {error}"),
    });
    shown.collect()
}

/// How many items there were.
fn both_give_the_same(files: &Files, limits: Limits, name: &str) -> usize {
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, limits);
    let new = shown(read.by_ref());
    assert!(read.next().is_none(), "nothing comes after the end");
    let old = shown(FilesRead::new(&listed, Start::Earliest, limits));
    assert_eq!(new, old, "{name}");
    new.len()
}

#[test]
fn every_case_from_the_earliest_event_gives_its_expected_stream() {
    let mut count = 0;
    for case in cases("partition") {
        let asked = json_of(&case.join("case.json"));
        let Start::Earliest = start_of(&asked) else {
            continue;
        };
        count += 1;
        let files = Files::of_case(&case, &asked);
        let listed = files.listed();
        let read = MemoryRead::from_the_earliest(&listed, Limits::default());
        let seen = seen_of(read, asked["include_offset"].as_bool().unwrap());
        let expected = fs::read_to_string(case.join("expected.jsonl")).unwrap();
        let expected = expected
            .lines()
            .map(|line| serde_json::from_str(line).unwrap());
        assert_eq!(
            seen.lines,
            expected.collect::<Vec<Value>>(),
            "{}",
            case.display()
        );
    }
    assert!(count >= 40, "{count} cases");
}

/// The files of all cases, whatever the start that a case asks for.
#[test]
fn over_the_files_of_every_case_both_reads_give_the_same() {
    let mut items = 0;
    for case in cases("partition") {
        let files = Files::of_case(&case, &json_of(&case.join("case.json")));
        items += both_give_the_same(&files, Limits::default(), &case.display().to_string());
    }
    assert!(items >= 450, "{items} items");
}

#[test]
fn over_the_files_of_every_small_list_both_reads_give_the_same() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/partition-lists/lists.jsonl");
    let maker = FileMaker::new();
    let limits = Limits {
        max_block_records: MOST_RECORDS,
        ..Limits::default()
    };
    for line in fs::read_to_string(path).unwrap().lines() {
        let list: Value = serde_json::from_str(line).unwrap();
        let made = list["files"].as_array().unwrap().iter();
        let files = Files::with_states(made.map(|file| maker.make(file)));
        both_give_the_same(&files, limits, line);
    }
}

/// The search for a new start reads blocks of later files. The error still says where in its own file the event is.
#[test]
fn the_error_for_an_event_names_its_own_block() {
    let maker = FileMaker::new();
    let first = json!({ "blocks": [[[1, 10, "a"]], [[1, 20, "b"]]], "fault": null });
    let second = json!({ "blocks": [[], [], [[5, 30, "c"]]], "fault": null });
    let files = Files::with_states([maker.make(&first), maker.make(&second)]);
    let listed = files.listed();

    let end = MemoryRead::from_the_earliest(&listed, Limits::default()).last();
    let Some(Err(FilesError::Read(ReadError::Capture(error)))) = end else {
        panic!("{end:?}");
    };
    let one_block = json!({ "blocks": [[[1, 10, "a"]]], "fault": null });
    let behind_it = maker.make(&one_block).unwrap().len();
    assert_eq!(error.offset(), Some(behind_it.try_into().unwrap()));
    assert_eq!(error.new_start(), Some(5));
}

/// What the machine is told of each fault that a file can have. Some of these differ only once a start is searched for.
#[test]
fn each_fault_of_a_file_has_its_kind() {
    let of_bytes = |fault: &str| {
        let listed = json!({ "blocks": [], "fault": fault });
        let bytes = FileMaker::new().make(&listed).unwrap();
        let limits = Limits {
            max_block_records: MOST_RECORDS,
            ..Limits::default()
        };
        let files = Files::of([bytes]);
        let mut read = FilesRead::new(&files.listed(), Start::Earliest, limits)
            .map(|item| item.unwrap_err().kind())
            .collect::<Vec<_>>();
        read.pop().unwrap()
    };
    assert_eq!(of_bytes("unsupported-codec"), FailureKind::Refused);
    assert_eq!(of_bytes("limit-exceeded"), FailureKind::SomebodyHasToAct);
    assert_eq!(of_bytes("bad-sync-marker"), FailureKind::Damaged);
    for (error, kind) in [
        (
            FilesError::unavailable(Unavailable::Gone),
            FailureKind::ChangedOrGone,
        ),
        (
            FilesError::unavailable(Unavailable::Changed),
            FailureKind::ChangedOrGone,
        ),
        (
            FilesError::unavailable(Unavailable::InArchiveTier),
            FailureKind::InArchiveTier,
        ),
        (
            FilesError::unavailable(Unavailable::WithoutEtag),
            FailureKind::Damaged,
        ),
        (
            FilesError::unavailable(Unavailable::Empty),
            FailureKind::Damaged,
        ),
        (
            FilesError::unavailable(Unavailable::LengthNotKnown),
            FailureKind::SomebodyHasToAct,
        ),
        (
            FilesError::unavailable(Unavailable::Refused(Answered::default())),
            FailureKind::SomebodyHasToAct,
        ),
        (
            FilesError::unavailable(Unavailable::NotWhatWasAskedFor(Answered::default())),
            FailureKind::SomebodyHasToAct,
        ),
        (
            FilesError::unavailable(Unavailable::NoAddress),
            FailureKind::SomebodyHasToAct,
        ),
        (
            FilesError::unavailable(Unavailable::TooLong { length: 9 }),
            FailureKind::SomebodyHasToAct,
        ),
        (ReadError::OutOfMemory.into(), FailureKind::CannotGoOn),
    ] {
        assert_eq!(error.kind(), kind, "{error}");
    }
}

#[test]
fn without_memory_for_events_the_gap_before_them_still_comes() {
    let maker = FileMaker::new();
    let first = json!({ "blocks": [[[1, 10, "a"]]], "fault": null });
    let second = json!({ "blocks": [[[4, 20, "b"]]], "fault": null });
    let third = json!({ "blocks": [[[5, 30, "c"]]], "fault": null });
    let files = Files::with_states([&first, &second, &third].map(|file| maker.make(file)));
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    assert!(matches!(read.next(), Some(Ok(Item::Events(_)))));

    read.walk.given.no_memory_for = Some(4);
    assert!(matches!(read.next(), Some(Ok(Item::Gap(_)))));
    assert!(matches!(
        read.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(!read.walk.holds_something());
    assert!(read.next().is_none());
    assert!(read.next().is_none());
}

/// The reason of the gap item that comes next, and the number and the time of the events around it.
fn next_gap(read: &mut FilesRead<'_>) -> (GapReason, [Option<(i64, i64)>; 2]) {
    let item = read.next();
    let Some(Ok(Item::Gap(gap))) = item else {
        panic!("no gap item: {item:?}");
    };
    let of = |event: EventPosition| {
        let time = event.enqueued_time.unix_milliseconds();
        (event.sequence_number, time)
    };
    (gap.reason, [gap.last_known.map(of), gap.next_found.map(of)])
}

fn ends_without_memory(mut read: FilesRead<'_>) {
    assert!(matches!(
        read.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(read.next().is_none());
}

const BETWEEN_1_AND_4: (GapReason, [Option<(i64, i64)>; 2]) = (
    GapReason::FilesContinuityUnproven,
    [Some((1, 10)), Some((4, 20))],
);

/// The same for the other read (decision 0130, point 16). Between 1 and 2 there is no gap, so the lack of memory comes alone. What was made of the
/// block before it does not come out.
#[test]
fn without_memory_for_events_a_gap_between_two_files_still_comes_in_the_other_read() {
    let maker = FileMaker::new();
    for (blocks, no_memory_for, has_gap) in [
        (json!([[[4, 20, "b"]]]), 4, true),
        (json!([[], [[4, 20, "b"]]]), 4, true),
        (json!([[[4, 20, "b"], [5, 30, "c"]]]), 5, true),
        (json!([[[2, 20, "b"]]]), 2, false),
    ] {
        let first = json!({ "blocks": [[[1, 10, "a"]]], "fault": null });
        let second = json!({ "blocks": blocks, "fault": null });
        let files = Files::with_states([&first, &second].map(|file| maker.make(file)));
        let listed = files.listed();
        let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
        read.no_memory_for = Some(no_memory_for);
        assert!(matches!(read.next(), Some(Ok(Item::Events(_)))));
        if has_gap {
            assert_eq!(next_gap(&mut read), BETWEEN_1_AND_4, "{blocks}");
        }
        ends_without_memory(read);
    }
}

/// The checkpoint names another offset than the files do, so its event is only a probable match, and that gap item waits for the next event. None comes.
#[test]
fn without_memory_for_events_both_gap_items_of_a_resume_still_come() {
    let maker = FileMaker::new();
    let first = json!({ "blocks": [[[1, 10, "a"]]], "fault": null });
    let second = json!({ "blocks": [[[4, 20, "b"]]], "fault": null });
    let files = Files::with_states([&first, &second].map(|file| maker.make(file)));
    let listed = files.listed();
    let start = Start::Resume(Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 1,
                enqueued_time: Timestamp::new(10),
            },
            offset: "another".to_owned(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    });
    let mut read = FilesRead::new(&listed, start, Limits::default());
    read.no_memory_for = Some(4);

    let unproven = (GapReason::PositionUnproven, [Some((1, 10)), None]);
    assert_eq!(next_gap(&mut read), unproven);
    assert_eq!(next_gap(&mut read), BETWEEN_1_AND_4);
    ends_without_memory(read);
}

/// The search for a new start has read a block of the second file by then.
#[test]
fn a_read_that_has_failed_holds_no_block_and_no_file() {
    let maker = FileMaker::new();
    let first = json!({ "blocks": [[[1, 10, "a"]]], "fault": "bad-sync-marker" });
    let second = json!({ "blocks": [[[5, 30, "c"]]], "fault": null });
    let files = Files::with_states([maker.make(&first), maker.make(&second)]);
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());

    let error = read.find_map(Result::err).unwrap();
    let FilesError::Read(ReadError::Capture(error)) = error else {
        panic!("{error:?}");
    };
    assert_eq!(error.new_start(), Some(5));
    assert!(!read.walk.holds_something());
}

#[test]
fn a_read_at_its_end_holds_no_block_and_no_file() {
    let file = json!({ "blocks": [[[1, 10, "a"]], []], "fault": null });
    let files = Files::with_states([FileMaker::new().make(&file)]);
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    assert!(read.by_ref().all(|item| item.is_ok()));
    assert!(!read.walk.holds_something());
}
