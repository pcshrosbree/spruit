//! What a read does with a partition's files, one block after the other, wherever their bytes come from.
//!
//! The machine in `steps.rs` has the rules. This has what it does not know: the values of the events, and what an error says. It has no bytes
//! and waits for none: [`MemoryRead`](super::memory_read::MemoryRead) and [`ListedRead`](super::listed_read::ListedRead) bring them.

use std::borrow::Cow;
#[cfg(feature = "storage")]
use std::ops::Range;

use super::begun::Begun;
use super::files_error::FilesError;
#[cfg(feature = "storage")]
use super::listed_read::Behind;
use super::open_file::Open;
use super::sought::Sought;
use super::steps::{Cause, Failure, FilesStep, FilesSteps, Given, NewStart, Span};
#[cfg(feature = "storage")]
use super::which_error::{Rank, Ranked};
use super::{Gap, Item};
use crate::ReadError;
#[cfg(feature = "storage")]
use crate::Timestamp;
#[cfg(feature = "storage")]
use crate::capture::limits::Limits;
#[cfg(feature = "storage")]
use crate::capture_file::FileInParts;
use crate::capture_file::{FileEvents, Stored, unusable};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::{EventFault, ResolveError};
use crate::event::judge::Head;
use crate::event::position::EventPosition;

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
    /// The gap item for a probable match. It names the first event that comes out, so it waits until that is there or none is, and then goes first.
    unproven: Option<Gap>,
    /// The events that come next, if that item had to know them.
    filled: Option<Result<Item, FilesError>>,
    /// What the machine gives has gone to the program.
    is_out: bool,
    /// There was no memory for events that were due. The machine does not hear of it, since it asks for nothing then.
    has_failed_to_fill: bool,
    /// The number of the last event that the program had before those that were made ready last, and before this walk until then.
    had_before: Option<i64>,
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
            unproven: None,
            filled: None,
            is_out: false,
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

    /// Behind a search.
    pub(super) fn begun(sought: &Sought, begun: Begun<'f>) -> Self {
        let Begun {
            unproven,
            gap,
            reference,
            place,
            error,
        } = begun;
        let (files, merge_time) = (sought.files, sought.merge_time);
        let open = sought.next.saturating_sub(1);
        let mut walk = Self {
            steps: FilesSteps::inside(files, open, reference, merge_time, gap),
            unproven,
            ..Self::from_the_earliest(files)
        };
        if let Some(error) = error {
            walk.file_fails(error);
        } else if let Some(place) = place {
            let (file, block, from) = place.into_parts();
            walk.block = block;
            walk.block_offset = file.block_offset();
            walk.open = Some(file);
            let events = walk.block.stored().events().map(Head::of);
            walk.steps.block_from(from, events);
        } else {
            walk.steps.goes_on_with_file(sought.next);
        }
        walk
    }

    /// The program asks for the next item. So it has had what was given last. If it gives up that wait and asks again, this changes nothing.
    pub(crate) fn is_asked(&mut self) {
        if std::mem::take(&mut self.is_out) {
            self.steps.goes_on();
        }
    }

    /// `name` gives the name of a file by its place in the list.
    pub(crate) fn next<'n>(&mut self, name: impl FnOnce(usize) -> Cow<'n, str>) -> Next {
        if self.has_failed_to_fill {
            return Next::End;
        }
        if let Some(unproven) = self.gives_the_unproven() {
            return Next::Give(Item::Gap(unproven));
        }
        match self.steps.step() {
            FilesStep::OpenFile(file) => {
                // The one before can hold a large buffer. The next one needs neither that nor the last block, and can take long to come.
                self.lets_go();
                Next::Open(file)
            }
            FilesStep::NextBlock => Next::Block,
            FilesStep::Give(Given::Gap(gap)) => {
                self.is_out = true;
                Next::Give(Item::Gap(gap))
            }
            FilesStep::Give(Given::Events(span)) => {
                let filled = self.filled.take();
                match filled.unwrap_or_else(|| self.events(span)) {
                    Ok(events) => {
                        self.is_out = true;
                        Next::Give(events)
                    }
                    Err(error) => {
                        self.has_failed_to_fill = true;
                        // There is no memory, and a sign of another history goes before that (decision 0200).
                        let sign = self.take_the_sign(name);
                        self.lets_go();
                        Next::Fail(sign.unwrap_or(error))
                    }
                }
            }
            FilesStep::End => {
                self.lets_go();
                Next::End
            }
            FilesStep::Failed => {
                self.lets_go();
                let failure = self.steps.take_failure();
                failure.map_or(Next::End, |failure| {
                    let name = name(failure.file);
                    let last = self.given.last_sequence_number().or(self.had_before);
                    Next::Fail(self.described(failure, &name, last))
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

    /// The number of the event that can't be used, and its time if that can be, while the read only looks for the place where a new one can start.
    #[cfg(feature = "storage")]
    pub(crate) fn unusable_event(&self) -> Option<(i64, Option<Timestamp>)> {
        match self.steps.why_it_fails()? {
            Cause::Event(error) => Some((error.sequence_number, error.enqueued_time)),
            Cause::File(..) => None,
        }
    }

    /// The rank of the error that is to come, while the read only looks for the place where a new one can start.
    #[cfg(feature = "storage")]
    pub(crate) fn failed_as(&self) -> Option<Rank> {
        Some(match self.steps.why_it_fails()? {
            cause if is_a_sign(cause) => Rank::Sign,
            Cause::File(_, error) => error.rank(),
            Cause::Event(_) => Rank::Other,
        })
    }

    /// The error that is to come, if it shows that the partition may have another history. Nothing comes in front of it any more, and the events that were made ready last stay away
    /// too: so it doesn't name one of those as the last that the program has had.
    pub(crate) fn take_the_sign<'n>(
        &mut self,
        name: impl FnOnce(usize) -> Cow<'n, str>,
    ) -> Option<FilesError> {
        let failure = self.steps.take_what_waits(is_a_sign)?;
        let name = name(failure.file);
        Some(self.described(failure, &name, self.had_before))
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

    /// The gap item for a probable match, if it hasn't come out yet and the stream ends here without an event. It names none then.
    #[cfg(feature = "storage")]
    pub(crate) fn take_the_unproven(&mut self) -> Option<Gap> {
        self.unproven.take()
    }

    /// The gap item for a probable match, once it is known which event comes next. If the stream ends there, also for lack of memory, it names none (ITEM-18).
    fn gives_the_unproven(&mut self) -> Option<Gap> {
        // A new start that is still looked for doesn't hold it up.
        let is_due = self.steps.has_failed()
            || match self.steps.step() {
                FilesStep::Give(_) | FilesStep::End | FilesStep::Failed => true,
                FilesStep::OpenFile(_) | FilesStep::NextBlock => false,
            };
        let unproven = self.unproven.take_if(|_| is_due)?;
        if let Some(span) = self.steps.events_that_wait() {
            self.filled = Some(self.events(span));
        }
        let next_found = match &self.filled {
            Some(Ok(Item::Events(events))) => events.events().next(),
            Some(Ok(Item::Gap(_)) | Err(_)) | None => None,
        };
        Some(Gap {
            next_found: next_found.map(|event| EventPosition {
                sequence_number: event.sequence_number(),
                enqueued_time: event.enqueued_time(),
            }),
            ..unproven
        })
    }

    /// Fills in the values of these events and hands them over.
    fn events(&mut self, span: Span) -> Result<Item, FilesError> {
        let mut events = std::mem::replace(&mut self.block, EventBatch::new());
        self.had_before = self.given.last_sequence_number().or(self.had_before);
        self.given.begin_anew(span.merge_time_before);
        let Err(error) = events.resolve_range(span.first..span.end, &mut self.given) else {
            return Ok(Item::Events(events));
        };
        Err(match error {
            ResolveError::Memory(_) => ReadError::OutOfMemory.into(),
            ResolveError::Event(error) => {
                debug_assert!(false, "the machine has judged it: {error}");
                unusable(&error, self.block_offset, None).into()
            }
        })
    }

    /// The error as the program gets it (ITEM-22): with the file, the last event that the program has had, and where a new read can start.
    fn described(&self, failure: Failure<FilesError>, name: &str, last: Option<i64>) -> FilesError {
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

/// Whether it shows that the partition may have another history (decision 0200, point 2).
fn is_a_sign(cause: &Cause<FilesError>) -> bool {
    matches!(cause, Cause::Event(error) if error.fault == EventFault::SequenceNumberNotRising)
}
