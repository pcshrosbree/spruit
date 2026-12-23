//! Reads a container file as batches, each of which owns the memory of its events.

use crate::batch::Batch;
use crate::blocks::BlockFraming;
use crate::container::MIN_RECORD_BYTES;
use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::header::{Codec, Header};
use crate::limits::Limits;
use crate::schema::SchemaForm;

/// Reads a container file whose writer schema is one of the expected Capture schemas, a batch at
/// a time. A batch ends when it has as many events as asked for, when it reaches
/// [`Limits::max_batch_bytes`], at the end of its block, or at a fault.
///
/// The events before a fault are delivered: if a batch has events when the fault is met, it is
/// returned, and the next call returns the error. If bytes follow a block's last record, the error
/// takes the place of the block's last event, as in [`Records`](crate::Records).
#[derive(Debug)]
pub struct BatchReader<'f> {
    framing: BlockFraming<'f>,
    form: SchemaForm,
    max_events: usize,
    block: BlockState,
    fault: Option<DecodeError>,
    /// An error has been returned, and the reader gives nothing more.
    ended: bool,
}

/// Where the reader is in the current block. `offset` is where the block starts in the file.
#[derive(Debug, Clone, Copy, Default)]
struct BlockState {
    offset: usize,
    left: u64,
    index: u64,
    pos: usize,
}

impl BlockState {
    /// The error for a record of this block. A lack of memory is reported without asking for more.
    fn error(&self, error: DecodeError) -> DecodeError {
        match error {
            DecodeError::AllocationFailed { bytes, .. } => DecodeError::AllocationFailed {
                offset: self.offset,
                bytes,
            },
            error => DecodeError::InRecord {
                block_offset: self.offset,
                record: self.index,
                source: Box::new(error),
            },
        }
    }
}

impl<'f> BatchReader<'f> {
    /// Reads and checks the header. A batch has at most `max_events` events; zero counts as one.
    ///
    /// # Errors
    ///
    /// [`DecodeError::UnexpectedSchema`] if the header is valid but its writer schema is not an
    /// expected Capture schema; any other variant if the header is malformed.
    pub fn open(input: &'f [u8], limits: Limits, max_events: usize) -> Result<Self, DecodeError> {
        let header = Header::read(input, &limits)?;
        let form = SchemaForm::match_writer_schema(header.schema_json)?
            .ok_or(DecodeError::UnexpectedSchema)?;
        Ok(Self {
            framing: BlockFraming::new(input, &header, limits),
            form,
            max_events: max_events.max(1),
            block: BlockState::default(),
            fault: None,
            ended: false,
        })
    }

    /// The expected schema the file was written with.
    #[must_use]
    pub fn form(&self) -> SchemaForm {
        self.form
    }

    /// The file's codec.
    #[must_use]
    pub fn codec(&self) -> Codec {
        self.framing.codec()
    }

    /// Empties `batch` and fills it with the next events. `true` means that it has at least one;
    /// `false` means the end of the file, and an empty batch.
    ///
    /// # Errors
    ///
    /// Any [`DecodeError`] for a malformed block or record, or if a buffer cannot grow, once the events
    /// before it have been delivered. The batch is then empty, and every later call returns `false`.
    pub fn next_batch(&mut self, batch: &mut Batch) -> Result<bool, DecodeError> {
        batch.clear();
        if self.ended {
            return Ok(false);
        }
        let next = self.read_batch(batch);
        self.ended = next.is_err();
        next
    }

    fn read_batch(&mut self, batch: &mut Batch) -> Result<bool, DecodeError> {
        if let Some(fault) = self.fault.take() {
            return Err(fault);
        }
        while self.block.left == 0 {
            let Some(info) = self.framing.next(MIN_RECORD_BYTES)? else {
                return Ok(false);
            };
            self.block = BlockState {
                offset: info.offset,
                left: info.count,
                index: 0,
                pos: 0,
            };
        }
        if let Err(fault) = self.fill(batch) {
            if batch.is_empty() {
                batch.clear();
                return Err(fault);
            }
            self.fault = Some(fault);
        }
        Ok(true)
    }

    fn fill(&mut self, batch: &mut Batch) -> Result<(), DecodeError> {
        let Limits {
            max_map_entries,
            max_batch_bytes,
            ..
        } = *self.framing.limits();
        let block = &mut self.block;
        let mut cursor = Cursor::at(self.framing.data(), block.pos);
        while block.left > 0
            && batch.len() < self.max_events
            && (batch.is_empty() || batch.bytes_held() < max_batch_bytes)
        {
            batch
                .push_record(&mut cursor, self.form, max_map_entries)
                .map_err(|error| block.error(error))?;
            block.left = block.left.saturating_sub(1);
            block.index = block.index.saturating_add(1);
        }
        block.pos = cursor.pos();
        let extra = cursor.remaining();
        // guard: batch-block-trailing-bytes
        if block.left == 0 && extra > 0 {
            batch.pop();
            return Err(DecodeError::BlockTrailingBytes {
                offset: block.offset,
                extra,
            });
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A file of two blocks.
    const TWO_BLOCKS: &[u8] = include_bytes!("../../../testdata/capture/valid/two-blocks.avro");

    /// A batch that has reached the limit exactly takes no further event.
    #[test]
    fn a_batch_ends_exactly_at_its_byte_limit() {
        let mut one = Batch::new();
        let mut reader = BatchReader::open(TWO_BLOCKS, Limits::default(), 1).unwrap();
        assert!(reader.next_batch(&mut one).unwrap());
        assert!(reader.block.left > 0, "the block has another event");

        for (max_batch_bytes, events) in [(one.bytes_held(), 1), (one.bytes_held() + 1, 2)] {
            let limits = Limits {
                max_batch_bytes,
                ..Limits::default()
            };
            let mut batch = Batch::new();
            let mut reader = BatchReader::open(TWO_BLOCKS, limits, 2).unwrap();
            assert!(reader.next_batch(&mut batch).unwrap());
            assert_eq!(batch.len(), events, "{max_batch_bytes} bytes");
        }
    }

    #[test]
    fn a_lack_of_memory_names_the_block_and_is_not_wrapped() {
        let block = BlockState {
            offset: 70,
            ..BlockState::default()
        };
        let error = block.error(DecodeError::AllocationFailed {
            offset: 0,
            bytes: 9,
        });
        assert!(matches!(
            error,
            DecodeError::AllocationFailed {
                offset: 70,
                bytes: 9
            }
        ));
    }

    /// Values left over from an earlier filling would be invisible, as no event refers to them, but
    /// the batch would grow with every call.
    #[test]
    fn a_batch_filled_again_holds_no_more_than_a_new_one() {
        let mut reader = BatchReader::open(TWO_BLOCKS, Limits::default(), 1).unwrap();
        let mut again = Batch::new();
        assert!(reader.next_batch(&mut again).unwrap());
        assert!(reader.next_batch(&mut again).unwrap());

        let mut reader = BatchReader::open(TWO_BLOCKS, Limits::default(), 1).unwrap();
        assert!(reader.next_batch(&mut Batch::new()).unwrap());
        let mut new = Batch::new();
        assert!(reader.next_batch(&mut new).unwrap());

        assert!(new.bytes_held() > 0);
        assert_eq!(again.bytes_held(), new.bytes_held());
        while reader.next_batch(&mut new).unwrap() {}
        assert_eq!(new.bytes_held(), 0, "at the end of the file");
    }
}
