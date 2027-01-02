//! The partition cases in `testdata/partition/`, which both languages share, and what a case cannot show.

#[cfg(feature = "storage")]
mod at_a_stall_random_tests;
#[cfg(feature = "storage")]
mod at_a_stall_tests;
#[cfg(feature = "storage")]
mod at_the_end_tests;
#[cfg(feature = "storage")]
mod behind_the_files_random_tests;
#[cfg(feature = "storage")]
pub(crate) mod checkpoint_tests;
#[cfg(feature = "storage")]
mod failed_list_tests;
#[cfg(feature = "storage")]
mod fetched_files_tests;
pub(crate) mod first_checkpoint_tests;
#[cfg(feature = "storage")]
mod join_tests;
#[cfg(feature = "storage")]
mod joined_checkpoint_tests;
#[cfg(feature = "storage")]
mod joined_number_failed_tests;
#[cfg(feature = "storage")]
mod joined_number_tests;
#[cfg(feature = "storage")]
mod joined_offset_tests;
#[cfg(feature = "storage")]
mod joined_search_tests;
#[cfg(feature = "storage")]
mod joined_time_tests;
#[cfg(feature = "storage")]
mod known_events_tests;
#[cfg(feature = "storage")]
mod listed_read_tests;
mod look_up_tests;
#[cfg(feature = "storage")]
mod lost_place_look_tests;
mod made_files;
mod memory_read_tests;
mod random_lists;
#[cfg(feature = "storage")]
mod shared_time_tests;
#[cfg(feature = "storage")]
pub(crate) mod shelf;
mod small_list_tests;
mod steps_tests;
#[cfg(feature = "storage")]
mod stored_files_tests;
#[cfg(feature = "storage")]
mod stored_read;
#[cfg(feature = "storage")]
mod way_back_read_tests;
#[cfg(feature = "storage")]
mod way_back_tests;
#[cfg(feature = "storage")]
mod which_error_tests;
#[cfg(feature = "storage")]
mod which_storage_error_tests;

use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use serde_json::{Value, json};

use self::first_checkpoint_tests::{first_checkpoint_of, what_the_step_gives};
use super::begun::Begun;
use super::files_error::{FilesError, Mismatch};
use super::listed_file::{Answered, Content, ListedFile, Unavailable};
use super::resume::{Reference, Resume, Side};
use super::search::Start;
use super::steps::FailureKind;
use super::{FilesRead, Item};
use crate::canonical_form::{
    cases, error_name, json_of, milliseconds, place_after, reason_of, reference, stored, written,
    written_gap,
};
use crate::capture::error_name::ErrorName;
use crate::capture::limits::Limits;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::event::time;
use crate::{
    CaptureErrorKind, CaptureFile, CaptureFormatError, CaptureLimitName, ReadError, Timestamp,
};

/// So that cases cannot get lost. There can be more, and each is read.
const AT_LEAST: usize = 274;

/// A read of a list of files, from memory or from storage.
trait ReadOfFiles: Iterator<Item = Result<Item, FilesError>> {
    /// The step in front of the first item, and what it gives.
    fn finds_the_first_checkpoint(&mut self) -> Result<Option<Start>, FilesError>;

    fn first_checkpoint(&self) -> Option<Start>;
}

impl ReadOfFiles for FilesRead<'_> {
    fn finds_the_first_checkpoint(&mut self) -> Result<Option<Start>, FilesError> {
        self.finds_the_first_checkpoint()
            .map(Option::<&Start>::cloned)
    }

    fn first_checkpoint(&self) -> Option<Start> {
        self.first_checkpoint().cloned()
    }
}

/// What a read of a list gave.
struct Seen {
    lines: Vec<Value>,
    /// How many events each batch had.
    batches: Vec<usize>,
    /// The number and offset of each event.
    events: Vec<(i64, String)>,
    /// The error, if it is that of a file whose bytes were there.
    error: Option<CaptureFormatError>,
    /// Any other error.
    other_error: Option<FilesError>,
}

fn written_error(error: &FilesError) -> String {
    match error {
        FilesError::Read(ReadError::Capture(error)) => error_name(error.kind()),
        FilesError::Read(error @ (ReadError::OutOfMemory | ReadError::Io(_))) => panic!("{error}"),
        FilesError::Unavailable(file) => match file.why {
            Unavailable::Changed => "file-changed",
            Unavailable::Gone => "file-gone",
            Unavailable::InArchiveTier => "file-in-archive-tier",
            Unavailable::WithoutEtag => "file-without-etag",
            Unavailable::Empty => "truncated",
            Unavailable::LengthNotKnown => "file-length-unknown",
            Unavailable::Refused(_) => "file-refused",
            Unavailable::NotWhatWasAskedFor(_) => "not-what-was-asked-for",
            Unavailable::NoAddress => "file-without-address",
            Unavailable::TooLong { .. } => "file-too-long",
        }
        .to_owned(),
        FilesError::OffsetNotFound { .. } => "offset-not-found".to_owned(),
        FilesError::PositionMismatch(_) => "position-mismatch".to_owned(),
    }
}

fn read(files: &[ListedFile<'_>], limits: Limits, include_offset: bool) -> Seen {
    read_from(Start::Earliest, files, limits, include_offset)
}

fn read_from(start: Start, files: &[ListedFile<'_>], limits: Limits, include_offset: bool) -> Seen {
    seen_of(FilesRead::new(files, start, limits), include_offset)
}

fn seen_of(
    mut items: impl Iterator<Item = Result<Item, FilesError>>,
    include_offset: bool,
) -> Seen {
    let (mut lines, mut batches, mut seen) = (Vec::new(), Vec::new(), Vec::new());
    let end = items.try_for_each(|item| {
        match item? {
            Item::Gap(gap) => lines.push(written_gap(&gap)),
            Item::Events(events) => {
                batches.push(events.events().count());
                for event in events.events() {
                    lines.push(written(event, include_offset));
                    seen.push((event.sequence_number(), event.offset().to_owned()));
                }
            }
        }
        Ok(())
    });
    assert!(items.next().is_none(), "nothing comes after the end");
    let error = end.err();
    let name = error.as_ref().map(written_error);
    lines.push(json!({ "end": { "error": name } }));
    let last = seen.last().map(|(number, _)| *number);
    let (error, other_error) = match error {
        Some(FilesError::Read(ReadError::Capture(error))) => {
            assert_eq!(error.last_sequence_number(), last);
            (Some(error), None)
        }
        Some(FilesError::Unavailable(file)) => {
            assert_eq!(file.last_sequence_number, last);
            (None, Some(FilesError::Unavailable(file)))
        }
        other => (None, other),
    };
    Seen {
        lines,
        batches,
        events: seen,
        error,
        other_error,
    }
}

/// A list of files made for a test, each with a name that sorts in this order.
struct Files(Vec<(String, Result<Vec<u8>, Unavailable>)>);

impl Files {
    fn of(contents: impl IntoIterator<Item = Vec<u8>>) -> Self {
        Self::with_states(contents.into_iter().map(Ok))
    }

    fn with_states(contents: impl IntoIterator<Item = Result<Vec<u8>, Unavailable>>) -> Self {
        let named = contents
            .into_iter()
            .enumerate()
            .map(|(index, content)| (format!("{}.avro", (index + 1) * 10), content));
        Self(named.collect())
    }

    /// The files of a case. One that storage does not give has its state in place of its bytes.
    fn of_case(case: &Path, asked: &Value) -> Self {
        let state = |path: &Value| {
            let states = asked.get("storage")?.as_array().unwrap();
            let state = states.iter().find(|state| state["file"] == *path)?;
            Some(match state["state"].as_str().unwrap() {
                "changed" => Unavailable::Changed,
                "gone" => Unavailable::Gone,
                "archived" => Unavailable::InArchiveTier,
                "refused" => Unavailable::Refused(Answered::default()),
                "empty" => Unavailable::Empty,
                "empty-and-changed" => Unavailable::Changed,
                "empty-without-an-etag" | "length-unknown" => Unavailable::LengthNotKnown,
                other => panic!("{other}"),
            })
        };
        let content = |path: &Value| {
            state(path).map_or_else(
                || Ok(fs::read(case.join(path.as_str().unwrap())).unwrap()),
                Err,
            )
        };
        Self::with_states(asked["files"].as_array().unwrap().iter().map(content))
    }

    fn listed(&self) -> Vec<ListedFile<'_>> {
        let listed = self.0.iter().map(|(name, content)| ListedFile {
            name,
            content: match content {
                Ok(bytes) => Content::Bytes(bytes),
                Err(state) => Content::Unavailable(*state),
            },
        });
        listed.collect()
    }

    fn bytes(&self, index: usize) -> &[u8] {
        self.0[index].1.as_ref().unwrap()
    }

    /// The place in the list of the file with this name.
    fn index_of(&self, name: Option<&str>) -> usize {
        let index = self.0.iter().position(|(other, _)| name == Some(other));
        index.expect("the error names a file of the list")
    }
}

fn at_offset(offset: &str) -> Start {
    Start::AtOffset {
        offset: offset.to_owned(),
        sequence_number: None,
    }
}

fn after_offset(offset: &str) -> Start {
    Start::AfterOffset {
        offset: offset.to_owned(),
        sequence_number: None,
    }
}

/// The start of a case.
fn start_of(asked: &Value) -> Start {
    let start = &asked["start"];
    if let Some(word) = start.as_str() {
        return match word {
            "earliest" => Start::Earliest,
            "newest" => Start::Newest,
            other => panic!("{other}"),
        };
    }
    let (kind, value) = start.as_object().unwrap().iter().next().unwrap();
    let text = || value.as_str().unwrap().to_owned();
    match &**kind {
        "at_sequence_number" => Start::AtNumber(value.as_i64().unwrap()),
        "after_sequence_number" => {
            let next = value.as_i64().unwrap().checked_add(1);
            Start::AtNumber(next.unwrap())
        }
        "at_time" => Start::AtTime(time::rounded_up(moment(&text()))),
        "at_offset" | "after_offset" => {
            // The offset alone, or an object that has the number too.
            let offset = value.get("offset").unwrap_or(value);
            let offset = offset.as_str().unwrap().to_owned();
            let sequence_number = value.get("seq").map(|number| number.as_i64().unwrap());
            if kind == "at_offset" {
                Start::AtOffset {
                    offset,
                    sequence_number,
                }
            } else {
                Start::AfterOffset {
                    offset,
                    sequence_number,
                }
            }
        }
        "after_event" | "after_undelivered_event" | "at_event" => {
            let merge_time = value.get("merge_time").map(milliseconds);
            // Only an event that the program has had gives one.
            assert_eq!(merge_time.is_some(), kind == "after_event");
            Start::Resume(Resume {
                event: reference(value),
                side: if kind == "at_event" {
                    Side::At
                } else {
                    Side::After { merge_time }
                },
                past_unreadable: asked.get("past_unreadable").is_some(),
            })
        }
        other => panic!("{other}"),
    }
}

/// A time with three or seven digits after the second.
pub(crate) fn moment(text: &str) -> SystemTime {
    let (second, fraction) = text.trim_end_matches('Z').split_once('.').unwrap();
    let whole = time::parse(&format!("{second}.0000000Z")).unwrap();
    let nanoseconds = format!("{fraction:0<9}").parse().unwrap();
    at_millisecond(whole) + Duration::from_nanos(nanoseconds)
}

/// Counted from the beginning of 1970, before which it is negative.
fn at_millisecond(millisecond: i64) -> SystemTime {
    let distance = Duration::from_millis(millisecond.unsigned_abs());
    if millisecond < 0 {
        SystemTime::UNIX_EPOCH - distance
    } else {
        SystemTime::UNIX_EPOCH + distance
    }
}

/// The numbers of the events that a file of a case has.
fn numbers_of(stored: &Value) -> Vec<i64> {
    let blocks = stored.as_array().unwrap().iter();
    let events = blocks.flat_map(|block| block.as_array().unwrap());
    events.map(|event| event["seq"].as_i64().unwrap()).collect()
}

/// What is wrong with the bytes of a file, whatever its events are.
fn fault_in(bytes: &[u8]) -> CaptureFormatError {
    let read = || {
        let mut file = CaptureFile::open(bytes)?.events();
        while file.read_stored(&mut EventBatch::new())? {}
        Ok(())
    };
    match read() {
        Err(ReadError::Capture(error)) => error,
        other => panic!("{other:?}"),
    }
}

/// The error of a case for a file whose bytes are there: which file it names, where in it the fault is, and where a new read
/// can start.
fn check_error(
    error: &CaptureFormatError,
    asked: &Value,
    files: &Files,
    events: &Value,
    given: usize,
) {
    let failed = files.index_of(error.file_name());
    let paths: Vec<_> = asked["files"]
        .as_array()
        .unwrap()
        .iter()
        .map(|path| path.as_str().unwrap())
        .collect();
    let path = paths[failed];
    let expected = asked.get("new_start").expect("a case with an error has it");
    assert_eq!(error.new_start(), expected.as_i64());
    assert_ne!(
        error.kind(),
        CaptureErrorKind::LimitExceeded,
        "the file cannot be used"
    );
    let Some(number) = error.sequence_number() else {
        assert_eq!(asked["damage"]["file"], path);
        // The fault is where the decoder alone finds it, which does not judge the events.
        let alone = fault_in(files.bytes(failed));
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
    // Which event it is follows from the case alone, and not from what the error says. From the earliest event, it is the one
    // after those that came out. With any other start, no other event of the case has its number.
    let numbers = paths.iter().enumerate().flat_map(|(file, path)| {
        let numbers = numbers_of(&events[*path]);
        let places = numbers.into_iter().enumerate();
        places.map(move |(place, number)| (number, (file, place)))
    });
    let at_fault: Vec<_> = if asked["start"] == "earliest" {
        numbers.skip(given).take(1).collect()
    } else {
        numbers.filter(|(other, _)| *other == number).collect()
    };
    let [(_, (file, before))] = at_fault[..] else {
        panic!("{at_fault:?}");
    };
    assert_eq!((at_fault[0].0, file), (number, failed));
    let place = place_after(before, files.bytes(failed), &events[path]);
    assert_eq!(
        (error.offset(), error.record()),
        (Some(place.0), Some(place.1))
    );
}

/// Every other error of a case.
fn check_other_error(error: &FilesError, asked: &Value, files: &Files) {
    let index_of = |path: &Value| {
        let paths = asked["files"].as_array().unwrap();
        paths.iter().position(|other| other == path).unwrap()
    };
    match error {
        FilesError::Unavailable(file) => {
            let failed = files.index_of(file.file.as_ref().and_then(ErrorName::field));
            assert_eq!(asked["failed_file"], asked["files"][failed]);
            let expected = asked.get("new_start").expect("a case with an error has it");
            assert_eq!(file.new_start, expected.as_i64());
        }
        FilesError::OffsetNotFound {
            unread,
            count,
            other_number,
        } => {
            let named = unread
                .iter()
                .map(|name| files.index_of(name.as_ref().and_then(ErrorName::field)));
            let expected = asked["unread"].as_array().unwrap().iter().map(index_of);
            assert_eq!(named.collect::<Vec<_>>(), expected.collect::<Vec<_>>());
            assert_eq!(*count, unread.len());
            let start = asked["start"].as_object().unwrap().values().next();
            let other = asked.get("other_number");
            assert_eq!(
                other.is_some(),
                start.unwrap().get("seq").is_some(),
                "a case whose start has a number says it"
            );
            let other = other.filter(|other| !other.is_null());
            assert_eq!(*other_number, other.map(|other| other.as_i64().unwrap()));
        }
        FilesError::PositionMismatch(mismatch) => {
            let start = asked["start"].as_object().unwrap().values().next();
            assert_eq!(mismatch.expected, reference(start.unwrap()));
            assert_eq!(mismatch.found, reference(&asked["other_event"]));
        }
        FilesError::Read(error) => panic!("{error}"),
    }
}

#[test]
fn every_case_gives_its_expected_stream() {
    every_case(|case| {
        let listed = case.files.listed();
        plays(case, || {
            FilesRead::new(&listed, start_of(&case.asked), Limits::default())
        });
    });
}

#[cfg(feature = "storage")]
#[test]
fn every_case_gives_it_from_storage_too() {
    every_case(|case| {
        for part in stored_read::PARTS {
            let start = || start_of(&case.asked);
            plays(case, || {
                stored_read::StoredRead::new(&case.files, part, start(), Limits::default())
            });
        }
    });
}

/// A shared case for a read of files.
struct FilesCase {
    folder: PathBuf,
    asked: Value,
    files: Files,
    expected: Vec<Value>,
}

fn every_case(plays: impl Fn(&FilesCase)) {
    let mut count = 0;
    for folder in cases("partition") {
        let asked = json_of(&folder.join("case.json"));
        count += 1;
        let name = folder.display();
        assert_eq!(asked["read"], "files-only", "{name}");
        assert_eq!(asked["until"], "caught-up", "{name}");
        assert_eq!(asked["asks_hub"], false, "{name}");
        let expected = fs::read_to_string(folder.join("expected.jsonl")).unwrap();
        let expected = expected.lines();
        plays(&FilesCase {
            files: Files::of_case(&folder, &asked),
            expected: expected
                .map(|line| serde_json::from_str(line).unwrap())
                .collect(),
            asked,
            folder,
        });
    }
    assert!(count >= AT_LEAST, "{count} cases");
}

/// Without the step in front of the first item, and with it.
fn plays<R: ReadOfFiles>(case: &FilesCase, begins: impl Fn() -> R) {
    let FilesCase {
        folder,
        asked,
        files,
        expected,
    } = case;
    let name = folder.display();
    let include_offset = asked["include_offset"].as_bool().unwrap();
    let mut read = begins();
    let seen = seen_of(&mut read, include_offset);
    assert_eq!(seen.lines, *expected, "{name}");
    let first_checkpoint = first_checkpoint_of(asked);
    assert!(
        read.first_checkpoint() == first_checkpoint,
        "{name}: the first checkpoint"
    );
    let mut read = begins();
    match read.finds_the_first_checkpoint() {
        Ok(given) => {
            assert!(given == what_the_step_gives(asked), "{name}: the step");
            let rest = seen_of(&mut read, include_offset).lines;
            assert_eq!(rest, *expected, "{name}: behind the step");
        }
        Err(error) => {
            let end = json!({ "end": { "error": written_error(&error) } });
            assert_eq!(*expected, [end], "{name}: the step");
            assert!(read.next().is_none(), "{name}: the error comes once");
        }
    }
    assert!(
        read.first_checkpoint() == first_checkpoint,
        "{name}: the first checkpoint behind the step"
    );
    let events = json_of(&folder.join("events.json"));
    check_events(&seen, asked, files, &events);
    let error = seen.error.as_ref();
    assert_eq!(
        error.and_then(CaptureFormatError::sequence_number),
        asked.get("stopped_at").map(|at| at.as_i64().unwrap()),
        "{name}"
    );
    if let Some(error) = error {
        check_error(error, asked, files, &events, seen.events.len());
    }
    if let Some(error) = &seen.other_error {
        check_other_error(error, asked, files);
    }
}

/// Each event has its offset, also if the case does not ask for it, and a batch has the events of one block.
fn check_events(seen: &Seen, asked: &Value, files: &Files, events: &Value) {
    let Some((first, offset)) = seen.events.first() else {
        assert!(seen.batches.is_empty());
        return;
    };
    // Two histories can have an event with the same number and offset. Only the time tells those apart.
    let mut lines = seen.lines.iter();
    let first_event = lines.find_map(|line| line.get("event")).unwrap();
    let time = json!(["x-opt-enqueued-time", { "long": milliseconds(&first_event["enqueued"]) }]);
    let paths = asked["files"].as_array().unwrap().iter().zip(&files.0);
    // A file that cannot be had gives no event, whatever the folder of the case has for it.
    let there = paths.filter(|(_, (_, content))| content.is_ok());
    let blocks = there.flat_map(|(path, _)| events[path.as_str().unwrap()].as_array().unwrap());
    // From the event on at which the read starts. After an offset, that is the one behind the event that has it.
    let after = asked["start"].get("after_offset");
    let begins_after = |event: &Value| {
        after.is_some_and(|after| match after.get("offset") {
            Some(offset) => *offset == event["offset"] && after["seq"] == event["seq"],
            None => *after == event["offset"],
        })
    };
    let (mut started, mut found) = (false, false);
    let blocks: Value = blocks
        .map(|block| {
            let due = block.as_array().unwrap().iter().filter(|event| {
                let stored = event["system_properties"].as_array().unwrap();
                let is_first =
                    event["seq"] == *first && event["offset"] == **offset && stored.contains(&time);
                started |= is_first && (found || after.is_none());
                found |= begins_after(event);
                started
            });
            due.cloned().collect::<Value>()
        })
        .collect();
    let (offsets, batches) = stored(seen.events.len(), &blocks);
    let seen_offsets: Vec<_> = seen.events.iter().map(|(_, offset)| &**offset).collect();
    assert_eq!(seen_offsets, offsets);
    assert_eq!(seen.batches, batches);
}

/// One file of a partition case.
fn file(case: &str, file: &str) -> Vec<u8> {
    let folder = cases("partition")
        .into_iter()
        .find(|folder| folder.ends_with(case));
    fs::read(folder.unwrap().join("blobs").join(file)).unwrap()
}

/// The file of a stream case.
fn stream_file(case: &str) -> Vec<u8> {
    let folder = cases("stream")
        .into_iter()
        .find(|folder| folder.ends_with(case));
    fs::read(folder.unwrap().join("blobs/events.avro")).unwrap()
}

/// The number 1, and in the same block the number 2, whose event cannot be used.
fn good_then_bad() -> Vec<u8> {
    stream_file("bad-event-before-a-damaged-block")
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
    let mut items = FilesRead::new(&listed, Start::Earliest, Limits::default());
    let numbers = |item: Option<Result<Item, FilesError>>| -> Vec<i64> {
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
    assert_eq!(gap.last_known.unwrap().sequence_number, 1);
    assert_eq!(gap.next_found.unwrap().sequence_number, 5);
    assert_eq!(numbers(items.next()), [5]);
    assert_eq!(
        items.onwards.walk.given.last_sequence_number(),
        Some(5),
        "the search would have gone on to 9"
    );
    let Some(Err(FilesError::Read(ReadError::Capture(error)))) = items.next() else {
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
    // It may be another history.
    #[cfg(feature = "storage")]
    {
        use crate::partition::which_error::{Rank, Ranked};
        let error = FilesError::from(ReadError::Capture(error));
        assert_eq!(error.rank(), Rank::Sign);
    }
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
    let mut items = FilesRead::new(&listed, Start::Earliest, Limits::default());
    items.start = None;
    items.goes_on_from(Begun::failed(ReadError::OutOfMemory.into()));

    assert!(matches!(
        items.next(),
        Some(Err(FilesError::Read(ReadError::OutOfMemory)))
    ));
    assert!(items.next().is_none());
}

#[test]
fn a_lack_of_memory_ends_a_search_and_the_fault_of_a_file_does_not() {
    let lack = FilesError::from(ReadError::OutOfMemory);
    let gone = FilesError::unavailable(Unavailable::Gone);

    assert!(lack.passed_over().is_err());
    assert!(gone.passed_over().is_ok());
}

/// Nor is an I/O error a fault of the file: another try can succeed.
#[test]
fn an_io_error_ends_a_search() {
    let failed = FilesError::from(ReadError::Io(std::io::Error::other("the disk fails")));

    assert_eq!(failed.kind(), FailureKind::CannotGoOn);
    assert!(failed.passed_over().is_err());
}

/// A sound file over a limit is never passed over at the newest event: another limit would show what it holds.
#[test]
fn a_file_over_a_limit_ends_a_start_at_the_newest_event() {
    let case = "no-new-start-at-a-damaged-file";
    let over = file("larger-step", "2.avro");
    let seen = |last: Result<Vec<u8>, Unavailable>, limits| {
        let files = Files::with_states([Ok(file(case, "1.avro")), Ok(over.clone()), last]);
        read_from(Start::Newest, &files.listed(), limits, false)
    };

    // It decides before a file that can be passed over, though that one is behind it.
    let error = seen(Err(Unavailable::InArchiveTier), one_record()).error;
    assert_eq!(
        error.as_ref().and_then(CaptureFormatError::limit),
        Some((CaptureLimitName::BlockRecords, 1))
    );
    assert_eq!(error.unwrap().file_name(), Some("20.avro"));
    // A file that has gone decides before it.
    let error = seen(Err(Unavailable::Gone), one_record()).other_error;
    let Some(FilesError::Unavailable(gone)) = error else {
        panic!("{error:?}");
    };
    assert_eq!(
        gone.file.as_ref().and_then(ErrorName::field),
        Some("30.avro")
    );
    // With the usual limits, the archived file alone counts, and it can be passed over.
    let passed = seen(Err(Unavailable::InArchiveTier), Limits::default());
    assert!(passed.error.is_none() && passed.other_error.is_none());
    assert_eq!(passed.lines[0]["gap"]["reason"], "file-unreadable");
}

/// The files in a group that decides are taken in the order of the list, though the search goes backwards.
#[test]
fn the_first_of_two_files_over_a_limit_gives_the_error_at_the_newest_event() {
    let over = file("larger-step", "2.avro");
    let files = Files::of([over.clone(), over]);

    let error = read_from(Start::Newest, &files.listed(), one_record(), false).error;

    assert_eq!(error.unwrap().file_name(), Some("10.avro"));
}

/// The search for a number meets the limit only in the file that can hold it.
#[test]
fn a_file_over_a_limit_ends_a_start_at_a_number_unless_it_is_ruled_out() {
    let files = with_a_file_between(file("larger-step", "2.avro"));
    let start = |number| {
        read_from(
            Start::AtNumber(number),
            &files.listed(),
            one_record(),
            false,
        )
    };

    assert_eq!(
        start(2).error.unwrap().limit(),
        Some((CaptureLimitName::BlockRecords, 1))
    );
    let seen = start(9);
    assert!(seen.error.is_none());
    assert_eq!(seen.events.first().map(|(number, _)| *number), Some(9));
}

/// The event with the offset has not been given, so it says nothing of where a new read can start, and the error does not name
/// it.
#[test]
fn the_event_after_which_a_read_starts_was_not_given() {
    let first = file("larger-step", "1.avro");
    let files = Files::of([first.clone(), no_file(), first]);
    let events = read(&files.listed()[..1], Limits::default(), false).events;
    let (_, offset) = events.last().unwrap();

    let seen = read_from(
        after_offset(offset),
        &files.listed(),
        Limits::default(),
        false,
    );

    assert!(seen.events.is_empty());
    let error = seen.error.unwrap();
    assert_eq!(error.last_sequence_number(), None);
    assert_eq!(error.new_start(), Some(events[0].0));
}

#[test]
fn a_name_that_can_hold_a_secret_is_left_out_of_every_error() {
    let name = "https://example.com:secret/00.avro?sig=secret";
    let listed = [ListedFile {
        name,
        content: Content::Unavailable(Unavailable::Gone),
    }];
    for start in [Start::Earliest, at_offset("1")] {
        let error = read_from(start, &listed, Limits::default(), false).other_error;
        let text = format!("{error:?} {}", error.as_ref().unwrap());
        assert!(!text.contains("secret"), "{text}");
    }
}

/// Such a file can be sound, and hold events that this reader cannot see.
#[test]
fn a_file_with_another_codec_or_schema_ends_a_start_at_the_newest_event() {
    let capture = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/capture");
    let schema = fs::read(capture.join("departures/schema-field-renamed.avro")).unwrap();
    let codec = file("resume-not-past-a-file-with-another-codec", "1.avro");
    for (refused, kind) in [
        (schema, CaptureErrorKind::UnexpectedSchema),
        (codec, CaptureErrorKind::UnsupportedCodec),
    ] {
        let files = Files::of([file("larger-step", "1.avro"), refused]);

        let seen = read_from(Start::Newest, &files.listed(), Limits::default(), false);

        assert_eq!(seen.error.map(|error| error.kind()), Some(kind));
    }
}

/// The file has the numbers 1 and 2 in a block, and 2 and 3 in the next.
#[test]
fn the_same_number_again_before_the_start_ends_the_read() {
    let files = Files::of([stream_file("sequence-number-twice")]);

    let seen = read_from(
        Start::AtNumber(3),
        &files.listed(),
        Limits::default(),
        false,
    );

    assert!(seen.events.is_empty());
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    assert_eq!(
        (error.sequence_number(), error.record()),
        (Some(2), Some(0))
    );
}

#[test]
fn an_offset_that_another_one_begins_with_is_not_found() {
    let files = Files::of([file("holes-inside-the-files", "1.avro")]);
    let at = |offset: &str| read_from(at_offset(offset), &files.listed(), Limits::default(), false);

    assert_eq!(at("300").events, [(3, "300".to_owned())]);
    assert!(matches!(
        at("30").other_error,
        Some(FilesError::OffsetNotFound { .. })
    ));
}

/// The text says so only if there is such an event.
#[test]
fn the_text_of_an_offset_that_is_not_found_names_the_other_number() {
    let files = Files::of([file("holes-inside-the-files", "1.avro")]);
    let text = |offset: &str| {
        let start = Start::AtOffset {
            offset: offset.to_owned(),
            sequence_number: Some(7),
        };
        let seen = read_from(start, &files.listed(), Limits::default(), false);
        seen.other_error.unwrap().to_string()
    };

    let other = "with its sequence number; an event with this offset has the number 3;";
    assert!(text("300").contains(other), "{}", text("300"));
    assert!(text("30").contains("was not found; 0 of"), "{}", text("30"));
}

/// The file has the number 4 in a block and 6 in the next.
#[test]
fn a_hole_behind_the_start_in_the_same_file_is_no_gap() {
    let files = Files::of([file("holes-inside-the-files", "2.avro")]);

    let seen = read_from(
        Start::AtNumber(4),
        &files.listed(),
        Limits::default(),
        false,
    );

    assert_eq!(seen.batches, [1, 1]);
    assert_eq!(seen.lines.len(), 3, "two events and the end");
}

/// The file has the number 2 at the end of a block, and again at the start of the next. The first one was not given, and yet
/// the second has to be greater.
#[test]
fn the_event_behind_an_offset_is_compared_with_the_one_that_has_it() {
    let files = Files::of([stream_file("sequence-number-twice")]);
    let blocks = json_of(
        &cases("stream")
            .into_iter()
            .find(|folder| folder.ends_with("sequence-number-twice"))
            .unwrap()
            .join("events.json"),
    );
    let first_two = &blocks["blobs/events.avro"][0][1];
    assert_eq!(first_two["seq"], 2);
    let offset = first_two["offset"].as_str().unwrap();

    let seen = read_from(
        after_offset(offset),
        &files.listed(),
        Limits::default(),
        false,
    );

    assert!(seen.events.is_empty());
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    assert_eq!(error.sequence_number(), Some(2));
}

#[test]
fn an_empty_list_has_no_offset_and_every_other_start_ends_at_once() {
    let ends = |start| read_from(start, &[], Limits::default(), false);
    for start in [
        Start::Earliest,
        Start::Newest,
        Start::AtNumber(1),
        Start::AtTime(0),
    ] {
        assert_eq!(ends(start).lines, [json!({ "end": { "error": null } })]);
    }
    let offset = ends(at_offset("1")).other_error;
    assert!(matches!(
        offset,
        Some(FilesError::OffsetNotFound { unread, count: 0, .. }) if unread.is_empty()
    ));
}

/// The error of a search for an offset among files of these names, none of which can be read: the names in its places, the number of
/// all, and its text.
fn offset_not_found_in(names: &[String]) -> (Vec<Option<String>>, usize, String) {
    let content = Content::Unavailable(Unavailable::InArchiveTier);
    let files: Vec<_> = names
        .iter()
        .map(|name| ListedFile { name, content })
        .collect();
    let error = read_from(at_offset("none"), &files, Limits::default(), false).other_error;
    let text = error.as_ref().unwrap().to_string();
    let Some(FilesError::OffsetNotFound { unread, count, .. }) = error else {
        panic!("{error:?}");
    };
    let field = |name: Option<ErrorName>| name?.field().map(str::to_owned);
    (unread.into_iter().map(field).collect(), count, text)
}

/// An archive can have thousands of files that cannot be read. The error names the first 100, and counts all.
#[test]
fn an_error_names_the_first_hundred_files_and_counts_all() {
    for count in [100, 101, 250] {
        let names: Vec<_> = (0..count)
            .map(|number| format!("namespace/hub/0/{number:03}.avro"))
            .collect();

        let (named, counted, text) = offset_not_found_in(&names);

        let first: Vec<_> = names.iter().take(100).cloned().map(Some).collect();
        assert_eq!((named, counted), (first, count));
        assert!(text.contains(&format!("; {count} of the files")), "{text}");
        assert!(
            text.ends_with("; the first is namespace/hub/0/000.avro"),
            "{text}"
        );
    }
}

/// A name that is left out leaves its place, so that the others stay where they are.
#[test]
fn a_name_that_no_error_may_show_leaves_its_place_empty() {
    let found = |names: &[&str]| {
        let names: Vec<_> = names.iter().map(|&name| name.to_owned()).collect();
        offset_not_found_in(&names)
    };
    let some = |name: &str| Some(name.to_owned());

    let (named, count, text) = found(&["0.avro", "me:secret/1.avro", "2.avro"]);
    assert_eq!(
        (named, count),
        (vec![some("0.avro"), None, some("2.avro")], 3)
    );
    assert!(text.ends_with("; the first is 0.avro"), "{text}");

    let (named, count, text) = found(&["me:secret/0.avro", "1.avro"]);
    assert_eq!((named, count), (vec![None, some("1.avro")], 2));
    assert!(text.ends_with("could not be read to their end"), "{text}");

    let (named, count, text) = found(&["a".repeat(100_001).as_str(), "1.avro"]);
    assert_eq!((named, count), (vec![None, some("1.avro")], 2));
    let beginning = "a".repeat(1024);
    assert!(
        text.ends_with(&format!("; the first is {beginning}...")),
        "{text}"
    );
}

/// The number 2 has no offset, which does not count before the start. So the read ends at the damaged block behind it.
#[test]
fn a_bad_event_before_the_start_does_not_hide_the_damage_behind_it() {
    let bytes = stream_file("bad-event-before-a-damaged-block");
    let files = Files::of([bytes.clone()]);

    let error = read_from(
        Start::AtNumber(3),
        &files.listed(),
        Limits::default(),
        false,
    )
    .error;

    let (error, expected) = (error.unwrap(), fault_in(&bytes));
    assert_eq!(
        (error.kind(), error.offset()),
        (expected.kind(), expected.offset())
    );
}

/// The file has an empty block first, and then one with the number 3. It rules out the bad one before it.
#[test]
fn an_empty_first_block_does_not_hide_the_number_that_a_file_begins_with() {
    let files = Files::of([no_file(), file("empty-blocks-at-the-step", "2.avro")]);

    let seen = read_from(
        Start::AtNumber(3),
        &files.listed(),
        Limits::default(),
        false,
    );

    assert!(seen.error.is_none());
    assert_eq!(seen.events[0].0, 3);
}

/// A file with these blocks of events, each given as its number, from 1 to 9. The offset of 4 is `400`, and all have the same
/// time.
pub(crate) fn numbered(blocks: &[&[u8]]) -> Vec<u8> {
    const MARKER: &[u8] = b"spruit-test-sync";
    let of_one = file("no-new-start-at-a-damaged-file", "1.avro");
    let after = |from: usize| {
        let at = (from..of_one.len()).find(|at| of_one[*at..].starts_with(MARKER));
        at.unwrap() + MARKER.len()
    };
    let header = after(0);
    // One event, the size in two bytes, and the record, which begins with the number 1 and the offset 100.
    let block = &of_one[header..after(header) - MARKER.len()];
    let record = &block[3..];
    assert_eq!((block[0], &record[..5]), (2, &b"\x02\x06100"[..]));
    let mut bytes = of_one[..header].to_vec();
    for numbers in blocks {
        let size = numbers.len() * record.len();
        let [low, high] =
            [size * 2 % 128 + 128, size * 2 / 128].map(|part| u8::try_from(part).unwrap());
        assert!(high < 128);
        bytes.extend([u8::try_from(numbers.len() * 2).unwrap(), low, high]);
        for number in *numbers {
            bytes.extend([number * 2, 6, b'0' + number]);
            bytes.extend(&record[3..]);
        }
        bytes.extend(MARKER);
    }
    bytes
}

/// A checkpoint after the event with this number, as [`numbered`] writes it.
fn checkpoint_after(number: u8) -> Resume {
    let one = Files::of([numbered(&[&[number]])]);
    let read = read(&one.listed(), Limits::default(), false);
    let (sequence_number, offset) = read.events[0].clone();
    let enqueued = &read.lines[0]["event"]["enqueued"];
    Resume {
        event: Reference {
            position: EventPosition {
                sequence_number,
                enqueued_time: Timestamp::new(milliseconds(enqueued)),
            },
            offset,
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    }
}

/// What a read gives that goes on after that event.
fn after_event(number: u8, files: &Files, limits: Limits, past_unreadable: bool) -> Seen {
    let start = Start::Resume(Resume {
        past_unreadable,
        ..checkpoint_after(number)
    });
    read_from(start, &files.listed(), limits, false)
}

/// The number at which a read ends that goes on after event 5, though the program would go past a file that cannot be read.
fn falls_at(files: impl IntoIterator<Item = Vec<u8>>) -> Option<i64> {
    let seen = after_event(5, &Files::of(files), Limits::default(), true);
    assert_eq!(seen.lines.len(), 1, "the error alone");
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::SequenceNumberNotRising);
    error.sequence_number()
}

#[test]
fn a_number_that_does_not_rise_before_the_checkpoints_event_ends_a_resume() {
    let end = || numbered(&[&[6]]);
    assert_eq!(falls_at([numbered(&[&[4, 3, 5]]), end()]), Some(3));
    assert_eq!(
        falls_at([numbered(&[&[3, 3, 5]]), end()]),
        Some(3),
        "the same"
    );
    assert_eq!(
        falls_at([numbered(&[&[4], &[3, 5]]), end()]),
        Some(3),
        "between blocks"
    );
    assert_eq!(
        falls_at([numbered(&[&[4, 3, 2, 5]]), end()]),
        Some(3),
        "the first of two"
    );
}

/// Where the event is, nobody can say then.
#[test]
fn a_number_that_does_not_rise_ends_a_resume_also_if_the_event_is_missing() {
    assert_eq!(falls_at([numbered(&[&[4, 3]]), numbered(&[&[6]])]), Some(3));
    assert_eq!(
        falls_at([numbered(&[&[4, 3, 6]])]),
        Some(3),
        "in the same file"
    );
    assert_eq!(falls_at([numbered(&[&[4, 3]])]), Some(3), "at the end");
}

/// The program goes past the damage, and not past the fall before it.
#[test]
fn damage_behind_a_number_that_does_not_rise_does_not_hide_it() {
    let mut damaged = numbered(&[&[4, 3], &[5]]);
    *damaged.last_mut().unwrap() ^= 1;

    assert_eq!(falls_at([damaged, numbered(&[&[6]])]), Some(3));
}

/// It can be sound, and hold the checkpoint's event.
#[test]
fn a_file_over_a_limit_ends_a_resume_whatever_the_program_has_chosen() {
    let files = Files::of([numbered(&[&[4], &[5, 6]]), numbered(&[&[7]])]);

    for past_unreadable in [false, true] {
        let seen = after_event(5, &files, one_record(), past_unreadable);

        assert!(seen.events.is_empty());
        assert_eq!(
            seen.error.unwrap().limit(),
            Some((CaptureLimitName::BlockRecords, 1))
        );
    }
    let seen = after_event(5, &files, Limits::default(), false);
    assert_eq!(
        seen.events
            .iter()
            .map(|(number, _)| *number)
            .collect::<Vec<_>>(),
        [6, 7]
    );
}

/// Every number is less than the one behind the greatest, so nothing can follow it.
#[test]
fn a_resume_after_the_greatest_number_gives_nothing() {
    let greatest = file("greatest-number-then-least", "1.avro");
    let files = Files::of([greatest]);
    let read = read(&files.listed(), Limits::default(), false);
    let (sequence_number, offset) = read.events[0].clone();
    assert_eq!(sequence_number, i64::MAX);
    let enqueued = &read.lines[0]["event"]["enqueued"];
    let start = Start::Resume(Resume {
        event: Reference {
            position: EventPosition {
                sequence_number,
                enqueued_time: Timestamp::new(milliseconds(enqueued)),
            },
            offset,
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    });

    let seen = read_from(start, &files.listed(), Limits::default(), false);

    assert_eq!(seen.lines, [json!({ "end": { "error": null } })]);
}

/// The block that can be read rules the gone file out, though the damage behind it is met first.
#[test]
fn a_gone_file_before_the_last_event_does_not_count_at_the_newest_event() {
    let mut damaged = numbered(&[&[4], &[5]]);
    *damaged.last_mut().unwrap() ^= 1;
    let files = Files::with_states([Err(Unavailable::Gone), Ok(damaged)]);

    let seen = read_from(Start::Newest, &files.listed(), Limits::default(), false);

    assert!(seen.error.is_none() && seen.other_error.is_none());
    assert_eq!(seen.lines[0]["gap"]["reason"], "file-unreadable");
}

/// A file that has gone, one that is over a limit and one that is archived: the first of the three groups that has a file
/// decides, and only an archived file can be passed over.
#[test]
fn the_kind_of_fault_decides_before_the_order_of_the_files_at_a_resume() {
    let over = || Ok(numbered(&[&[4, 5]]));
    let next = || Ok(numbered(&[&[6]]));
    for past_unreadable in [false, true] {
        let archived = Err(Unavailable::InArchiveTier);
        let files = Files::with_states([archived, over(), next()]);
        let seen = after_event(5, &files, one_record(), past_unreadable);
        assert_eq!(seen.lines.len(), 1, "the error alone");
        let error = seen.error.unwrap();
        assert_eq!(error.limit(), Some((CaptureLimitName::BlockRecords, 1)));
        assert_eq!(error.file_name(), Some("20.avro"));
        assert_eq!(error.new_start(), None);

        let files = Files::with_states([over(), Err(Unavailable::Gone), next()]);
        let seen = after_event(5, &files, one_record(), past_unreadable);
        assert_eq!(seen.lines.len(), 1, "the error alone");
        let Some(FilesError::Unavailable(gone)) = seen.other_error else {
            panic!("{:?}", seen.other_error);
        };
        assert_eq!((gone.why, gone.new_start), (Unavailable::Gone, Some(6)));
    }
}

/// The mismatch is found before the fall, or in a later file, which rules out the one with the fall.
#[test]
fn a_mismatch_before_a_number_that_does_not_rise_is_reported() {
    for files in [
        vec![numbered(&[&[4, 5, 3]])],
        vec![numbered(&[&[4, 3]]), numbered(&[&[5, 6]])],
    ] {
        let mut resume = checkpoint_after(5);
        // The offset alone would not make it another event.
        let own = resume.event.position.enqueued_time.unix_milliseconds();
        resume.event.position.enqueued_time = Timestamp::new(own + 1);

        let files = Files::of(files);
        let start = Start::Resume(resume.clone());
        let seen = read_from(start, &files.listed(), Limits::default(), false);

        assert_eq!(seen.lines[0]["gap"]["reason"], "position-mismatch");
        let Some(FilesError::PositionMismatch(mismatch)) = seen.other_error else {
            panic!("{:?}", seen.other_error);
        };
        assert_eq!(mismatch.expected, resume.event);
        assert_eq!(mismatch.found.offset, "500");
    }
}

/// It is no probable match, so no item comes before its error.
#[test]
fn an_event_without_an_offset_ends_a_resume_at_it() {
    let files = Files::of([file("resume-after-an-event-with-an-empty-offset", "1.avro")]);
    let start = Start::Resume(Resume {
        event: reference(
            &json!({ "seq": 2, "offset": "200", "enqueued": "2026-12-17T22:21:14.123Z" }),
        ),
        side: Side::At,
        past_unreadable: false,
    });

    let seen = read_from(start, &files.listed(), Limits::default(), false);

    assert_eq!(seen.lines.len(), 1, "the error alone");
    let error = seen.error.unwrap();
    assert_eq!(error.kind(), CaptureErrorKind::OffsetUnusable);
    assert_eq!(error.sequence_number(), Some(2));
}

/// The offset of the event in the files can be any text, and so can that of a checkpoint.
#[test]
fn a_mismatch_shows_no_offset() {
    let reference = |offset: &str| Reference {
        position: checkpoint_after(5).event.position,
        offset: offset.to_owned(),
    };
    let error = FilesError::PositionMismatch(Box::new(Mismatch {
        expected: reference("https://example.com/?sig=first"),
        found: reference("https://example.com/?sig=second"),
    }));

    let text = format!("{error} {error:?}");

    assert!(text.contains("sequence number 5"), "{text}");
    assert!(!text.contains("sig="), "{text}");
}

/// Its two events have different numbers, so the words must not say that they share one.
#[test]
fn another_history_is_told_with_both_events_and_no_offset() {
    let expected = checkpoint_after(5).event.position;
    let later = expected.enqueued_time.unix_milliseconds() + 10_001;
    let found = EventPosition {
        sequence_number: 0,
        enqueued_time: Timestamp::new(later),
    };
    let error = Mismatch {
        expected: Reference {
            position: expected,
            offset: "https://example.com/?sig=first".to_owned(),
        },
        found: Reference {
            position: found,
            offset: "https://example.com/?sig=second".to_owned(),
        },
    };

    let text = error.to_string();

    for part in [
        "another history",
        "event 0 ",
        "event 5 ",
        &found.enqueued_time.to_string(),
        &expected.enqueued_time.to_string(),
    ] {
        assert!(text.contains(part), "{part}: {text}");
    }
    assert!(!format!("{text} {error:?}").contains("sig="), "{text}");
}
