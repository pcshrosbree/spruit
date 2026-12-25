//! Reads the Capture files of one partition, one after the other, from the earliest event to the end of the list.
//!
//! What a read keeps goes on from file to file: the merge time (MERGE-2), and the last event, against which the first one of
//! the next file with events is compared (ITEM-18, "From blob to blob"). The decoder's limits start anew with each file.

use std::iter::FusedIterator;

use crate::capture::limits::Limits;
use crate::capture_file::{BlockEvents, FileEvents};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::position::EventPosition;
use crate::{CaptureErrorKind, CaptureFile, ReadError};

/// A file as the listing of a partition gives it, with its bytes.
#[derive(Clone, Copy)]
pub(crate) struct ListedFile<'f> {
    /// The blob's name, cleared of secrets.
    pub(crate) name: &'f str,
    pub(crate) bytes: &'f [u8],
}

/// What a read gives.
#[derive(Debug)]
pub(crate) enum Item {
    /// Events of one block, at least one.
    Events(EventBatch),
    Gap(Gap),
}

/// Events may be missing between two files that follow each other: `archive-continuity-unproven` (decision 0071).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Gap {
    /// The last event of the earlier file.
    pub(crate) last_known: EventPosition,
    /// The first event of the later file. `None` if its time cannot be used; the error for it then follows.
    pub(crate) next_found: Option<EventPosition>,
}

/// Goes over the files of a list, in its order. After an error it is at its end.
pub(crate) struct FilesRead<'f> {
    /// The files after the open one.
    rest: &'f [ListedFile<'f>],
    open: Option<OpenFile<'f>>,
    /// The file that was opened last, or could not be.
    name: &'f str,
    limits: Limits,
    read: ReadState,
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
    error: Option<ReadError>,
}

impl<'f> FilesRead<'f> {
    /// From the earliest event in the files, which are in the order of their windows.
    pub(crate) fn new(files: &'f [ListedFile<'f>], limits: Limits) -> Self {
        Self {
            rest: files,
            open: None,
            name: "",
            limits,
            read: ReadState::default(),
            ready: Ready::default(),
            ended: false,
        }
    }

    /// Reads up to the next block with events, in this file or in a later one. Nothing is ready at the end of the list.
    fn read_on(&mut self) -> Result<Ready, ReadError> {
        loop {
            let Some(file) = &mut self.open else {
                let Some((next, rest)) = self.rest.split_first() else {
                    return Ok(Ready::default());
                };
                (self.rest, self.name) = (rest, next.name);
                self.open = Some(OpenFile {
                    events: CaptureFile::open_with(next.bytes, self.limits)?.events(),
                    begun: false,
                });
                continue;
            };
            let last = self.read.last();
            let Some(block) = file.events.read_block(&mut self.read)? else {
                self.open = None;
                continue;
            };
            let gap = if file.begun { None } else { gap(last, &block) };
            file.begun = true;
            let BlockEvents { events, fault } = block;
            return Ok(Ready {
                gap,
                events: (!events.is_empty()).then_some(events),
                error: fault.map(|fault| file.events.unusable(&fault, &self.read)),
            });
        }
    }

    /// Says what the program needs to go on (ITEM-22): the file, the last event it has had and, if the file cannot be used,
    /// where a new read can start behind it.
    fn described(&mut self, error: ReadError) -> ReadError {
        let ReadError::Capture(error) = error else {
            return error;
        };
        let last = self.read.last_sequence_number();
        // A limit says nothing against the file. Somebody has to act, and the file is not to be left out.
        let unusable = error.kind() != CaptureErrorKind::LimitExceeded;
        let new_start = if unusable { self.new_start() } else { None };
        ReadError::Capture(
            error
                .in_file(self.name)
                .after(last)
                .with_new_start(new_start),
        )
    }

    /// The number of the first event behind the failed file, if a new read can start there. The search passes over files
    /// without events, and gives up at the first thing that goes wrong. The read is over, so its state can judge that event: a
    /// number that is not greater than the last one is refused. If its block can be
    /// decoded, a fault in an event behind it does not count.
    fn new_start(&mut self) -> Option<i64> {
        for file in self.rest {
            let mut events = CaptureFile::open_with(file.bytes, self.limits)
                .ok()?
                .events();
            if let Some(block) = events.read_block(&mut self.read).ok()? {
                return Some(block.events.events().next()?.sequence_number());
            }
        }
        None
    }
}

/// The gap between the last event of an earlier file and a later file's first block with events, if a number lies between
/// them. If the later number is not greater, there is an error instead.
fn gap(last: Option<EventPosition>, block: &BlockEvents) -> Option<Gap> {
    let last_known = last?;
    let (first, next_found) = block.first()?;
    // There is no number after the greatest, and so none that could be missing.
    let next = last_known.sequence_number.checked_add(1)?;
    (first > next).then_some(Gap {
        last_known,
        next_found,
    })
}

impl Iterator for FilesRead<'_> {
    type Item = Result<Item, ReadError>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.ended {
            return None;
        }
        if self.ready.is_empty() {
            self.ready = self.read_on().unwrap_or_else(Ready::error);
        }
        if let Some(gap) = self.ready.gap.take() {
            return Some(Ok(Item::Gap(gap)));
        }
        if let Some(events) = self.ready.events.take() {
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
    fn error(error: ReadError) -> Self {
        Self {
            error: Some(error),
            ..Self::default()
        }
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
mod tests;
