//! Reads a file's blocks into batches, one block at a time.

use super::batch::Batch;
use super::blocks::Blocks;
use super::error::{BlockError, DecodeError};
use super::header::Header;
use super::limits::Limits;
use super::records::{self, CaptureSchema};

/// Reads the events of a file whose header has been read and whose schema is known.
pub(crate) struct BlockReader<'f> {
    blocks: Blocks<'f>,
    schema: CaptureSchema,
    max_map_entries: u64,
    max_batch_bytes: usize,
}

impl<'f> BlockReader<'f> {
    pub(crate) fn new(
        file: &'f [u8],
        header: &Header<'f>,
        schema: CaptureSchema,
        limits: Limits,
    ) -> Self {
        Self {
            blocks: Blocks::new(file, header, limits),
            schema,
            max_map_entries: limits.max_map_entries,
            max_batch_bytes: limits.max_batch_bytes,
        }
    }

    /// Empties `batch`, gives it this reader's limit and reads the next block's events into it. `false` means the end of the file. A block of no
    /// records gives `true` and an empty batch.
    ///
    /// After an error, the batch has the events of the faulty block that come before the fault. If bytes follow the last
    /// record, the last event is not among them: the count, that record or those bytes are wrong, and nothing shows
    /// which (CAP-3). Called again, the reader gives the same events and the same error, never the end of the file.
    pub(crate) fn read_block(&mut self, batch: &mut Batch) -> Result<bool, BlockError> {
        batch.clear(self.max_batch_bytes);
        let Some(block) = self.blocks.read()? else {
            return Ok(false);
        };
        let used = records::read_records(
            block.data,
            block.count,
            self.schema,
            self.max_map_entries,
            batch,
        )
        .map_err(|error| BlockError::Record {
            block_offset: block.offset,
            record: error.record,
            fault: error.fault,
        })?;
        let extra = block.data.len().saturating_sub(used);
        if extra > 0 {
            batch.pop();
            return Err(BlockError::File(DecodeError::BlockTrailingBytes {
                offset: block.offset,
                extra,
            }));
        }
        let after = block.after;
        self.blocks.pass(after);
        Ok(true)
    }
}
