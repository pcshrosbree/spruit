//! Reads the Capture files of one partition, one after the other, from a start to the end of the list.
//!
//! What a read keeps goes on from file to file: the merge time (MERGE-2), and the reference, against which the first event of
//! the next file with events is compared (ITEM-18, "From blob to blob"). That is the last event given, or before the first
//! one the event after which the read starts. The decoder's limits start anew with each file.

mod begun;
#[cfg(feature = "storage")]
pub(crate) mod behind_the_files;
mod by_steps;
#[cfg(feature = "storage")]
pub(crate) mod checkpoint;
#[cfg(feature = "storage")]
pub(crate) mod fetched_files;
#[cfg(feature = "storage")]
mod fetched_search;
#[cfg(feature = "storage")]
pub(crate) mod file_source;
pub(crate) mod files_error;
pub(crate) mod first_checkpoint;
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
mod open_file;
pub(crate) mod resume;
mod search;
#[cfg(feature = "storage")]
pub(crate) mod shared_time;
mod sought;
mod steps;
#[cfg(feature = "storage")]
pub(crate) mod stored_files;
mod walk;
#[cfg(feature = "storage")]
mod way_back;
#[cfg(feature = "storage")]
pub(crate) mod which_error;

use std::iter::FusedIterator;

use crate::ReadError;
use crate::capture::limits::Limits;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use begun::Begun;
use files_error::FilesError;
use first_checkpoint::FirstCheckpoint;
use listed_file::ListedFile;
use memory_read::MemoryRead;
pub(crate) use search::Start;
use sought::Sought;

/// What a read gives.
#[derive(Debug)]
pub(crate) enum Item {
    /// Events of one block, at least one.
    Events(EventBatch),
    Gap(Gap),
}

impl Item {
    /// `None` if it has none.
    pub(crate) fn events(&self) -> Option<&EventBatch> {
        match self {
            Self::Events(events) => Some(events),
            Self::Gap(_) => None,
        }
    }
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

/// Goes over the files of a list, in its order, from a start that has to be looked for. After an error it is at its end.
pub(crate) struct FilesRead<'f> {
    files: &'f [ListedFile<'f>],
    sought: Sought,
    /// Until the read has begun.
    start: Option<Start>,
    limits: Limits,
    /// What comes from the start on.
    onwards: MemoryRead<'f>,
    /// A test sets it, since it cannot use up the memory: there is none for the event with this number.
    #[cfg(test)]
    no_memory_for: Option<i64>,
}

impl<'f> FilesRead<'f> {
    /// The files are in the order of their windows.
    pub(crate) fn new(files: &'f [ListedFile<'f>], start: Start, limits: Limits) -> Self {
        let mut sought = Sought::among(files.len());
        // clone: the search takes what it looks for, and the checkpoint keeps the start as it was given.
        sought.first_checkpoint = FirstCheckpoint::of(start.clone());
        Self {
            files,
            sought,
            start: Some(start),
            limits,
            onwards: MemoryRead::from_the_earliest(files, limits),
            #[cfg(test)]
            no_memory_for: None,
        }
    }

    /// See [`Sought`].
    #[cfg(feature = "storage")]
    fn last_event_in(&self) -> Option<usize> {
        self.sought.last_event_in
    }

    /// The step in front of the first item: the checkpoint that stands there (ITEM-19, decision 0197). At a start at the newest event, this looks for the end of the files. At
    /// every other one, it does nothing. Without this step, the first request for an item does the same.
    ///
    /// # Errors
    ///
    /// The search for the end has failed. The read is over, and its next item is `None`.
    pub(crate) fn finds_the_first_checkpoint(&mut self) -> Result<Option<&Start>, FilesError> {
        if self.sought.first_checkpoint.is_unknown() {
            self.begins();
        }
        // Then the search has failed, and its error is all that comes.
        if self.sought.first_checkpoint.is_unknown()
            && let Some(Err(error)) = self.next()
        {
            return Err(error);
        }
        Ok(self.first_checkpoint())
    }

    /// The same as it is now. Once the first event has come out, it is the one right in front of that. `None` if there is none, or none yet.
    pub(crate) fn first_checkpoint(&self) -> Option<&Start> {
        self.sought.first_checkpoint.start()
    }

    /// As if there were none for the copy of an offset that the first checkpoint needs.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for_the_first_checkpoint(&mut self) {
        self.sought.first_checkpoint.lacks_memory = true;
    }

    /// Looks for the start, if that hasn't been done.
    fn begins(&mut self) {
        if let Some(start) = self.start.take() {
            let begun = self.begin(start).unwrap_or_else(Begun::failed);
            self.goes_on_from(begun);
        }
    }

    /// A search is over, and the next item is what comes from there on.
    fn goes_on_from(&mut self, begun: Begun<'f>) {
        self.onwards = self.from(begun);
    }

    fn from(&self, begun: Begun<'f>) -> MemoryRead<'f> {
        let read = MemoryRead::begun(self.files, self.limits, &self.sought, begun);
        #[cfg(test)]
        let read = read.without_memory_for(self.no_memory_for);
        read
    }
}

impl Iterator for FilesRead<'_> {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        self.begins();
        let item = self.onwards.next();
        if let Some(Ok(item)) = &item
            && self.sought.first_checkpoint.sees(item.events()).is_err()
        {
            // A sign of another history goes before the lack of memory (decision 0200).
            let sign = self.onwards.take_the_sign();
            self.goes_on_from(Begun::failed(ReadError::OutOfMemory.into()));
            let lack = self.onwards.next();
            return sign.map(Err).or(lack);
        }
        #[cfg(feature = "storage")]
        if let Some(Ok(Item::Events(_))) = &item {
            self.sought.last_event_in = self.onwards.last_event_in();
        }
        item
    }
}

impl FusedIterator for FilesRead<'_> {}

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
