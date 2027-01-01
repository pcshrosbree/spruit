//! Reads the Capture files of one partition, one after the other, from a start to the end of the list.
//!
//! What a read keeps goes on from file to file: the merge time (MERGE-2), and the reference, against which the first event of
//! the next file with events is compared (ITEM-18, "From blob to blob"). That is the last event given, or before the first
//! one the event after which the read starts. The decoder's limits start anew with each file.

#[cfg(feature = "storage")]
pub(crate) mod behind_the_files;
#[cfg(feature = "storage")]
pub(crate) mod fetched_files;
#[cfg(feature = "storage")]
pub(crate) mod file_source;
pub(crate) mod files_error;
#[cfg(feature = "storage")]
mod join;
#[cfg(feature = "storage")]
pub(crate) mod joined_read;
pub(crate) mod known_events;
pub(crate) mod listed_file;
#[cfg(feature = "storage")]
pub(crate) mod listed_read;
pub(crate) mod memory_read;
#[cfg(feature = "storage")]
pub(crate) mod new_files;
pub(crate) mod resume;
mod search;
mod steps;
mod walk;

use std::iter::FusedIterator;

use crate::capture::batch::Event as StoredEvent;
use crate::capture::limits::Limits;
use crate::capture_file::{BlockEvents, FileEvents};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::judge::Head;
use crate::event::position::EventPosition;
#[cfg(feature = "storage")]
use crate::live::time_start::MetInTheFiles;
use files_error::FilesError;
use listed_file::ListedFile;
use search::{Start, events_of};

/// What a read gives.
#[derive(Debug)]
pub(crate) enum Item {
    /// Events of one block, at least one.
    Events(EventBatch),
    Gap(Gap),
}

/// Events may be missing (ITEM-16).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Gap {
    pub(crate) reason: GapReason,
    /// The last event before the break. `None` if nothing before it is known.
    pub(crate) last_known: Option<EventPosition>,
    /// The first event after the break. `None` if none is known, or if its time cannot be used; the error for it then follows.
    pub(crate) next_found: Option<EventPosition>,
}

/// Which check has failed (ITEM-18).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum GapReason {
    /// `start-unavailable`: the read was to start at a number that is before every event in the files.
    StartUnavailable { requested: i64 },
    /// `files-continuity-unproven`: a number lies between two files that follow each other (decision 0071).
    FilesContinuityUnproven,
    /// `file-unreadable`: the read was to start after the last event, which can be in a file that cannot be read (decision
    /// 0075). Or the event of a checkpoint can be in such a file, and the program has chosen to go past it (decision 0076).
    FileUnreadable,
    /// `files-position-missing`: the files have gone past the event of a checkpoint and do not hold it.
    FilesPositionMissing,
    /// `live-position-missing`: the hub has gone past the event of a checkpoint and does not hold it. Or, at a jump in the hub's numbers, it no
    /// longer holds the event before the jump, or had an event inside it that has not come (decision 0163).
    LivePositionMissing,
    /// `live-continuity-unproven`: there is a jump in the hub's numbers, and the hub gave no answer that says whether it has removed events there
    /// (decision 0163).
    LiveContinuityUnproven,
    /// `known-event-missing`: the stream goes past an event that a source has shown or named, and that hasn't come (decisions 0187 and 0191).
    KnownEventMissing,
    /// `position-unproven`: a source holds an event with the number and time of a checkpoint's and another offset. It is probably the
    /// same one, and the read goes on by it (decision 0098).
    PositionUnproven,
    /// `position-mismatch`: a source holds another event under the number of a checkpoint's, or the files another history of the partition
    /// (decision 0097). The error for it follows.
    PositionMismatch,
    /// `event-unreadable`: the hub holds this event, and its message cannot be read (decision 0113).
    EventUnreadable { event: EventPosition },
}

impl GapReason {
    /// The word of the specification (ITEM-16).
    pub(crate) fn word(self) -> &'static str {
        match self {
            Self::StartUnavailable { .. } => "start-unavailable",
            Self::FilesContinuityUnproven => "files-continuity-unproven",
            Self::FileUnreadable => "file-unreadable",
            Self::FilesPositionMissing => "files-position-missing",
            Self::LivePositionMissing => "live-position-missing",
            Self::LiveContinuityUnproven => "live-continuity-unproven",
            Self::KnownEventMissing => "known-event-missing",
            Self::PositionUnproven => "position-unproven",
            Self::PositionMismatch => "position-mismatch",
            Self::EventUnreadable { .. } => "event-unreadable",
        }
    }
}

/// Goes over the files of a list, in its order. After an error it is at its end.
pub(crate) struct FilesRead<'f> {
    files: &'f [ListedFile<'f>],
    /// The place in the list of the file behind the one that was opened last, or could not be.
    next: usize,
    /// The place in the list of the file with the last event that came out, or with the checkpoint's, as long as none has.
    #[cfg(feature = "storage")]
    last_event_in: Option<usize>,
    /// What the search has met, at a start at a time.
    #[cfg(feature = "storage")]
    met: MetInTheFiles,
    /// Until the read has begun.
    start: Option<Start>,
    open: Option<OpenFile<'f>>,
    limits: Limits,
    read: ReadState,
    /// The number of a file's first event, if the numbers begin again there. The error for it is ready then.
    begins_again: Option<i64>,
    /// The gap item for a probable match. It names the first event that comes out, and so waits until that is ready, or none is.
    unproven: Option<Gap>,
    ready: Ready,
    ended: bool,
}

struct OpenFile<'f> {
    events: FileEvents<'f>,
    /// Whether an event of it has been found. The first one is compared with the last event of an earlier file.
    begun: bool,
}

/// What has been read and not given yet. It comes out in the order of the fields.
#[derive(Default)]
struct Ready {
    gap: Option<Gap>,
    events: Option<EventBatch>,
    error: Option<FilesError>,
}

impl<'f> FilesRead<'f> {
    /// The files are in the order of their windows.
    pub(crate) fn new(files: &'f [ListedFile<'f>], start: Start, limits: Limits) -> Self {
        Self {
            files,
            next: 0,
            #[cfg(feature = "storage")]
            last_event_in: None,
            #[cfg(feature = "storage")]
            met: MetInTheFiles::default(),
            start: Some(start),
            open: None,
            limits,
            read: ReadState::default(),
            begins_again: None,
            unproven: None,
            ready: Ready::default(),
            ended: false,
        }
    }

    #[cfg(feature = "storage")]
    fn file_count(&self) -> usize {
        self.files.len()
    }

    /// See the field.
    #[cfg(feature = "storage")]
    fn last_event_in(&self) -> Option<usize> {
        self.last_event_in
    }

    /// See the field. To be taken once the first item has come, or none has.
    #[cfg(feature = "storage")]
    fn take_what_it_has_met(&mut self) -> MetInTheFiles {
        std::mem::take(&mut self.met)
    }

    /// Reads up to the next block with events, in this file or in a later one. Nothing is ready at the end of the list.
    fn read_on(&mut self) -> Result<Ready, FilesError> {
        if let Some(start) = self.start.take() {
            let ready = self.begin(start)?;
            if !ready.is_empty() {
                return Ok(ready);
            }
        }
        loop {
            let Some(file) = &mut self.open else {
                let Some(next) = self.files.get(self.next) else {
                    return Ok(Ready::default());
                };
                self.next = self.next.saturating_add(1);
                self.open = Some(OpenFile {
                    events: events_of(next, self.limits)?,
                    begun: false,
                });
                continue;
            };
            // Each block has memory of its own, since the program can keep it.
            let mut stored = EventBatch::new();
            if !file.events.read_stored(&mut stored)? {
                self.open = None;
                continue;
            }
            let mut gap_before = None;
            if !file.begun
                && let Some(first) = stored.stored().events().next()
            {
                file.begun = true;
                let last = self.read.last();
                gap_before = gap(last, Head::of(first));
                self.begins_again = new_beginning(last, first);
            }
            return match FileEvents::resolve(stored, 0, &mut self.read) {
                Ok(Some(block)) => Ok(Ready::block(gap_before, block, &file.events, &self.read)),
                // The block has no events.
                Ok(None) => continue,
                // The stored events show the gap already, so it comes out before the lack of memory (decision 0130, point 16).
                Err(error) => Ok(Ready {
                    gap: gap_before,
                    ..Ready::error(error.into())
                }),
            };
        }
    }

    /// Says what the program needs to go on (ITEM-22): the file, the last event it has had and, if the file cannot be used,
    /// where a new read can start: behind it, or at its own first event if the numbers begin again there.
    fn described(&mut self, error: FilesError) -> FilesError {
        let last = self.read.last_sequence_number();
        let useless = error.makes_the_file_useless();
        let new_start = if useless {
            self.begins_again.or_else(|| self.new_start())
        } else {
            None
        };
        // The file at fault is the one that was opened last.
        let file = self.next.checked_sub(1).and_then(|at| self.files.get(at));
        let name = file.map_or("", |file| file.name);
        error.described(name, last, new_start)
    }

    /// The number of the first event behind the failed file, if a new read can start there. The search passes over files
    /// without events, and gives up at the first thing that goes wrong. The read is over, so its state can judge that event: a
    /// number that is not greater than that of the last event given is refused. If its block can be
    /// decoded, a fault in an event behind it does not count.
    fn new_start(&mut self) -> Option<i64> {
        self.read.forget_what_was_not_given();
        for file in self.files.get(self.next..)? {
            let mut events = events_of(file, self.limits).ok()?;
            if let Some(block) = events.read_block(&mut self.read).ok()? {
                return Some(block.events.events().next()?.sequence_number());
            }
        }
        None
    }
}

/// The gap between the last event of an earlier file and the first one of a later file, if a number lies between them. If the
/// later number is not greater, there is an error instead.
fn gap(last: Option<EventPosition>, first: Head<'_>) -> Option<Gap> {
    let last_known = last?;
    // There is no number after the greatest, and so none that could be missing.
    let next = last_known.sequence_number.checked_add(1)?;
    (first.sequence_number > next).then_some(Gap {
        reason: GapReason::FilesContinuityUnproven,
        last_known: Some(last_known),
        next_found: first.position(),
    })
}

/// The number of the later file's first event, if the numbers seem to begin again there (ITEM-22): it is not greater than that of the
/// event before it, but the event is later, by any time.
fn new_beginning(last: Option<EventPosition>, first: StoredEvent<'_>) -> Option<i64> {
    let last = last?;
    let first = EventPosition::of(first).ok()?;
    let begins_again =
        first.sequence_number <= last.sequence_number && first.enqueued_time > last.enqueued_time;
    begins_again.then_some(first.sequence_number)
}

impl Iterator for FilesRead<'_> {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.ended {
            return None;
        }
        if self.ready.is_empty() {
            self.ready = self.read_on().unwrap_or_else(Ready::error);
        }
        if let Some(unproven) = self.unproven.take() {
            let next_found = self.ready.first_event();
            return Some(Ok(Item::Gap(Gap {
                next_found,
                ..unproven
            })));
        }
        if let Some(gap) = self.ready.gap.take() {
            return Some(Ok(Item::Gap(gap)));
        }
        if let Some(events) = self.ready.events.take() {
            // What is ready is of the file that was opened last.
            #[cfg(feature = "storage")]
            {
                self.last_event_in = self.next.checked_sub(1);
            }
            return Some(Ok(Item::Events(events)));
        }
        self.ended = true;
        // Only now, so that the search behind the file does not hold up the events before the fault.
        let error = self.ready.error.take()?;
        // It can hold a large buffer, which the search does not need.
        self.open = None;
        Some(Err(self.described(error)))
    }
}

impl FusedIterator for FilesRead<'_> {}

impl Ready {
    /// What a block of an open file gives.
    fn block(
        gap: Option<Gap>,
        block: BlockEvents,
        file: &FileEvents<'_>,
        read: &ReadState,
    ) -> Self {
        let BlockEvents { events, fault } = block;
        let last = read.last_sequence_number();
        Self {
            gap,
            events: (!events.is_empty()).then_some(events),
            error: fault.map(|fault| file.unusable(&fault, last).into()),
        }
    }

    fn error(error: FilesError) -> Self {
        Self {
            error: Some(error),
            ..Self::default()
        }
    }

    /// The first event that comes out of it.
    fn first_event(&self) -> Option<EventPosition> {
        let first = self.events.as_ref()?.events().next()?;
        Some(EventPosition {
            sequence_number: first.sequence_number(),
            enqueued_time: first.enqueued_time(),
        })
    }

    fn is_empty(&self) -> bool {
        self.gap.is_none() && self.events.is_none() && self.error.is_none()
    }
}

#[cfg(test)]
#[allow(
    clippy::expect_used,
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
pub(crate) mod tests;
