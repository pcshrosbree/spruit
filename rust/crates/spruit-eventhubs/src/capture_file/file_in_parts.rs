//! A file whose bytes come part by part, from whoever asks for them.

use std::ops::Range;

use super::FileBuffer;
use super::file_events::Stored;
use crate::ReadError;
use crate::capture::header::Header;
use crate::capture::header_needs::HeaderNeeds;
use crate::capture::limits::Limits;
use crate::capture::reader::BlockReader;
use crate::capture::schema;
use crate::event::batch::EventBatch;

/// Decodes a file's blocks as far as its bytes have come, and says which ones are missing. It asks for nothing itself.
///
/// Only the decoder decides whether something is missing, and it never sees a window that is too short. So wherever the parts end, the
/// blocks are the same as from the whole file, and so is a fault, with its place (CAP-35).
pub(crate) struct FileInParts {
    /// What the list says. The file is not read beyond it.
    length: usize,
    /// How much one part has at most. Not zero.
    part: usize,
    limits: Limits,
    buffer: FileBuffer,
    reading: Reading,
}

/// What comes next in the file.
enum Reading {
    Header(HeaderNeeds),
    Blocks(BlockReader),
}

impl FileInParts {
    /// None of its bytes are there yet. `part` is not zero.
    pub(crate) fn new(length: usize, part: usize, limits: Limits) -> Self {
        Self {
            length,
            part,
            limits,
            buffer: FileBuffer::new(0),
            reading: Reading::Header(HeaderNeeds::new(&limits)),
        }
    }

    /// Takes in the bytes that follow those that have come. The room grows by what has come, and never by what a length in the file claims.
    pub(crate) fn takes(&mut self, bytes: &[u8]) -> Result<(), ReadError> {
        let end = self.buffer.end().saturating_add(bytes.len());
        debug_assert!(end <= self.length, "nobody asks for bytes behind the end");
        let from = match &self.reading {
            Reading::Header(_) => 0,
            Reading::Blocks(reader) => reader.blocks().offset(),
        };
        self.buffer.make_room(end, from)?;
        for (room, byte) in self.buffer.room_up_to(end).iter_mut().zip(bytes) {
            *room = *byte;
        }
        self.buffer.has_come(bytes.len());
        Ok(())
    }

    /// Decodes the next block and leaves its events as they are stored. It can have none. If bytes are missing, nothing has happened, and the same call goes on once
    /// [`takes`](Self::takes) has had them.
    pub(crate) fn read_stored(&mut self, events: &mut EventBatch) -> Result<Stored, ReadError> {
        let window = self.buffer.window(self.length);
        loop {
            let needed = match &mut self.reading {
                Reading::Header(needs) => {
                    let Some(needed) = needs.next(window) else {
                        let header = Header::read(window, &self.limits)?;
                        let schema = schema::identify(header.schema_json, header.schema_offset)?;
                        let reader = BlockReader::new(header.framing, schema, self.limits);
                        self.reading = Reading::Blocks(reader);
                        continue;
                    };
                    needed
                }
                Reading::Blocks(reader) => {
                    let Some(needed) = reader.blocks().needs(window) else {
                        let has_one = reader.read_block(window, events.stored_mut())?;
                        return Ok(if has_one { Stored::Block } else { Stored::End });
                    };
                    needed
                }
            };
            return Ok(Stored::Missing(self.part_for(needed)));
        }
    }

    /// The next part, if the file is needed up to this place. If that is further away than a part, the following ones bring it. Nothing is asked for
    /// further ahead of a block than one may be long, as from a disk.
    fn part_for(&self, needed: usize) -> Range<usize> {
        let from = self.buffer.end();
        let to = needed
            .saturating_add(self.limits.max_block_bytes)
            .min(from.saturating_add(self.part))
            .min(self.length);
        from..to
    }

    /// Where the block began that was read last. 0 as long as there has been none.
    pub(crate) fn block_offset(&self) -> usize {
        match &self.reading {
            Reading::Header(_) => 0,
            Reading::Blocks(reader) => reader.block_offset(),
        }
    }

    /// How long the buffer is, whatever it holds.
    #[cfg(test)]
    pub(super) fn room(&self) -> usize {
        self.buffer.room()
    }
}
