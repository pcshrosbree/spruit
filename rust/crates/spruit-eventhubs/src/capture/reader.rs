//! Reads a file's blocks into batches, one block at a time.

use super::batch::Batch;
use super::blocks::Blocks;
use super::error::{BlockError, DecodeError};
use super::header::Header;
use super::limits::Limits;
use super::records::{self, CaptureSchema};
use super::window::Window;

/// Reads the events of a file whose header has been read and whose schema is known. Like [`Blocks`], it is given the file's
/// bytes for each block.
pub(crate) struct BlockReader {
    blocks: Blocks,
    schema: CaptureSchema,
    max_map_entries: u64,
    max_batch_bytes: usize,
    block_offset: usize,
}

impl BlockReader {
    pub(crate) fn new(header: &Header<'_>, schema: CaptureSchema, limits: Limits) -> Self {
        Self {
            blocks: Blocks::new(header, limits),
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

    /// The framing of the blocks, to ask what it needs of a file that arrives in pieces.
    #[cfg_attr(
        not(any(test, fuzzing)),
        expect(
            dead_code,
            reason = "for the read of a file on a local disk (docs/decisions/0080), which is not written yet"
        )
    )]
    pub(crate) fn blocks(&self) -> &Blocks {
        &self.blocks
    }

    /// Empties `batch`, gives it this reader's limit and reads the next block's events into it. `false` means the end of the file. A block of no
    /// records gives `true` and an empty batch.
    ///
    /// After an error, the batch is empty: nothing of a faulty block is delivered (CAP-3). Called again, the reader reads the
    /// same block, and never gives the end of the file. So a fault comes again; a lack of memory may not.
    pub(crate) fn read_block(
        &mut self,
        file: Window<'_>,
        batch: &mut Batch,
    ) -> Result<bool, BlockError> {
        batch.clear(self.max_batch_bytes);
        let read = self.read_events(file, batch);
        if read.is_err() {
            batch.clear(self.max_batch_bytes);
        }
        read
    }

    /// Reads the next block's events into the empty `batch`. After an error, it still has those before the fault.
    fn read_events(&mut self, file: Window<'_>, batch: &mut Batch) -> Result<bool, BlockError> {
        let Some(block) = self.blocks.read(file)? else {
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
