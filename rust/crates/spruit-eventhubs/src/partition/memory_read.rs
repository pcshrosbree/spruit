//! Reads the files of a list whose bytes are in memory, as the machine in `steps.rs` says.
//!
//! The machine has the rules. This has what it does not know: the bytes, the values of the events, and the names and places for an error.

use std::iter::FusedIterator;

use super::Item;
use super::files_error::FilesError;
use super::listed_file::ListedFile;
use super::search::events_of;
use super::steps::{Cause, Failure, FilesStep, FilesSteps, Given, NewStart, Span};
use crate::ReadError;
#[cfg(test)]
use crate::capture::batch::BatchError;
use crate::capture::limits::Limits;
use crate::capture_file::{FileEvents, unusable};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::ResolveError;
use crate::event::judge::Head;

/// Goes over the files of a list, in its order. After an error it is at its end.
pub(crate) struct MemoryRead<'f> {
    files: &'f [ListedFile<'f>],
    limits: Limits,
    steps: FilesSteps<FilesError>,
    open: Option<FileEvents<'f>>,
    /// The block that was read last. Its events wait here until they are given.
    block: EventBatch,
    /// Where the last block began that was read before the read had failed. An event at fault is in that one.
    block_offset: usize,
    /// What was given last. The machine says where the merge time of a block begins, and whether its events are good.
    given: ReadState,
    /// There was no memory for events that were due. The machine does not hear of it, since it asks for nothing then.
    has_failed_to_fill: bool,
    /// `without_memory_for_events_the_gap_before_them_still_comes` sets it: a test cannot use up the memory.
    #[cfg(test)]
    pub(super) has_no_memory: bool,
}

impl<'f> MemoryRead<'f> {
    /// The files are in the order of their windows. The read starts at the first event.
    pub(crate) fn from_the_earliest(files: &'f [ListedFile<'f>], limits: Limits) -> Self {
        Self {
            files,
            limits,
            steps: FilesSteps::from_the_earliest(files.len()),
            open: None,
            block: EventBatch::new(),
            block_offset: 0,
            given: ReadState::default(),
            has_failed_to_fill: false,
            #[cfg(test)]
            has_no_memory: false,
        }
    }

    /// The program can keep a read that is over, and it needs neither the last block nor the open file then.
    fn lets_go(&mut self) {
        self.open = None;
        self.block = EventBatch::new();
    }

    #[cfg(test)]
    pub(super) fn holds_something(&self) -> bool {
        self.open.is_some() || self.block.stored().events().next().is_some()
    }

    fn open(&mut self, file: usize) {
        // It can hold a large buffer, which the next one does not need.
        self.open = None;
        let Some(listed) = self.files.get(file) else {
            debug_assert!(false, "the machine knows how many files there are");
            return;
        };
        match events_of(listed, self.limits) {
            Ok(events) => {
                self.open = Some(events);
                self.steps.opened();
            }
            Err(error) => self.steps.file_fails(error.kind(), error),
        }
    }

    fn read_block(&mut self) {
        // Each block has memory of its own, since the program can keep it.
        self.block = EventBatch::new();
        let read = match &mut self.open {
            Some(file) => file.read_stored(&mut self.block),
            None => Ok(false),
        };
        match read {
            Ok(true) => {
                if let (false, Some(file)) = (self.steps.has_failed(), &self.open) {
                    self.block_offset = file.block_offset();
                }
                self.steps.block(self.block.stored().events().map(Head::of));
            }
            Ok(false) => self.steps.file_is_over(),
            Err(error) => {
                let error = FilesError::from(error);
                self.steps.file_fails(error.kind(), error);
            }
        }
    }

    /// Fills in the values of these events and hands them over.
    fn events(&mut self, span: Span) -> Result<Item, FilesError> {
        let mut events = std::mem::replace(&mut self.block, EventBatch::new());
        self.given.begin_anew(span.merge_time_before);
        let resolved = events.resolve_range(span.first..span.end, &mut self.given);
        #[cfg(test)]
        let resolved = if self.has_no_memory {
            Err(ResolveError::Memory(BatchError::Allocation(1)))
        } else {
            resolved
        };
        let Err(error) = resolved else {
            return Ok(Item::Events(events));
        };
        self.has_failed_to_fill = true;
        self.lets_go();
        Err(match error {
            ResolveError::Memory(_) => ReadError::OutOfMemory.into(),
            ResolveError::Event(error) => {
                debug_assert!(false, "the machine has judged it: {error}");
                unusable(&error, self.block_offset, None).into()
            }
        })
    }

    /// The error as the program gets it (ITEM-22): with the file, the last event that the program has had, and where a new read can start.
    fn described(&self, failure: Failure<FilesError>) -> FilesError {
        let last = self.given.last_sequence_number();
        let new_start = failure.new_start.and_then(|new_start| match new_start {
            NewStart::Behind(number) => last.is_none_or(|last| number > last).then_some(number),
            NewStart::BeginsAgain(number) => Some(number),
        });
        let error = match failure.cause {
            Cause::File(_, error) => error,
            Cause::Event(error) => unusable(&error, self.block_offset, last).into(),
        };
        let name = self.files.get(failure.file).map_or("", |file| file.name);
        error.described(name, last, new_start)
    }
}

impl Iterator for MemoryRead<'_> {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.has_failed_to_fill {
            return None;
        }
        // The program has had what was given last, or it would not ask for more.
        if let FilesStep::Give(_) = self.steps.step() {
            self.steps.goes_on();
        }
        loop {
            match self.steps.step() {
                FilesStep::OpenFile(file) => self.open(file),
                FilesStep::NextBlock => self.read_block(),
                FilesStep::Give(Given::Gap(gap)) => return Some(Ok(Item::Gap(gap))),
                FilesStep::Give(Given::Events(span)) => return Some(self.events(span)),
                FilesStep::End => {
                    self.lets_go();
                    return None;
                }
                FilesStep::Failed => {
                    self.lets_go();
                    let failure = self.steps.take_failure()?;
                    return Some(Err(self.described(failure)));
                }
            }
        }
    }
}

impl FusedIterator for MemoryRead<'_> {}
