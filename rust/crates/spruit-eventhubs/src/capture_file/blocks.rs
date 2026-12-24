//! Goes through a file's blocks.

use std::fmt;
use std::iter::FusedIterator;

use crate::capture::error::BlockError;
use crate::capture::reader::BlockReader;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::{EventError, EventFault, ResolveError};
use crate::{CaptureErrorKind, CaptureFormatError, EventHubsEvent, ReadError};

/// The events of one block of a Capture file, up to one that cannot be used. It has at least one.
///
/// It owns its memory, so a program can keep it, or send it to another thread, after the file's bytes are gone.
pub struct CaptureBlock {
    events: EventBatch,
}

impl CaptureBlock {
    /// The events, in the order stored.
    pub fn events(&self) -> impl Iterator<Item = EventHubsEvent<'_>> {
        self.events.events()
    }
}

/// How many events it has, and nothing of their contents.
impl fmt::Debug for CaptureBlock {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CaptureBlock")
            .field("events", &self.events().count())
            .finish_non_exhaustive()
    }
}

/// Goes through the blocks of a Capture file. After an error it is at its end.
pub struct CaptureBlocks<'f> {
    reader: BlockReader<'f>,
    read: ReadState,
    next: Next,
}

/// What comes next.
enum Next {
    /// The next block of the file.
    Block,
    /// The error for the event after those of the last block that came out.
    Error(ReadError),
    /// Nothing.
    End,
}

impl<'f> CaptureBlocks<'f> {
    pub(super) fn new(reader: BlockReader<'f>) -> Self {
        Self {
            reader,
            read: ReadState::default(),
            next: Next::Block,
        }
    }

    /// Decodes blocks up to the next one with events. A block without any is passed over. `None` is the end of the file.
    fn read_block(&mut self) -> Result<Option<CaptureBlock>, ReadError> {
        loop {
            // Each block has memory of its own, since the program can keep it.
            let mut events = EventBatch::new();
            let read = self.reader.read_block(events.stored_mut());
            if !read.map_err(|error| self.refused(error))? {
                return Ok(None);
            }
            let resolved = events.resolve(&mut self.read);
            if let Some(block) = self.block_of(events, resolved)? {
                return Ok(Some(block));
            }
        }
    }

    /// The block to give for these events. If one of them is at fault, those before it come out first, and its error is next.
    /// If there was no memory for them all, none of them comes out (CAP-3).
    pub(super) fn block_of(
        &mut self,
        events: EventBatch,
        resolved: Result<(), ResolveError>,
    ) -> Result<Option<CaptureBlock>, ReadError> {
        let fault = match resolved {
            Ok(()) => None,
            Err(ResolveError::Event(fault)) => Some(self.unusable(&fault)),
            Err(ResolveError::Memory(_)) => return Err(ReadError::OutOfMemory),
        };
        match fault {
            Some(error) if events.is_empty() => return Err(error),
            Some(error) => self.next = Next::Error(error),
            None if events.is_empty() => return Ok(None),
            None => {}
        }
        Ok(Some(CaptureBlock { events }))
    }

    /// What the iterator gives after this read of a block. It is at its end, unless a block came out.
    pub(super) fn give(
        &mut self,
        read: Result<Option<CaptureBlock>, ReadError>,
    ) -> Option<Result<CaptureBlock, ReadError>> {
        if !matches!(read, Ok(Some(_))) {
            self.next = Next::End;
        }
        read.transpose()
    }

    pub(super) fn refused(&self, error: BlockError) -> ReadError {
        match ReadError::from(error) {
            ReadError::Capture(error) => {
                ReadError::Capture(error.after(self.read.last_sequence_number()))
            }
            ReadError::OutOfMemory => ReadError::OutOfMemory,
        }
    }

    fn unusable(&self, error: &EventError) -> ReadError {
        let kind = match error.fault {
            EventFault::SequenceNumberNotRising => CaptureErrorKind::SequenceNumberNotRising,
            EventFault::EnqueuedTimeUnusable => CaptureErrorKind::EnqueuedTimeUnusable,
            EventFault::OffsetUnusable => CaptureErrorKind::OffsetUnusable,
        };
        let (block, place) = (self.reader.block_offset(), error.place);
        let words = format!("record {place} of the block at byte {block}: {error}");
        let error = CaptureFormatError::of_event(kind, block, place, error.sequence_number, words);
        ReadError::Capture(error.after(self.read.last_sequence_number()))
    }
}

impl Iterator for CaptureBlocks<'_> {
    type Item = Result<CaptureBlock, ReadError>;

    fn next(&mut self) -> Option<Self::Item> {
        match std::mem::replace(&mut self.next, Next::End) {
            Next::End => None,
            Next::Error(error) => Some(Err(error)),
            Next::Block => {
                self.next = Next::Block;
                let read = self.read_block();
                self.give(read)
            }
        }
    }
}

impl FusedIterator for CaptureBlocks<'_> {}

/// Nothing of the file's contents.
impl fmt::Debug for CaptureBlocks<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CaptureBlocks").finish_non_exhaustive()
    }
}
