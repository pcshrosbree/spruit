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
    block_offset: usize,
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
            block_offset: 0,
        }
    }

    /// Where the block starts that was read last.
    pub(crate) fn block_offset(&self) -> usize {
        self.block_offset
    }

    /// Empties `batch`, gives it this reader's limit and reads the next block's events into it. `false` means the end of the file. A block of no
    /// records gives `true` and an empty batch.
    ///
    /// After an error, the batch is empty: nothing of a faulty block is delivered (CAP-3). Called again, the reader reads the
    /// same block, and never gives the end of the file. So a fault comes again; a lack of memory may not.
    pub(crate) fn read_block(&mut self, batch: &mut Batch) -> Result<bool, BlockError> {
        batch.clear(self.max_batch_bytes);
        let read = self.read_events(batch);
        if read.is_err() {
            batch.clear(self.max_batch_bytes);
        }
        read
    }

    /// Reads the next block's events into the empty `batch`. After an error, it still has those before the fault.
    fn read_events(&mut self, batch: &mut Batch) -> Result<bool, BlockError> {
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
            return Err(BlockError::File(DecodeError::BlockTrailingBytes {
                offset: block.offset,
                extra,
            }));
        }
        self.block_offset = block.offset;
        let after = block.after;
        self.blocks.pass(after);
        Ok(true)
    }
}
