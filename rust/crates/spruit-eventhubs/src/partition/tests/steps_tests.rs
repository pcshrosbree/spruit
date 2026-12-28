//! The machine for a partition's files, driven without any bytes: a test gives it the events and the faults of a list by hand.

use std::collections::VecDeque;
use std::fs;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::Path;

use serde_json::{Value, json};

use super::made_files::unless_null;
use super::reason_of;
use crate::Timestamp;
use crate::event::error::{EventError, EventFault};
use crate::event::judge::Head;
use crate::event::position::EventPosition;
use crate::partition::steps::{
    Cause, Failure, FailureKind, FilesStep, FilesSteps, Given, NewStart,
};
use crate::partition::{Gap, GapReason};

/// The events of a block of a small list, as the machine sees them.
fn heads(block: &Value) -> impl Iterator<Item = Head<'_>> {
    block.as_array().unwrap().iter().map(|event| Head {
        sequence_number: event[0].as_i64().unwrap(),
        enqueued_time: unless_null(event, 1).map(|time| Timestamp::new(time.as_i64().unwrap())),
        offset: unless_null(event, 2).map_or("", |offset| offset.as_str().unwrap()),
    })
}

fn kind_of(fault: &str) -> FailureKind {
    match fault {
        "bad-sync-marker" => FailureKind::Damaged,
        "limit-exceeded" => FailureKind::SomebodyHasToAct,
        "unsupported-codec" => FailureKind::Refused,
        "file-gone" | "file-changed" => FailureKind::ChangedOrGone,
        "file-in-archive-tier" => FailureKind::InArchiveTier,
        other => panic!("{other}"),
    }
}

/// Does what the machine says, and writes down what comes out, in the words of the lists.
struct Driver<'l> {
    files: &'l Value,
    file: usize,
    /// The place of the block that was read last, and the next one.
    block: Option<usize>,
    items: Vec<Value>,
    last: Option<i64>,
}

impl<'l> Driver<'l> {
    fn of(files: &'l Value) -> Self {
        Self {
            files,
            file: 0,
            block: None,
            items: Vec::new(),
            last: None,
        }
    }

    fn drives(&mut self, steps: &mut FilesSteps<String>) -> Value {
        loop {
            match steps.step() {
                FilesStep::OpenFile(file) => {
                    (self.file, self.block) = (file, None);
                    let made = &self.files[file];
                    let has_no_block = made["blocks"].as_array().unwrap().is_empty();
                    match unless_null(made, "fault").filter(|_| has_no_block) {
                        // A mark or a limit is met only at the next block.
                        Some(fault) if !is_met_in_a_block(fault) => self.fails(steps, fault),
                        _ => steps.opened(),
                    }
                }
                FilesStep::NextBlock => {
                    let next = self.block.map_or(0, |block| block + 1);
                    let made = &self.files[self.file];
                    if let Some(block) = made["blocks"].get(next) {
                        self.block = Some(next);
                        steps.block(heads(block));
                    } else if let Some(fault) = unless_null(made, "fault") {
                        self.fails(steps, fault);
                    } else {
                        steps.file_is_over();
                    }
                }
                FilesStep::Give(given) => {
                    self.gets(given);
                    steps.goes_on();
                }
                FilesStep::End => return json!({ "error": null }),
                FilesStep::Failed => return self.end_of(&steps.take_failure().unwrap()),
            }
        }
    }

    fn fails(&self, steps: &mut FilesSteps<String>, fault: &Value) {
        let fault = fault.as_str().unwrap();
        steps.file_fails(kind_of(fault), fault.to_owned());
    }

    fn gets(&mut self, given: Given) {
        match given {
            Given::Gap(gap) => {
                let bound = |at: Option<EventPosition>| {
                    at.map(|at| (at.sequence_number, at.enqueued_time.unix_milliseconds()))
                };
                let (reason, requested) = reason_of(&gap);
                self.items.push(json!({
                    "gap": reason,
                    "last_known": bound(gap.last_known),
                    "next_found": bound(gap.next_found),
                    "requested": requested,
                }));
            }
            Given::Events(span) => {
                let block = &self.files[self.file]["blocks"][self.block.unwrap()];
                assert!(span.first < span.end, "at least one event");
                let mut merge_time = span.merge_time_before;
                for event in heads(block).take(span.end).skip(span.first) {
                    let time = event.enqueued_time.unwrap().unix_milliseconds();
                    merge_time = merge_time.max(Some(time));
                    let number = event.sequence_number;
                    self.items
                        .push(json!({ "event": [number, time, merge_time] }));
                    self.last = Some(number);
                }
            }
        }
    }

    /// As the driver of a program has to do it: a number behind the file counts only if it is greater than the last one that came out.
    fn end_of(&self, failure: &Failure<String>) -> Value {
        let (error, event) = match &failure.cause {
            Cause::File(_, error) => (error.as_str(), None),
            Cause::Event(error) => {
                let name = match error.fault {
                    EventFault::SequenceNumberNotRising => "sequence-number-not-rising",
                    EventFault::EnqueuedTimeUnusable => "enqueued-time-unusable",
                    EventFault::OffsetUnusable => "offset-unusable",
                };
                (name, Some(error.sequence_number))
            }
        };
        let new_start = failure.new_start.and_then(|new_start| match new_start {
            NewStart::Behind(number) => {
                (self.last.is_none_or(|last| number > last)).then_some(number)
            }
            NewStart::BeginsAgain(number) => Some(number),
        });
        json!({
            "error": error,
            "last_given": self.last,
            "file": failure.file,
            "event": event,
            "new_start": new_start,
        })
    }
}

fn is_met_in_a_block(fault: &Value) -> bool {
    matches!(
        fault.as_str().unwrap(),
        "bad-sync-marker" | "limit-exceeded"
    )
}

#[test]
fn every_small_list_from_the_earliest_event_gives_its_stream() {
    let path =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/partition-lists/lists.jsonl");
    let mut found = 0;
    for line in fs::read_to_string(path).unwrap().lines() {
        let list: Value = serde_json::from_str(line).unwrap();
        if list["start"].get("earliest").is_none() {
            continue;
        }
        found += 1;
        let files = &list["files"];
        let mut driver = Driver::of(files);
        let mut steps = FilesSteps::from_the_earliest(files.as_array().unwrap().len());
        let end = driver.drives(&mut steps);
        assert_eq!(
            (&Value::Array(driver.items), &end),
            (&list["items"], &list["end"]),
            "{line}"
        );
    }
    assert!(found >= 200, "{found}");
}

/// Whoever drives the machine has a fault then. A debug build stops, and in any other nothing changes.
#[test]
fn what_it_has_not_asked_for_changes_nothing() {
    let head = Head {
        sequence_number: 1,
        enqueued_time: Some(Timestamp::new(10)),
        offset: "a",
    };
    let asks_for_a_file = FilesSteps::<()>::from_the_earliest(1);
    let mut asks_for_a_block = asks_for_a_file.clone();
    asks_for_a_block.opened();
    let mut gives = asks_for_a_block.clone();
    gives.block([head]);
    let ended = FilesSteps::from_the_earliest(0);
    let mut failed = asks_for_a_file.clone();
    failed.file_fails(FailureKind::RequestFailed, ());

    type Tells = fn(&mut FilesSteps<()>, Head<'_>);
    let opened: Tells = |steps, _| steps.opened();
    let block: Tells = |steps, head| steps.block([head]);
    let is_over: Tells = |steps, _| steps.file_is_over();
    let fails: Tells = |steps, _| steps.file_fails(FailureKind::Damaged, ());
    let goes_on: Tells = |steps, _| steps.goes_on();
    let all = [opened, block, is_over, fails, goes_on];
    for (steps, wrong) in [
        (asks_for_a_file, &[block, is_over, goes_on][..]),
        (asks_for_a_block, &[opened, goes_on]),
        (gives, &[opened, block, is_over, fails]),
        (ended, &all),
        (failed, &all),
    ] {
        for (place, tells) in wrong.iter().enumerate() {
            let mut told = steps.clone();
            let outcome = catch_unwind(AssertUnwindSafe(|| tells(&mut told, head)));
            let name = format!("{:?}, {place}", steps.step());
            assert_eq!(outcome.is_err(), cfg!(debug_assertions), "{name}");
            assert_eq!(format!("{told:?}"), format!("{steps:?}"), "{name}");
        }
    }
}

/// While a new start is looked for, the error is there already. Nobody gets it before that is over, or it would lack the new start.
#[test]
fn the_error_can_be_taken_only_at_the_end_and_once() {
    let mut steps = FilesSteps::from_the_earliest(2);
    steps.file_fails(FailureKind::Damaged, "bad");
    assert_eq!(steps.step(), FilesStep::OpenFile(1));
    assert_eq!(steps.take_failure(), None);
    steps.opened();
    steps.file_is_over();
    let failure = Failure {
        file: 0,
        cause: Cause::File(FailureKind::Damaged, "bad"),
        new_start: None,
    };
    assert_eq!(steps.take_failure(), Some(failure));
    assert_eq!(steps.take_failure(), None);
}

/// An event of the walk: its number, whether it is later than the one before, and which of its two other fields cannot be used.
type Made = (i64, Option<i64>, &'static str);

/// Blocks that meet each border: no event, numbers that are equal, one apart and further apart, the greatest one, an earlier and a later time, and
/// a field that cannot be used, first in the block and behind a good event.
const BLOCKS: [&[Made]; 13] = [
    &[],
    &[(1, Some(10), "a")],
    &[(2, Some(20), "b")],
    &[(2, Some(5), "b")],
    &[(4, Some(20), "c")],
    &[(i64::MAX, Some(30), "d")],
    &[(3, None, "e")],
    &[(3, Some(20), "")],
    &[(1, None, "")],
    &[(1, Some(10), "a"), (2, Some(20), "b")],
    &[(2, Some(20), "b"), (2, Some(20), "b")],
    &[(3, Some(20), "f"), (4, None, "g")],
    &[(3, Some(20), "f"), (5, Some(15), "h")],
];

const KINDS: [FailureKind; 7] = [
    FailureKind::ChangedOrGone,
    FailureKind::Refused,
    FailureKind::SomebodyHasToAct,
    FailureKind::RequestFailed,
    FailureKind::Damaged,
    FailureKind::InArchiveTier,
    FailureKind::CannotGoOn,
];

/// What the walk knows of the way that it has gone, worked out without the machine.
#[derive(Clone, Default)]
struct Way {
    file: usize,
    /// The file that is asked for next, if one is.
    next: usize,
    blocks: usize,
    /// So many can a file have.
    most_blocks: usize,
    /// Whether the open file has had an event.
    has_begun: bool,
    /// Whether the file was gone over to its end, or has failed.
    is_over: bool,
    /// The last event that came out.
    last: Option<(i64, i64)>,
    merge_time: Option<i64>,
    block: &'static [Made],
    /// What has to come next, in this order.
    due: VecDeque<Due>,
    /// The read has failed, and only a new start can still be found.
    failed: Option<Failed>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum Due {
    Gap(Gap),
    /// So many events of the block, from its first one on.
    Events(usize),
    Fails(Failed),
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct Failed {
    file: usize,
    cause: Cause<()>,
    looks_behind: bool,
    new_start: Option<NewStart>,
}

impl Way {
    /// What a block brings, by ITEM-18 and ITEM-22 and by CAP-3.
    fn meets(&mut self, block: &'static [Made]) {
        self.block = block;
        let Some(first) = block.first() else {
            return;
        };
        let is_usable = |event: &Made| event.1.is_some() && !event.2.is_empty();
        let position = |number, time| EventPosition {
            sequence_number: number,
            enqueued_time: Timestamp::new(time),
        };
        let mut begins_again = None;
        if let Some((number, time)) = self.last.filter(|_| !self.has_begun) {
            if number < i64::MAX && first.0 > number + 1 {
                self.due.push_back(Due::Gap(Gap {
                    reason: GapReason::FilesContinuityUnproven,
                    last_known: Some(position(number, time)),
                    next_found: first.1.map(|time| position(first.0, time)),
                }));
            }
            if first.0 <= number && is_usable(first) && first.1 > Some(time) {
                begins_again = Some(NewStart::BeginsAgain(first.0));
            }
        }
        self.has_begun = true;
        let mut last = self.last;
        let good = block.iter().take_while(|event| {
            let is_good = last.is_none_or(|(number, _)| event.0 > number) && is_usable(event);
            if is_good {
                last = Some((event.0, event.1.unwrap()));
            }
            is_good
        });
        let good = good.count();
        if good > 0 {
            self.due.push_back(Due::Events(good));
        }
        if let Some(bad) = block.get(good) {
            // The first of its faults counts, in this order.
            let (fault, time) = if last.is_some_and(|(number, _)| bad.0 <= number) {
                (EventFault::SequenceNumberNotRising, None)
            } else if bad.1.is_none() {
                (EventFault::EnqueuedTimeUnusable, None)
            } else {
                (EventFault::OffsetUnusable, bad.1)
            };
            self.due.push_back(Due::Fails(Failed {
                file: self.file,
                cause: Cause::Event(EventError {
                    fault,
                    place: good,
                    sequence_number: bad.0,
                    enqueued_time: time.map(Timestamp::new),
                }),
                looks_behind: begins_again.is_none(),
                new_start: begins_again,
            }));
        }
        self.last = last;
    }

    /// If nothing is due before the error, the read has failed.
    fn fails_if_due(&mut self) {
        if let Some(Due::Fails(failed)) = self.due.front() {
            self.failed = Some(failed.clone());
            // Nothing of this file is read any more.
            self.is_over = true;
            self.due.clear();
        }
    }

    /// Whether another file or block can still change what comes out.
    fn needs_more(&self) -> bool {
        self.failed
            .as_ref()
            .is_none_or(|failed| failed.looks_behind)
    }

    fn opens(&mut self, file: usize) {
        (self.file, self.next) = (file, file + 1);
        (self.blocks, self.has_begun, self.is_over) = (0, false, false);
    }

    /// Whether everything in the list has been seen.
    fn has_seen_all(&self, files: usize) -> bool {
        self.next == files && (files == 0 || self.is_over)
    }
}

/// Answers what the machine asks in every way, and holds each step against the way so far. Counts the ends.
fn walks(steps: &FilesSteps<()>, way: &Way, files: usize, ends: &mut usize) {
    match steps.step() {
        FilesStep::OpenFile(file) => {
            assert!(way.due.is_empty(), "nothing waits while it asks");
            assert!(file == way.next && file < files);
            assert!(way.needs_more(), "no file is opened that cannot help");
            let mut opened = (steps.clone(), way.clone());
            opened.0.opened();
            opened.1.opens(file);
            assert_eq!(opened.0.step(), FilesStep::NextBlock);
            walks(&opened.0, &opened.1, files, ends);
            fails_in_every_way(steps, way, file, files, ends);
        }
        FilesStep::NextBlock => {
            assert!(way.due.is_empty(), "nothing waits while it asks");
            assert!(way.needs_more(), "no block is read that cannot help");
            if way.blocks < way.most_blocks {
                for block in BLOCKS {
                    let (steps, way) = after_a_block(steps, way, block);
                    walks(&steps, &way, files, ends);
                }
            }
            let mut over = (steps.clone(), way.clone());
            over.0.file_is_over();
            over.1.is_over = true;
            let next = if way.file + 1 < files {
                FilesStep::OpenFile(way.file + 1)
            } else if way.failed.is_some() {
                FilesStep::Failed
            } else {
                FilesStep::End
            };
            assert_eq!(over.0.step(), next);
            walks(&over.0, &over.1, files, ends);
            fails_in_every_way(steps, way, way.file, files, ends);
        }
        FilesStep::Give(given) => {
            let mut way = way.clone();
            is_due(given, &mut way);
            let mut steps = steps.clone();
            steps.goes_on();
            way.fails_if_due();
            walks(&steps, &way, files, ends);
        }
        FilesStep::End => {
            assert!(way.due.is_empty() && way.failed.is_none());
            assert!(way.has_seen_all(files), "it ends too early");
            *ends += 1;
        }
        FilesStep::Failed => {
            let failure = steps.clone().take_failure().unwrap();
            let failed = way.failed.as_ref().expect("an error was due");
            assert!(
                !failed.looks_behind || way.has_seen_all(files),
                "it looks on"
            );
            assert_eq!(
                (failure.file, &failure.cause, failure.new_start),
                (failed.file, &failed.cause, failed.new_start)
            );
            *ends += 1;
        }
    }
}

/// The machine and the way once this block has been read.
fn after_a_block(
    steps: &FilesSteps<()>,
    way: &Way,
    block: &'static [Made],
) -> (FilesSteps<()>, Way) {
    let (mut steps, mut way) = (steps.clone(), way.clone());
    way.blocks += 1;
    steps.block(block.iter().map(|event| Head {
        sequence_number: event.0,
        enqueued_time: event.1.map(Timestamp::new),
        offset: event.2,
    }));
    if let Some(failed) = &mut way.failed {
        if let Some(first) = block.first() {
            let is_usable = first.1.is_some() && !first.2.is_empty();
            failed.new_start = is_usable.then_some(NewStart::Behind(first.0));
            failed.looks_behind = false;
        }
    } else {
        way.meets(block);
        way.fails_if_due();
    }
    if way.due.is_empty() && way.needs_more() && !way.is_over {
        assert_eq!(steps.step(), FilesStep::NextBlock);
    }
    (steps, way)
}

/// A file fails while it is asked for, or for its next block.
fn fails_in_every_way(
    steps: &FilesSteps<()>,
    way: &Way,
    file: usize,
    files: usize,
    ends: &mut usize,
) {
    for kind in KINDS {
        let (mut steps, mut way) = (steps.clone(), way.clone());
        steps.file_fails(kind, ());
        way.next = file + 1;
        way.is_over = true;
        if let Some(failed) = &mut way.failed {
            failed.looks_behind = false;
            assert_eq!(steps.step(), FilesStep::Failed, "the search gives up");
        } else {
            let looks_behind = matches!(
                kind,
                FailureKind::ChangedOrGone | FailureKind::Refused | FailureKind::Damaged
            );
            way.failed = Some(Failed {
                file,
                cause: Cause::File(kind, ()),
                looks_behind,
                new_start: None,
            });
            let next = if looks_behind && file + 1 < files {
                FilesStep::OpenFile(file + 1)
            } else {
                FilesStep::Failed
            };
            assert_eq!(steps.step(), next, "{kind:?}");
        }
        walks(&steps, &way, files, ends);
    }
}

/// What is given is what comes next.
fn is_due(given: Given, way: &mut Way) {
    let due = way.due.pop_front().unwrap();
    match (given, due) {
        (Given::Gap(gap), Due::Gap(due)) => assert_eq!(gap, due),
        (Given::Events(span), Due::Events(count)) => {
            assert_eq!((span.first, span.end), (0, count));
            assert_eq!(span.merge_time_before, way.merge_time);
            let times = way.block[..count].iter().map(|event| event.1);
            way.merge_time = times.fold(way.merge_time, Option::max);
        }
        (given, due) => panic!("{given:?} came, and {due:?} was due"),
    }
}

/// Lists of up to two files with up to two blocks each, and of three files with one. Every block of [`BLOCKS`] and every kind of failure stands at every place.
#[test]
fn every_way_through_small_lists_gives_what_is_due() {
    for (files, most_blocks, least) in [(0, 0, 1), (1, 2, 400), (2, 2, 10_000), (3, 1, 10_000)] {
        let mut ends = 0;
        let steps = FilesSteps::from_the_earliest(files);
        let way = Way {
            most_blocks,
            ..Way::default()
        };
        walks(&steps, &way, files, &mut ends);
        assert!(ends >= least, "{files} files: {ends}");
    }
}
