//! What a read does with a partition's files, one block after the other, wherever their bytes come from.
//!
//! The machine in `steps.rs` has the rules. This has what it does not know: the values of the events, and what an error says. It has no bytes
//! and waits for none: [`MemoryRead`](super::memory_read::MemoryRead) and [`ListedRead`](super::listed_read::ListedRead) bring them.

use std::borrow::Cow;
#[cfg(feature = "storage")]
use std::ops::Range;

use super::Item;
use super::files_error::FilesError;
#[cfg(feature = "storage")]
use super::listed_read::Behind;
use super::steps::{Cause, Failure, FilesStep, FilesSteps, Given, NewStart, Span};
use crate::ReadError;
#[cfg(feature = "storage")]
use crate::capture::limits::Limits;
#[cfg(feature = "storage")]
use crate::capture_file::FileInParts;
use crate::capture_file::{FileEvents, Stored, unusable};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::ResolveError;
use crate::event::judge::Head;

/// Goes over the files of a list, in its order. After an error it is at its end.
pub(crate) struct Walk<'f> {
    steps: FilesSteps<FilesError>,
    open: Option<Open<'f>>,
    /// The block that was read last. Its events wait here until they are given.
    block: EventBatch,
    /// Where the last block began that was read before the read had failed. An event at fault is in that one.
    block_offset: usize,
    /// What was given last. The machine says where the merge time of a block begins, and whether its events are good.
    pub(super) given: ReadState,
    /// There was no memory for events that were due. The machine does not hear of it, since it asks for nothing then.
    has_failed_to_fill: bool,
    /// The number of the last event that the program had before this walk.
    had_before: Option<i64>,
}

/// The file that is being read.
enum Open<'f> {
    Whole(FileEvents<'f>),
    #[cfg(feature = "storage")]
    InParts(FileInParts),
}

impl Open<'_> {
    fn read_stored(&mut self, events: &mut EventBatch) -> Result<Stored, ReadError> {
        match self {
            Self::Whole(file) => {
                let has_one = file.read_stored(events)?;
                Ok(if has_one { Stored::Block } else { Stored::End })
            }
            #[cfg(feature = "storage")]
            Self::InParts(file) => file.read_stored(events),
        }
    }

    fn block_offset(&self) -> usize {
        match self {
            Self::Whole(file) => file.block_offset(),
            #[cfg(feature = "storage")]
            Self::InParts(file) => file.block_offset(),
        }
    }
}

/// What is to be done now.
pub(crate) enum Next {
    /// Open this file of the list, and say with [`Walk::opened`] what came of it.
    Open(usize),
    /// Call [`Walk::reads_block`], or for a file that comes in parts `reads_as_far_as_it_goes`.
    Block,
    /// Hand this to the program.
    Give(Item),
    /// The read ends with this.
    Fail(FilesError),
    End,
}

impl<'f> Walk<'f> {
    /// Over so many files. It starts at the first event.
    pub(crate) fn from_the_earliest(files: usize) -> Self {
        Self {
            steps: FilesSteps::from_the_earliest(files),
            open: None,
            block: EventBatch::new(),
            block_offset: 0,
            given: ReadState::default(),
            has_failed_to_fill: false,
            had_before: None,
        }
    }

    /// Over so many files that have come since. It goes on behind this event.
    #[cfg(feature = "storage")]
    pub(crate) fn behind(behind: Behind, files: usize) -> Self {
        let Behind {
            event,
            merge_time,
            has_come_out,
        } = behind;
        Self {
            steps: FilesSteps::behind(event, merge_time, files),
            had_before: has_come_out.then_some(event.sequence_number),
            ..Self::from_the_earliest(files)
        }
    }

    /// The program asks for the next item. So it has had what was given last. If it gives up that wait and asks again, this changes nothing.
    pub(crate) fn is_asked(&mut self) {
        if !self.has_failed_to_fill
            && let FilesStep::Give(_) = self.steps.step()
        {
            self.steps.goes_on();
        }
    }

    /// `name` gives the name of a file by its place in the list.
    pub(crate) fn next<'n>(&mut self, name: impl FnOnce(usize) -> Cow<'n, str>) -> Next {
        if self.has_failed_to_fill {
            return Next::End;
        }
        match self.steps.step() {
            FilesStep::OpenFile(file) => {
                // The one before can hold a large buffer. The next one needs neither that nor the last block, and can take long to come.
                self.lets_go();
                Next::Open(file)
            }
            FilesStep::NextBlock => Next::Block,
            FilesStep::Give(Given::Gap(gap)) => Next::Give(Item::Gap(gap)),
            FilesStep::Give(Given::Events(span)) => match self.events(span) {
                Ok(events) => Next::Give(events),
                Err(error) => Next::Fail(error),
            },
            FilesStep::End => {
                self.lets_go();
                Next::End
            }
            FilesStep::Failed => {
                self.lets_go();
                let failure = self.steps.take_failure();
                failure.map_or(Next::End, |failure| {
                    let name = name(failure.file);
                    Next::Fail(self.described(failure, &name))
                })
            }
        }
    }

    /// The file that was to be opened, or why it cannot be.
    pub(crate) fn opened(&mut self, file: Result<FileEvents<'f>, FilesError>) {
        match file {
            Ok(events) => {
                self.open = Some(Open::Whole(events));
                self.steps.opened();
            }
            Err(error) => self.file_fails(error),
        }
    }

    /// The file that was to be opened is so long, and comes in parts of so many bytes. Its header is read with its first block.
    #[cfg(feature = "storage")]
    pub(crate) fn opened_in_parts(&mut self, length: usize, part: usize, limits: Limits) {
        self.open = Some(Open::InParts(FileInParts::new(length, part, limits)));
        self.steps.opened();
    }

    /// The bytes that the open file has asked for, or the first of them.
    #[cfg(feature = "storage")]
    pub(crate) fn takes(&mut self, bytes: &[u8]) {
        let Some(Open::InParts(file)) = &mut self.open else {
            debug_assert!(false, "no file has asked for bytes");
            return;
        };
        if let Err(error) = file.takes(bytes) {
            self.file_fails(error.into());
        }
    }

    /// The bytes for the next block of the open file cannot be had, or the file cannot be opened.
    pub(crate) fn file_fails(&mut self, error: FilesError) {
        self.steps.file_fails(error.kind(), error);
    }

    /// Whether an error is to come, and the read only looks for the place where a new one can start.
    #[cfg(feature = "storage")]
    pub(crate) fn has_failed(&self) -> bool {
        self.steps.has_failed()
    }

    /// Of a file that is there as a whole.
    pub(crate) fn reads_block(&mut self) {
        let read = self.reads();
        self.has_read(read);
    }

    /// The next block of a file that comes in parts, or which of its bytes have to come first. Then nothing has happened. Once they are there, [`Walk::next`] asks for the
    /// block again. If they can't be had, [`Walk::file_fails`] hears why.
    #[cfg(feature = "storage")]
    pub(crate) fn reads_as_far_as_it_goes(&mut self) -> Option<Range<usize>> {
        match self.reads() {
            Ok(Stored::Missing(part)) => Some(part),
            read => {
                self.has_read(read);
                None
            }
        }
    }

    fn reads(&mut self) -> Result<Stored, ReadError> {
        // Each block has memory of its own, since the program can keep it.
        self.block = EventBatch::new();
        match &mut self.open {
            Some(file) => file.read_stored(&mut self.block),
            None => Ok(Stored::End),
        }
    }

    fn has_read(&mut self, read: Result<Stored, ReadError>) {
        match read {
            Ok(Stored::Block) => {
                if let (false, Some(file)) = (self.steps.has_failed(), &self.open) {
                    self.block_offset = file.block_offset();
                }
                self.steps.block(self.block.stored().events().map(Head::of));
            }
            Ok(Stored::End) => self.steps.file_is_over(),
            #[cfg(feature = "storage")]
            Ok(Stored::Missing(_)) => debug_assert!(false, "a whole file lacks nothing"),
            Err(error) => self.file_fails(error.into()),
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

    /// Fills in the values of these events and hands them over.
    fn events(&mut self, span: Span) -> Result<Item, FilesError> {
        let mut events = std::mem::replace(&mut self.block, EventBatch::new());
        self.given.begin_anew(span.merge_time_before);
        let Err(error) = events.resolve_range(span.first..span.end, &mut self.given) else {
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
    fn described(&self, failure: Failure<FilesError>, name: &str) -> FilesError {
        let last = self.given.last_sequence_number().or(self.had_before);
        let new_start = failure.new_start.and_then(|new_start| match new_start {
            NewStart::Behind(number) => last.is_none_or(|last| number > last).then_some(number),
            NewStart::BeginsAgain(number) => Some(number),
        });
        let error = match failure.cause {
            Cause::File(_, error) => error,
            Cause::Event(error) => unusable(&error, self.block_offset, last).into(),
        };
        error.described(name, last, new_start)
    }
}
