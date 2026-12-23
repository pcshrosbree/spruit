//! The framing of a file's blocks: each one's record count, size, data and sync marker, and its
//! decompression.

use super::cursor::Cursor;
use super::error::DecodeError;
use super::header::{Codec, Header, SYNC_BYTES};
use super::inflate::{InflateError, Inflater};
use super::limits::Limits;

/// The fewest bytes a record takes with either expected schema: one for each of its six fields.
const MIN_RECORD_BYTES: usize = 6;

/// Reads a file's blocks one at a time, after its header.
pub(crate) struct Blocks<'f> {
    file: &'f [u8],
    first: usize,
    at: Position,
    codec: Codec,
    sync: [u8; SYNC_BYTES],
    limits: Limits,
    /// Made for the first `deflate` block, since most files have none.
    inflater: Option<Inflater>,
}

/// How far a file has been read.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Position {
    /// Where the next block starts.
    offset: usize,
    /// What the blocks before it took decompressed, in a file whose codec is `deflate`.
    decompressed: u64,
}

/// One block whose framing is sound.
#[derive(Debug)]
pub(crate) struct Block<'b> {
    /// Where the block starts in the file.
    pub(crate) offset: usize,
    /// The number of records it claims.
    pub(crate) count: u64,
    /// Its records, decompressed: in the file's own bytes, or in the buffer that the next block uses again.
    pub(crate) data: &'b [u8],
    /// The position after it, for [`Blocks::pass`].
    pub(crate) after: Position,
}

impl<'f> Blocks<'f> {
    pub(crate) fn new(file: &'f [u8], header: &Header<'f>, limits: Limits) -> Self {
        Self {
            file,
            first: header.end,
            at: Position {
                offset: header.end,
                decompressed: 0,
            },
            codec: header.codec,
            sync: header.sync,
            limits,
            inflater: None,
        }
    }

    /// Reads the next block, or returns `None` at the end of the file. It does not move on: until
    /// [`Blocks::pass`] is called, it gives the same block or the same error again.
    pub(crate) fn read(&mut self) -> Result<Option<Block<'_>>, DecodeError> {
        let Position {
            offset,
            decompressed,
        } = self.at;
        // A file has at least one block. Where the first one is missing, the read below fails.
        if offset >= self.file.len() && offset != self.first {
            return Ok(None);
        }
        let mut cursor = Cursor::at(self.file, offset);
        let count = self.read_count(&mut cursor)?;
        let size = self.read_size(&mut cursor)?;
        let data_offset = cursor.pos();
        let stored = cursor.take(size, "block data")?;
        let sync_offset = cursor.pos();
        if cursor.take_array::<SYNC_BYTES>("block sync marker")? != self.sync {
            return Err(DecodeError::BadSyncMarker {
                offset: sync_offset,
            });
        }
        let mut after = Position {
            offset: cursor.pos(),
            decompressed,
        };
        let data = match self.codec {
            Codec::Null => stored,
            Codec::Deflate => {
                let data = self.inflate(stored, data_offset)?;
                after.decompressed = decompressed.saturating_add(to_u64(data.len()));
                data
            }
        };
        check_count(count, data.len(), offset)?;
        Ok(Some(Block {
            offset,
            count,
            data,
            after,
        }))
    }

    /// Moves on to `after`, the position after the block that was read last.
    pub(crate) fn pass(&mut self, after: Position) {
        self.at = after;
    }

    fn read_count(&self, cursor: &mut Cursor<'f>) -> Result<u64, DecodeError> {
        let offset = cursor.pos();
        let count = cursor.read_long("block record count")?;
        if count < 0 {
            return Err(DecodeError::NegativeBlockCount { offset, count });
        }
        let count = count.cast_unsigned();
        let limit = self.limits.max_block_records;
        if count > limit {
            return Err(DecodeError::BlockTooManyRecords {
                offset,
                count,
                limit,
            });
        }
        Ok(count)
    }

    fn read_size(&self, cursor: &mut Cursor<'f>) -> Result<usize, DecodeError> {
        let offset = cursor.pos();
        let size = cursor.read_len("block data")?;
        let limit = self.limits.max_block_bytes;
        if size > limit {
            return Err(DecodeError::BlockTooLarge {
                offset,
                size,
                limit,
            });
        }
        Ok(size)
    }

    /// Decompresses a block whose stored bytes start at `offset`. The smallest limit that applies names the error, and of
    /// equal ones the first: the block's own, its ratio, what the whole file has left.
    fn inflate(&mut self, stored: &[u8], offset: usize) -> Result<&[u8], DecodeError> {
        let Limits {
            max_decompressed_block_bytes,
            max_compression_ratio,
            max_decompressed_file_bytes,
            ..
        } = self.limits;
        let mut limit = max_decompressed_block_bytes;
        let mut over = DecodeError::DecompressedBlockTooLarge { offset, limit };
        let grown = stored.len().saturating_mul(max_compression_ratio);
        if grown < limit {
            limit = grown;
            over = DecodeError::CompressionRatioExceeded {
                offset,
                limit: max_compression_ratio,
            };
        }
        let left = max_decompressed_file_bytes.saturating_sub(self.at.decompressed);
        let left = usize::try_from(left).unwrap_or(usize::MAX);
        if left < limit {
            limit = left;
            over = DecodeError::DecompressedFileTooLarge {
                offset,
                limit: max_decompressed_file_bytes,
            };
        }
        self.inflater
            .get_or_insert_with(Inflater::new)
            .inflate(stored, limit)
            .map_err(|error| match error {
                InflateError::Corrupt => DecodeError::DeflateCorrupt { offset },
                InflateError::Truncated => DecodeError::DeflateTruncated { offset },
                InflateError::TrailingData => DecodeError::DeflateTrailingData { offset },
                InflateError::OverLimit => over,
                InflateError::Allocation(bytes) => DecodeError::AllocationFailed { offset, bytes },
            })
    }
}

/// Checks a block's record count against its decompressed data. `offset` is where the block starts.
fn check_count(count: u64, available: usize, offset: usize) -> Result<(), DecodeError> {
    if count > to_u64(available / MIN_RECORD_BYTES) {
        return Err(DecodeError::BlockCountExceedsData {
            offset,
            count,
            available,
        });
    }
    if count == 0 && available > 0 {
        return Err(DecodeError::BlockTrailingBytes {
            offset,
            extra: available,
        });
    }
    Ok(())
}

fn to_u64(bytes: usize) -> u64 {
    u64::try_from(bytes).unwrap_or(u64::MAX)
}
