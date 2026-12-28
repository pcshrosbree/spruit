//! The read that goes by the machine, over files in memory. It has to give what the shared cases say, and in everything that a program can see the same as
//! [`FilesRead`].

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use super::made_files::{FileMaker, MOST_RECORDS};
use super::{Files, seen_of, start_of};
use crate::ReadError;
use crate::canonical_form::{cases, json_of, written};
use crate::capture::limits::Limits;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::Unavailable;
use crate::partition::memory_read::MemoryRead;
use crate::partition::search::Start;
use crate::partition::steps::FailureKind;
use crate::partition::{FilesRead, Item};

/// All that a program can see of a read, down to the words of its error.
fn shown(items: impl Iterator<Item = Result<Item, FilesError>>) -> Vec<String> {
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

    read.has_no_memory = true;
    assert!(matches!(read.next(), Some(Ok(Item::Gap(_)))));
    assert!(matches!(
        read.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(!read.holds_something());
    assert!(read.next().is_none());
    assert!(read.next().is_none());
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
    assert!(!read.holds_something());
}

#[test]
fn a_read_at_its_end_holds_no_block_and_no_file() {
    let file = json!({ "blocks": [[[1, 10, "a"]], []], "fault": null });
    let files = Files::with_states([FileMaker::new().make(&file)]);
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    assert!(read.by_ref().all(|item| item.is_ok()));
    assert!(!read.holds_something());
}
