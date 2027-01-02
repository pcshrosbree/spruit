//! Many small lists of files, each with the stream that has to come. A function that was written from the specification alone, without a look at either
//! library, gives those streams. So these tests can find a mistake that both libraries share. The README beside the lists says how a list is
//! written, and what the lists do not show.

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use super::made_files::{FileMaker, MOST_RECORDS, unless_null};
#[cfg(feature = "storage")]
use super::stored_read::{PARTS, StoredRead};
use super::{Files, ReadOfFiles, reason_of, written_error};
use crate::capture::error_name::ErrorName;
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::partition::files_error::FilesError;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::search::Start;
use crate::partition::{FilesRead, Gap, Item};
use crate::{CaptureErrorKind, CaptureLimitName, ReadError, Timestamp};

/// How many lists there were when they were last changed. There can be more, and each is read.
const AT_LEAST: usize = 6_865;

#[test]
fn every_small_list_gives_its_expected_stream() {
    every_list(|files, start| {
        let listed = files.listed();
        stream_of(
            FilesRead::new(&listed, start_of(start), limits()),
            files,
            start,
        )
    });
}

#[cfg(feature = "storage")]
#[test]
fn every_small_list_gives_it_from_storage_too() {
    for part in PARTS {
        every_list(|files, start| {
            stream_of(
                StoredRead::new(files, part, start_of(start), limits()),
                files,
                start,
            )
        });
    }
}

pub(super) fn limits() -> Limits {
    Limits {
        max_block_records: MOST_RECORDS,
        ..Limits::default()
    }
}

/// `reads` is given the files and the start, and says what came.
fn every_list(reads: impl Fn(&Files, &Value) -> (Value, Value)) {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/partition-lists/lists.jsonl");
    let lists = fs::read_to_string(path).unwrap();
    let maker = FileMaker::new();
    let mut different = Vec::new();
    for (index, line) in lists.lines().enumerate() {
        let list: Value = serde_json::from_str(line).unwrap();
        let made = list["files"].as_array().unwrap().iter();
        let files = Files::with_states(made.map(|file| maker.make(file)));
        let (items, end) = reads(&files, &list["start"]);
        if (&items, &end) != (&list["items"], &list["end"]) {
            different.push(format!(
                "line {}: {line}\n  the read: {items} {end}",
                index + 1
            ));
        }
    }

    assert!(lists.lines().count() >= AT_LEAST);
    let first: Vec<_> = different.iter().take(5).map(String::as_str).collect();
    assert!(
        different.is_empty(),
        "{} lists differ, such as\n{}",
        different.len(),
        first.join("\n")
    );
}

/// The items that a read of the list gives, and how it ends, in the words of the lists.
fn stream_of(read: impl ReadOfFiles, files: &Files, start: &Value) -> (Value, Value) {
    items_of(read, |error, last| end_in_words(&error, last, start, files))
}

/// `ends` says how, by the error and the number of the last event that came out.
pub(super) fn items_of<E>(
    mut read: impl Iterator<Item = Result<Item, E>>,
    ends: impl Fn(E, Option<i64>) -> Value,
) -> (Value, Value) {
    let (mut items, mut last, mut end) = (Vec::new(), None, json!({ "error": null }));
    for item in read.by_ref() {
        match item {
            Ok(Item::Events(events)) => {
                assert!(!events.is_empty(), "a batch has at least one event");
                for event in events.events() {
                    let number = event.sequence_number();
                    let times = [event.enqueued_time(), event.merge_time()];
                    let [enqueued, merge] = times.map(Timestamp::unix_milliseconds);
                    items.push(json!({ "event": [number, enqueued, merge] }));
                    last = Some(number);
                }
            }
            Ok(Item::Gap(gap)) => items.push(gap_in_words(&gap)),
            Err(error) => {
                end = ends(error, last);
                break;
            }
        }
    }
    assert!(read.next().is_none(), "nothing comes after the end");
    (Value::Array(items), end)
}

fn gap_in_words(gap: &Gap) -> Value {
    let bound = |position: Option<EventPosition>| {
        position.map(|at| (at.sequence_number, at.enqueued_time.unix_milliseconds()))
    };
    let (reason, requested) = reason_of(gap);
    json!({
        "gap": reason,
        "last_known": bound(gap.last_known),
        "next_found": bound(gap.next_found),
        "requested": requested,
    })
}

/// `last` is the number of the last event that came out.
pub(super) fn end_in_words(
    error: &FilesError,
    last: Option<i64>,
    start: &Value,
    files: &Files,
) -> Value {
    let index_of = |name: Option<&ErrorName>| files.index_of(name.and_then(ErrorName::field));
    let mut end = match error {
        FilesError::Read(ReadError::Capture(error)) => {
            assert_eq!(error.last_sequence_number(), last);
            if error.kind() == CaptureErrorKind::LimitExceeded {
                let made = (CaptureLimitName::BlockRecords, MOST_RECORDS);
                assert_eq!(error.limit(), Some(made), "the limit that the file is over");
            }
            json!({
                "file": files.index_of(error.file_name()),
                "event": error.sequence_number(),
                "new_start": error.new_start(),
            })
        }
        FilesError::Unavailable(file) => {
            assert_eq!(file.last_sequence_number, last);
            let index = index_of(file.file.as_ref());
            json!({ "file": index, "event": null, "new_start": file.new_start })
        }
        FilesError::OffsetNotFound {
            unread,
            count,
            other_number,
        } => {
            assert_eq!(*count, unread.len());
            let unread = unread.iter().map(|name| index_of(name.as_ref()));
            json!({ "unread": unread.collect::<Vec<_>>(), "other_number": other_number })
        }
        FilesError::PositionMismatch(mismatch) => {
            let asked = start.get("after_event").unwrap_or(&start["at_event"]);
            assert_eq!(mismatch.expected, reference(asked));
            let Reference { position, offset } = &mismatch.found;
            let time = position.enqueued_time.unix_milliseconds();
            json!({ "other_event": [position.sequence_number, time, offset] })
        }
        FilesError::Read(error) => panic!("{error}"),
    };
    let facts = end.as_object_mut().unwrap();
    facts.insert("error".to_owned(), json!(written_error(error)));
    facts.insert("last_given".to_owned(), json!(last));
    end
}

pub(super) fn start_of(start: &Value) -> Start {
    let text = |value: &Value| value.as_str().unwrap().to_owned();
    let number = |key| unless_null(start, key).map(|number| number.as_i64().unwrap());
    let resume = |event, side| {
        Start::Resume(Resume {
            event: reference(event),
            side,
            past_unreadable: start["past_unreadable"].as_bool().unwrap(),
        })
    };
    let kinds = [
        "earliest",
        "newest",
        "at_number",
        "at_time",
        "at_offset",
        "after_offset",
        "after_event",
        "at_event",
    ];
    let mut named = kinds
        .iter()
        .filter_map(|kind| Some((*kind, start.get(kind)?)));
    let (kind, value) = named.next().unwrap();
    assert!(named.next().is_none(), "one kind of start");
    let says_nothing_more = matches!(kind, "earliest" | "newest");
    assert_eq!(value.is_null(), says_nothing_more, "{start}");
    match kind {
        "earliest" => Start::Earliest,
        "newest" => Start::Newest,
        "at_number" => Start::AtNumber(value.as_i64().unwrap()),
        "at_time" => Start::AtTime(value.as_i64().unwrap()),
        "at_offset" => Start::AtOffset {
            offset: text(value),
            sequence_number: number("number"),
        },
        "after_offset" => Start::AfterOffset {
            offset: text(value),
            sequence_number: number("number"),
        },
        "after_event" => {
            let merge_time = number("merge_time");
            resume(value, Side::After { merge_time })
        }
        _ => resume(value, Side::At),
    }
}

fn reference(event: &Value) -> Reference {
    Reference {
        position: EventPosition {
            sequence_number: event[0].as_i64().unwrap(),
            enqueued_time: Timestamp::new(event[1].as_i64().unwrap()),
        },
        offset: event[2].as_str().unwrap().to_owned(),
    }
}
