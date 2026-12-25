//! Decodes a file's blocks and works out what their events are. Every read of a file goes through here.

use crate::capture::error::BlockError;
use crate::capture::reader::BlockReader;
use crate::capture::window::Window;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::{EventError, EventFault, ResolveError};
use crate::event::position::EventPosition;
use crate::{CaptureErrorKind, CaptureFormatError, ReadError};

/// The blocks of one file that are still to be read. What a read keeps from block to block is not here, since it goes on in
/// the next file.
pub(crate) struct FileEvents<'f> {
    file: Window<'f>,
    reader: BlockReader,
}

/// What a block with events gave: the good ones up to one that cannot be used, and what is wrong with that one. There is
/// at least one of the two.
#[derive(Debug)]
pub(crate) struct BlockEvents {
    pub(crate) events: EventBatch,
    pub(crate) fault: Option<EventError>,
}

impl BlockEvents {
    /// The number and time of the block's first event, whether it can be used or not. The time is `None` if it cannot be used.
    pub(crate) fn first(&self) -> Option<(i64, Option<EventPosition>)> {
        if let Some(event) = self.events.events().next() {
            let position = EventPosition {
                sequence_number: event.sequence_number(),
                enqueued_time: event.enqueued_time(),
            };
            return Some((position.sequence_number, Some(position)));
        }
        self.fault
            .map(|fault| (fault.sequence_number, fault.position()))
    }
}

impl<'f> FileEvents<'f> {
    pub(super) fn new(file: Window<'f>, reader: BlockReader) -> Self {
        Self { file, reader }
    }

    /// Decodes blocks up to the next one with events. A block without any is passed over. `None` is the end of the file.
    ///
    /// The file is over after an error or a fault. The caller must not go on with it: nothing here refuses it.
    pub(crate) fn read_block(
        &mut self,
        read: &mut ReadState,
    ) -> Result<Option<BlockEvents>, ReadError> {
        loop {
            // Each block has memory of its own, since the program can keep it.
            let mut events = EventBatch::new();
            let more = self.reader.read_block(self.file, events.stored_mut());
            if !more.map_err(|error| refused(error, read))? {
                return Ok(None);
            }
            if let Some(block) = Self::resolve(events, 0, read)? {
                return Ok(Some(block));
            }
        }
    }

    /// Decodes the next block and leaves its events as they are stored, for a search. It can have none. `false` is the end of
    /// the file.
    pub(crate) fn read_stored(&mut self, events: &mut EventBatch) -> Result<bool, ReadError> {
        Ok(self.reader.read_block(self.file, events.stored_mut())?)
    }

    /// What the stored events of a block give from the one at `first` on, or `None` if there is none.
    pub(crate) fn resolve(
        mut events: EventBatch,
        first: usize,
        read: &mut ReadState,
    ) -> Result<Option<BlockEvents>, ReadError> {
        let resolved = events.resolve_from(first, read);
        block_of(events, resolved)
    }

    /// The error for an event of the block that was read last. `last` is the number of the last event that came out.
    pub(crate) fn unusable(&self, error: &EventError, last: Option<i64>) -> ReadError {
        let kind = match error.fault {
            EventFault::SequenceNumberNotRising => CaptureErrorKind::SequenceNumberNotRising,
            EventFault::EnqueuedTimeUnusable => CaptureErrorKind::EnqueuedTimeUnusable,
            EventFault::OffsetUnusable => CaptureErrorKind::OffsetUnusable,
        };
        let (block, place) = (self.reader.block_offset(), error.place);
        let words = format!("record {place} of the block at byte {block}: {error}");
        let error = CaptureFormatError::of_event(kind, block, place, error.sequence_number, words);
        ReadError::Capture(error.after(last))
    }
}

/// What a block gave, or `None` if it has no event. If there was no memory for all of its events, none of them comes out
/// (CAP-3).
pub(super) fn block_of(
    events: EventBatch,
    resolved: Result<(), ResolveError>,
) -> Result<Option<BlockEvents>, ReadError> {
    let fault = match resolved {
        Ok(()) => None,
        Err(ResolveError::Event(fault)) => Some(fault),
        Err(ResolveError::Memory(_)) => return Err(ReadError::OutOfMemory),
    };
    let found = fault.is_some() || !events.is_empty();
    Ok(found.then_some(BlockEvents { events, fault }))
}

pub(super) fn refused(error: BlockError, read: &ReadState) -> ReadError {
    match ReadError::from(error) {
        ReadError::Capture(error) => ReadError::Capture(error.after(read.last_sequence_number())),
        ReadError::OutOfMemory => ReadError::OutOfMemory,
    }
}
