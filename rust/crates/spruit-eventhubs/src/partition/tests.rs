//! The partition cases in `testdata/partition/` that start at the earliest event, which both languages share, and
//! what a case cannot show.

use std::fs;

use serde_json::{Value, json};

use super::{FilesRead, Item, ListedFile};
use crate::canonical_form::{
    cases, error_name, json_of, place_after, stored, written, written_time,
};
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::{CaptureErrorKind, CaptureFile, CaptureFormatError, CaptureLimitName, ReadError};

/// So that cases cannot get lost. There can be more, and each with this start is read, but for those below.
const AT_LEAST: usize = 33;

/// The cases with this start in which a file changes, goes away or is in the archive tier. No reader of files in storage exists yet, so nothing
/// here can show that. The number is exact, so a new case of this kind has to change it.
const WITH_STORAGE: usize = 12;

/// What a read of a list gave.
struct Seen {
    lines: Vec<Value>,
    /// How many events each batch had.
    batches: Vec<usize>,
    /// The offset of each event.
    offsets: Vec<String>,
    error: Option<CaptureFormatError>,
}

fn bound(position: EventPosition) -> Value {
    json!({ "seq": position.sequence_number, "enqueued": written_time(position.enqueued_time) })
}

fn read(files: &[ListedFile<'_>], limits: Limits, include_offset: bool) -> Seen {
    let (mut lines, mut batches, mut offsets) = (Vec::new(), Vec::new(), Vec::new());
    let mut last = None;
    let mut items = FilesRead::new(files, limits);
    let end = items.try_for_each(|item| {
        match item? {
            Item::Gap(gap) => lines.push(json!({ "gap": {
                "last_known": bound(gap.last_known),
                "next_found": gap.next_found.map(bound),
                "reason": "archive-continuity-unproven",
                "requested": null,
            }})),
            Item::Events(events) => {
                batches.push(events.events().count());
                for event in events.events() {
                    lines.push(written(event, include_offset));
                    offsets.push(event.offset().to_owned());
                    last = Some(event.sequence_number());
                }
            }
        }
        Ok(())
    });
    assert!(items.next().is_none(), "nothing comes after the end");
    let error = match end {
        Ok(()) => None,
        Err(ReadError::Capture(error)) => Some(error),
        Err(error @ ReadError::OutOfMemory) => panic!("{error}"),
    };
    let name = error.as_ref().map(|error| error_name(error.kind()));
    lines.push(json!({ "end": { "error": name } }));
    if let Some(error) = &error {
        assert_eq!(error.last_sequence_number(), last);
    }
    Seen {
        lines,
        batches,
        offsets,
        error,
    }
}

/// A list of files made for a test, each with a name that sorts in this order.
struct Files(Vec<(String, Vec<u8>)>);

impl Files {
    fn of(contents: impl IntoIterator<Item = Vec<u8>>) -> Self {
        let named = contents
            .into_iter()
            .enumerate()
            .map(|(index, bytes)| (format!("namespace/hub/0/{index:02}.avro"), bytes));
        Self(named.collect())
    }

    fn listed(&self) -> Vec<ListedFile<'_>> {
        let listed = self
            .0
            .iter()
            .map(|(name, bytes)| ListedFile { name, bytes });
        listed.collect()
    }
}

/// The error of a case: which file it names, where in it the fault is, and where a new read can start.
fn check_error(
    error: &CaptureFormatError,
    asked: &Value,
    files: &Files,
    given: usize,
    events: &Value,
) {
    let paths: Vec<_> = asked["files"]
        .as_array()
        .unwrap()
        .iter()
        .map(|path| path.as_str().unwrap())
        .collect();
    let failed = files
        .0
        .iter()
        .position(|(name, _)| error.file_name() == Some(name));
    let failed = failed.expect("the error names a file of the list");
    let expected = asked.get("new_start").expect("a case with an error has it");
    assert_eq!(error.new_start(), expected.as_i64());
    assert_ne!(
        error.kind(),
        CaptureErrorKind::LimitExceeded,
        "the file cannot be used"
    );
    let Some(number) = error.sequence_number() else {
        assert_eq!(asked["damage"]["file"], paths[failed]);
        // The fault is where a read of that file alone finds it.
        let alone = match CaptureFile::open(&files.0[failed].1) {
            Ok(file) => file.blocks().find_map(Result::err),
            Err(error) => Some(error),
        };
        let Some(ReadError::Capture(alone)) = alone else {
            panic!("{alone:?}");
        };
        let place = |error: &CaptureFormatError| {
            (
                error.kind(),
                error.offset(),
                error.record(),
                error.data_offset(),
            )
        };
        assert_eq!(place(error), place(&alone));
        return;
    };
    // The numbers in each file.
    let numbers = |path: &str| -> Vec<i64> {
        let blocks = events[path].as_array().unwrap().iter();
        let stored = blocks.flat_map(|block| block.as_array().unwrap());
        stored.map(|event| event["seq"].as_i64().unwrap()).collect()
    };
    assert!(numbers(paths[failed]).contains(&number));
    let before: usize = paths[..failed].iter().map(|path| numbers(path).len()).sum();
    let place = place_after(given - before, &files.0[failed].1, &events[paths[failed]]);
    assert_eq!(
        (error.offset(), error.record()),
        (Some(place.0), Some(place.1))
    );
}

#[test]
fn every_case_from_the_earliest_event_gives_its_expected_stream() {
    let (mut count, mut with_storage) = (0, 0);
    for case in cases("partition") {
        let asked = json_of(&case.join("case.json"));
        if asked["start"] != "earliest" {
            continue;
        }
        if asked.get("storage").is_some() {
            with_storage += 1;
            continue;
        }
        count += 1;
        let name = case.display();
        assert_eq!(asked["read"], "files-only", "{name}");
        assert_eq!(asked["until"], "caught-up", "{name}");
        assert_eq!(asked["asks_hub"], false, "{name}");
        let paths = asked["files"].as_array().unwrap();
        let files = Files::of(
            paths
                .iter()
                .map(|path| fs::read(case.join(path.as_str().unwrap())).unwrap()),
        );
        let include_offset = asked["include_offset"].as_bool().unwrap();
        let seen = read(&files.listed(), Limits::default(), include_offset);

        let events = json_of(&case.join("events.json"));
        // The blocks of all files, one after the other.
        let blocks: Value = paths
            .iter()
            .flat_map(|path| events[path.as_str().unwrap()].as_array().unwrap().clone())
            .collect();
        let (offsets, batches) = stored(seen.offsets.len(), &blocks);
        assert_eq!(seen.offsets, offsets, "{name}");
        assert_eq!(seen.batches, batches, "{name}");
        let stopped_at = seen
            .error
            .as_ref()
            .and_then(CaptureFormatError::sequence_number);
        assert_eq!(
            stopped_at,
            asked.get("stopped_at").map(|at| at.as_i64().unwrap()),
            "{name}"
        );
        if let Some(error) = &seen.error {
            check_error(error, &asked, &files, offsets.len(), &events);
        }
        let expected = fs::read_to_string(case.join("expected.jsonl")).unwrap();
        let expected: Vec<Value> = expected
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        assert_eq!(seen.lines, expected, "{name}");
    }
    assert!(count >= AT_LEAST, "{count} cases");
    assert_eq!(with_storage, WITH_STORAGE);
}

/// One file of a partition case.
fn file(case: &str, file: &str) -> Vec<u8> {
    let folder = cases("partition")
        .into_iter()
        .find(|folder| folder.ends_with(case));
    fs::read(folder.unwrap().join("blobs").join(file)).unwrap()
}

/// The number 1, and in the same block the number 2, whose event cannot be used.
fn good_then_bad() -> Vec<u8> {
    let name = "bad-event-before-a-damaged-block";
    let folder = cases("stream")
        .into_iter()
        .find(|folder| folder.ends_with(name));
    fs::read(folder.unwrap().join("blobs/events.avro")).unwrap()
}

/// A file with the number 1, then this one, then a file with the number 9.
fn with_a_file_between(between: Vec<u8>) -> Files {
    let case = "no-new-start-at-a-damaged-file";
    Files::of([file(case, "1.avro"), between, file(case, "4.avro")])
}

fn no_file() -> Vec<u8> {
    b"no Capture file".to_vec()
}

/// Files with one event in a block can be read, and those with two cannot.
fn one_record() -> Limits {
    Limits {
        max_block_records: 1,
        ..Limits::default()
    }
}

/// Somebody has to act, and the program is not told how to leave the file out (ITEM-22).
#[test]
fn a_file_over_a_limit_names_no_start_behind_it() {
    let files = with_a_file_between(file("larger-step", "2.avro"));

    let error = read(&files.listed(), one_record(), false).error.unwrap();

    assert_eq!(error.limit(), Some((CaptureLimitName::BlockRecords, 1)));
    assert_eq!(error.new_start(), None);
    assert_eq!(error.file_name(), Some(&*files.0[1].0));
    assert_eq!(error.last_sequence_number(), Some(1));
    // The same list has one if the file between cannot be used.
    let files = with_a_file_between(no_file());
    let error = read(&files.listed(), one_record(), false).error.unwrap();
    assert_eq!(error.new_start(), Some(9));
}

#[test]
fn the_search_behind_a_file_gives_up_at_a_file_over_a_limit() {
    let case = "no-new-start-at-a-damaged-file";
    let over = file("larger-step", "2.avro");
    let files = Files::of([file(case, "1.avro"), no_file(), over, file(case, "4.avro")]);
    let new_start = |limits| {
        read(&files.listed(), limits, false)
            .error
            .unwrap()
            .new_start()
    };

    assert_eq!(new_start(one_record()), None);
    assert_eq!(new_start(Limits::default()), Some(4));
}

/// The file behind the bad one has an empty block first, and then one with the number 3.
#[test]
fn the_search_passes_over_an_empty_block_at_the_start_of_a_file() {
    let case = "no-new-start-at-a-damaged-file";
    let behind = file("empty-blocks-at-the-step", "2.avro");
    let files = Files::of([
        file(case, "1.avro"),
        no_file(),
        behind,
        file(case, "4.avro"),
    ]);

    let error = read(&files.listed(), Limits::default(), false)
        .error
        .unwrap();

    assert_eq!(error.new_start(), Some(3));
}

#[test]
fn the_search_gives_up_at_a_damaged_block() {
    let case = "no-new-start-at-a-damaged-file";
    let damaged = file("damage-right-after-the-step", "2.avro");
    let files = Files::of([
        file(case, "1.avro"),
        no_file(),
        damaged,
        file(case, "4.avro"),
    ]);

    let error = read(&files.listed(), Limits::default(), false)
        .error
        .unwrap();

    assert_eq!(error.new_start(), None);
}

/// A new read there would give the event again that the program has had.
#[test]
fn the_number_of_the_last_event_is_no_new_start() {
    let one = file("damage-right-after-the-step", "1.avro");
    let files = Files::of([one.clone(), no_file(), one]);

    let error = read(&files.listed(), Limits::default(), false)
        .error
        .unwrap();

    assert_eq!(error.last_sequence_number(), Some(1));
    assert_eq!(error.new_start(), None);
}

#[test]
fn the_good_events_of_a_block_come_before_the_error_of_a_bad_one() {
    let files = Files::of([
        good_then_bad(),
        file("no-new-start-at-a-damaged-file", "4.avro"),
    ]);

    let seen = read(&files.listed(), Limits::default(), false);

    assert_eq!(seen.batches, [1]);
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::OffsetUnusable);
    assert_eq!(
        (error.sequence_number(), error.last_sequence_number()),
        (Some(2), Some(1))
    );
    assert_eq!(error.new_start(), Some(9));
}

/// A new read that starts there gives that event, and only then ends with an error of its own.
#[test]
fn a_bad_event_behind_the_first_does_not_take_the_new_start_away() {
    let files = Files::of([no_file(), good_then_bad()]);

    let error = read(&files.listed(), Limits::default(), false)
        .error
        .unwrap();

    assert_eq!(error.new_start(), Some(1));
}

/// The gap, the good events and the error come one by one, and the search has not run while the events come out.
#[test]
fn a_gap_and_good_events_come_before_the_error_of_the_same_block() {
    let files = Files::of([
        file("no-new-start-at-a-damaged-file", "1.avro"),
        file("new-start-before-a-later-bad-event", "3.avro"),
        file("no-new-start-at-a-damaged-file", "4.avro"),
    ]);
    let listed = files.listed();
    let mut items = FilesRead::new(&listed, Limits::default());
    let numbers = |item: Option<Result<Item, ReadError>>| -> Vec<i64> {
        let Some(Ok(Item::Events(events))) = item else {
            panic!("{item:?}");
        };
        events
            .events()
            .map(|event| event.sequence_number())
            .collect()
    };

    assert_eq!(numbers(items.next()), [1]);
    let Some(Ok(Item::Gap(gap))) = items.next() else {
        panic!("no gap");
    };
    assert_eq!(gap.last_known.sequence_number, 1);
    assert_eq!(gap.next_found.unwrap().sequence_number, 5);
    assert_eq!(numbers(items.next()), [5]);
    assert_eq!(
        items.read.last_sequence_number(),
        Some(5),
        "the search would have gone on to 9"
    );
    let Some(Err(ReadError::Capture(error))) = items.next() else {
        panic!("no error");
    };
    assert_eq!(error.kind(), CaptureErrorKind::OffsetUnusable);
    assert_eq!(error.file_name(), Some(&*files.0[1].0));
    assert_eq!(
        (error.sequence_number(), error.record()),
        (Some(6), Some(1))
    );
    assert_eq!(
        (error.last_sequence_number(), error.new_start()),
        (Some(5), Some(9))
    );
    assert!(items.next().is_none());
}

/// No number comes after the greatest, so there is no gap before the error.
#[test]
fn any_number_after_the_greatest_is_an_error_alone() {
    let greatest = file("greatest-number-then-least", "1.avro");
    let files = Files::of([greatest, file("no-new-start-at-a-damaged-file", "1.avro")]);

    let seen = read(&files.listed(), Limits::default(), false);

    assert_eq!(seen.lines.len(), 2, "the event and the end");
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    assert_eq!(error.last_sequence_number(), Some(i64::MAX));
}

/// The second file is decoded in full, so its fault is the number and not the limit.
#[test]
fn a_limit_on_a_file_starts_anew_with_the_next_one() {
    let deflated = file("file-with-another-header", "2.avro");
    let files = Files::of([deflated.clone(), deflated]);
    let listed = files.listed();
    let limits = |max_decompressed_file_bytes| Limits {
        max_decompressed_file_bytes,
        ..Limits::default()
    };
    let just_enough =
        (1..10_000).find(|bytes| read(&listed[..1], limits(*bytes), false).error.is_none());

    let just_enough = just_enough.unwrap();
    let one_less = read(&listed[..1], limits(just_enough - 1), false).error;
    let limit = (CaptureLimitName::DecompressedFileBytes, just_enough - 1);
    assert_eq!(one_less.unwrap().limit(), Some(limit));

    let error = read(&listed, limits(just_enough), false).error.unwrap();

    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
}

#[test]
fn a_lack_of_memory_ends_the_read_and_names_no_file() {
    let files = with_a_file_between(no_file());
    let listed = files.listed();
    let mut items = FilesRead::new(&listed, Limits::default());
    items.ready = super::Ready::error(ReadError::OutOfMemory);

    assert!(matches!(items.next(), Some(Err(ReadError::OutOfMemory))));
    assert!(items.next().is_none());
}
