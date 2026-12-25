//! Goes through a file's blocks.

use std::fmt;
use std::iter::FusedIterator;

use super::file_events::{BlockEvents, FileEvents};
use crate::event::batch::{EventBatch, ReadState};
use crate::{EventHubsEvent, ReadError};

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
    file: FileEvents<'f>,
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
    pub(crate) fn new(file: FileEvents<'f>) -> Self {
        Self {
            file,
            read: ReadState::default(),
            next: Next::Block,
        }
    }

    /// The next block with events. If one of them is at fault, those before it come out first, and its error is next.
    fn read_block(&mut self) -> Result<Option<CaptureBlock>, ReadError> {
        let Some(BlockEvents { events, fault }) = self.file.read_block(&mut self.read)? else {
            return Ok(None);
        };
        if let Some(fault) = fault {
            let error = self.file.unusable(&fault, self.read.last_sequence_number());
            if events.is_empty() {
                return Err(error);
            }
            self.next = Next::Error(error);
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
}

impl Iterator for CaptureBlocks<'_> {
    type Item = Result<CaptureBlock, ReadError>;

    fn next(&mut self) -> Option<Self::Item> {
        let given = match std::mem::replace(&mut self.next, Next::End) {
            Next::End => None,
            Next::Error(error) => Some(Err(error)),
            Next::Block => {
                self.next = Next::Block;
                let read = self.read_block();
                self.give(read)
            }
        };
        given.map(|block| block.map_err(|error| self.file.confirm(error)))
    }
}

impl FusedIterator for CaptureBlocks<'_> {}

/// Nothing of the file's contents.
impl fmt::Debug for CaptureBlocks<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CaptureBlocks").finish_non_exhaustive()
    }
}
