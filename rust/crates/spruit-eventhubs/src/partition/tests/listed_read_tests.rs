//! A read of files that are fetched one after the other. Of a whole list, it has to give what a read of the same files in memory gives, and behind any file of it, what
//! that gives from there on.

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use super::Files;
use super::made_files::{FileMaker, MOST_RECORDS};
use super::memory_read_tests::shown;
use crate::canonical_form::{cases, json_of};
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::names::partition_names::FileOrder;
use crate::partition::files_error::FilesError;
use crate::partition::listed_file::{Content, ListedFile, Unavailable};
use crate::partition::listed_read::{Behind, ListedRead, ListedStep};
use crate::partition::memory_read::MemoryRead;
use crate::partition::new_files::{FileInTheList, FileVersion};
use crate::partition::resume::{AtTheCheckpoint, Reference, Resume, Side};
use crate::partition::search::Start;
use crate::partition::{FilesRead, Item};

type Fetched = Result<Vec<u8>, Unavailable>;

fn found(files: &[ListedFile<'_>]) -> Vec<FileInTheList<Fetched>> {
    let files = files.iter().zip(0..);
    files
        .map(|(file, second)| FileInTheList {
            order: FileOrder::of_a_second(second),
            version: FileVersion {
                etag: None,
                length: None,
            },
            file: match file.content {
                Content::Bytes(bytes) => Ok(bytes.to_vec()),
                Content::Unavailable(why) => Err(why),
            },
        })
        .collect()
}

/// How many bytes come at once: one, a few, and the whole file.
const PARTS: [usize; 3] = [1, 7, usize::MAX];

fn opens(read: &mut ListedRead, file: &FileInTheList<Fetched>, part: usize) {
    match &file.file {
        Ok(bytes) => read.opens(bytes.len(), part),
        Err(why) => read.cannot_be_had(*why),
    }
}

/// Everything that comes out. Whenever a file is opened, nothing of the one before it is there any more.
fn all_of(
    read: &mut ListedRead,
    files: &[ListedFile<'_>],
    part: usize,
) -> Vec<Result<Item, FilesError>> {
    let list = found(files);
    // Each file's place is its second.
    let name_of = |file: &FileOrder| {
        let place = usize::try_from(file.second()).unwrap();
        files[place].name.to_owned()
    };
    let mut items = Vec::new();
    loop {
        match read.next(&list, name_of) {
            ListedStep::Open(file) => {
                assert!(!read.holds_a_file());
                opens(read, &file, part);
            }
            ListedStep::Fetch(file, missing) => read.takes(&file.file.unwrap()[missing]),
            ListedStep::Give(item) => items.push(Ok(item)),
            ListedStep::Fail(error) => items.push(Err(error)),
            ListedStep::End => return items,
        }
    }
}

/// Where the read is behind these items: the last event, with its merge time.
fn behind(items: &[Result<Item, FilesError>]) -> Option<Behind> {
    let mut last = None;
    for item in items {
        if let Item::Events(events) = item.as_ref().ok()? {
            last = events.events().last().map(|event| Behind {
                event: EventPosition {
                    sequence_number: event.sequence_number(),
                    enqueued_time: event.enqueued_time(),
                },
                merge_time: Some(event.merge_time().unix_milliseconds()),
                has_come_out: true,
            });
        }
    }
    last
}

/// First the whole list. Then: how often it could be cut in two behind an event, without an error in front of the cut.
fn each_cut_gives_the_same(files: &Files, limits: Limits, name: &str) -> usize {
    let listed = files.listed();
    let whole = shown(MemoryRead::from_the_earliest(&listed, limits));
    for part in PARTS {
        let mut read = ListedRead::from_the_earliest(listed.len(), limits);
        let fetched = shown(all_of(&mut read, &listed, part).into_iter());
        assert_eq!(
            fetched, whole,
            "{name}, each file in its turn, in parts of {part}"
        );
    }
    let mut cuts = 0;
    for cut in 1..=listed.len() {
        let (first, later) = listed.split_at_checked(cut).unwrap();
        let first: Vec<_> = MemoryRead::from_the_earliest(first, limits).collect();
        let Some(behind) = behind(&first) else {
            continue;
        };
        let mut read = ListedRead::behind(behind, (0..later.len()).collect(), limits);
        let mut both = shown(first.into_iter());
        both.extend(shown(all_of(&mut read, later, 64).into_iter()));
        assert_eq!(both, whole, "{name}, cut behind file {cut}");
        assert!(!read.holds_a_file());
        let end = read.next(&found(later), |_| String::new());
        assert!(matches!(end, ListedStep::End));
        cuts += 1;
    }
    cuts
}

#[test]
fn each_case_goes_on_behind_each_of_its_files() {
    let mut cuts = 0;
    for case in cases("partition") {
        let files = Files::of_case(&case, &json_of(&case.join("case.json")));
        cuts += each_cut_gives_the_same(&files, Limits::default(), &case.display().to_string());
    }
    assert!(cuts >= 200, "{cuts} cuts");
}

#[test]
fn each_small_list_goes_on_behind_each_of_its_files() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/partition-lists/lists.jsonl");
    let maker = FileMaker::new();
    let limits = Limits {
        max_block_records: MOST_RECORDS,
        ..Limits::default()
    };
    let mut cuts = 0;
    for line in fs::read_to_string(path).unwrap().lines() {
        let list: Value = serde_json::from_str(line).unwrap();
        let made = list["files"].as_array().unwrap().iter();
        let files = Files::with_states(made.map(|file| maker.make(file)));
        cuts += each_cut_gives_the_same(&files, limits, line);
    }
    assert!(cuts >= 200, "{cuts} cuts");
}

/// A checkpoint's event has not come out of this read. The error for the first event behind it names no last event then.
#[test]
fn an_error_names_the_last_event_only_if_the_program_has_had_it_from_this_read() {
    let maker = FileMaker::new();
    let damaged = maker.make(&json!({ "blocks": [[[5, 50, "a"]]], "fault": null }));
    let files = Files::with_states([damaged]);
    for (has_come_out, last) in [(false, None), (true, Some(5))] {
        let behind = Behind {
            event: EventPosition {
                sequence_number: 5,
                enqueued_time: crate::Timestamp::new(50),
            },
            merge_time: None,
            has_come_out,
        };
        let mut read = ListedRead::behind(behind, vec![0], Limits::default());
        let items = all_of(&mut read, &files.listed(), usize::MAX);
        let [Err(FilesError::Read(crate::ReadError::Capture(error)))] = items.as_slice() else {
            panic!("{items:?}");
        };
        assert_eq!(error.last_sequence_number(), last);
    }
}

/// The read says out of which file of the list an item came, also behind a file without events and behind one that isn't new.
#[test]
fn the_file_of_an_item_is_known() {
    let maker = FileMaker::new();
    let files = Files::with_states([
        maker.make(&json!({ "blocks": [[]], "fault": null })),
        maker.make(&json!({ "blocks": [[[6, 60, "known"]]], "fault": null })),
        maker.make(&json!({ "blocks": [[[6, 60, "a"]], [[7, 70, "b"]]], "fault": null })),
        maker.make(&json!({ "blocks": [[[8, 80, "c"]]], "fault": null })),
    ]);
    let behind = Behind {
        event: EventPosition {
            sequence_number: 5,
            enqueued_time: crate::Timestamp::new(50),
        },
        merge_time: Some(50),
        has_come_out: true,
    };
    let list = found(&files.listed());
    let mut read = ListedRead::behind(behind, vec![0, 2, 3], Limits::default());
    let mut from = Vec::new();
    loop {
        match read.next(&list, |_| String::new()) {
            ListedStep::Open(file) => opens(&mut read, &file, usize::MAX),
            ListedStep::Fetch(file, missing) => read.takes(&file.file.unwrap()[missing]),
            ListedStep::Give(_) => from.push(read.file()),
            ListedStep::Fail(error) => panic!("{error:?}"),
            ListedStep::End => break,
        }
    }
    assert_eq!(from, [2, 2, 3].map(Some));
}

/// Both reads of a list say in which file their last event was, whatever comes behind it.
#[test]
fn a_read_of_the_first_list_knows_the_file_of_its_last_event() {
    let maker = FileMaker::new();
    let numbers = |numbers: &[i64]| {
        let events = numbers.iter();
        let events: Vec<_> = events
            .map(|number| json!([number, number * 10, number.to_string()]))
            .collect();
        maker.make(&json!({ "blocks": [events], "fault": null }))
    };
    let files = Files::with_states([numbers(&[]), numbers(&[4, 5]), numbers(&[6]), numbers(&[])]);
    let listed = files.listed();
    let mut read = MemoryRead::from_the_earliest(&listed, Limits::default());
    let mut same = FilesRead::new(&listed, Start::Earliest, Limits::default());
    for expected in [Some(1), Some(2)] {
        assert!(matches!(read.next(), Some(Ok(Item::Events(_)))));
        assert!(matches!(same.next(), Some(Ok(Item::Events(_)))));
        assert_eq!(
            (read.last_event_in(), same.last_event_in()),
            (expected, expected)
        );
    }
    assert!(read.next().is_none() && same.next().is_none());
    assert_eq!(
        (read.last_event_in(), same.last_event_in()),
        (Some(2), Some(2))
    );
}

/// Nothing has come out, and the event of the checkpoint is the last one.
#[test]
fn a_read_that_goes_on_behind_the_last_event_knows_its_file() {
    let maker = FileMaker::new();
    let files = Files::with_states([
        maker.make(&json!({ "blocks": [[[5, 50, "5"]]], "fault": null })),
        maker.make(&json!({ "blocks": [[]], "fault": null })),
    ]);
    let resume = Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 5,
                enqueued_time: crate::Timestamp::new(50),
            },
            offset: "5".to_owned(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    };
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
    let found = read.looks_for_the_checkpoint(&resume);
    assert!(matches!(found, Ok(AtTheCheckpoint::Settled)));
    assert!(read.next().is_none());
    assert_eq!(read.last_event_in(), Some(0));
}
