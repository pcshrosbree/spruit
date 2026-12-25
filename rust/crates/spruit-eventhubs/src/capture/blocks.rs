//! The framing of a file's blocks: each one's record count, size, data and sync marker, and its
//! decompression.

use super::cursor::Cursor;
use super::error::DecodeError;
use super::header::{Codec, Header, SYNC_BYTES};
use super::inflate::{InflateError, Inflater};
use super::limits::{self, CaptureLimitName, Limits};
use super::window::{Stop, Window};

/// The fewest bytes a record takes with either expected schema: one for each of its six fields.
const MIN_RECORD_BYTES: usize = 6;

/// Reads a file's blocks one at a time, after its header. It holds none of the file's bytes: it is given them for each block.
pub(crate) struct Blocks {
    first: usize,
    at: Position,
    codec: Codec,
    sync: [u8; SYNC_BYTES],
    limits: Limits,
    /// It allocates nothing before the first `deflate` block, since most files have none.
    inflater: Inflater,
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

impl Blocks {
    pub(crate) fn new(header: &Header<'_>, limits: Limits) -> Self {
        Self {
            first: header.end,
            at: Position {
                offset: header.end,
                decompressed: 0,
            },
            codec: header.codec,
            sync: header.sync,
            limits,
            inflater: Inflater::new(),
        }
    }

    /// Where the next block starts, or the file ends. The bytes before it are not needed again.
    #[cfg_attr(
        not(any(test, fuzzing)),
        expect(
            dead_code,
            reason = "for the read of a file on a local disk (docs/decisions/0080), which is not written yet"
        )
    )]
    pub(crate) fn offset(&self) -> usize {
        self.at.offset
    }

    /// Up to where the file's bytes are needed next, or `None` if [`Blocks::read`] can be called. The window has to start at
    /// the next block or before it.
    ///
    /// It refuses nothing. If `read` will refuse one of the block's two numbers, or finds the end of the file, the bytes are
    /// enough. So the block's data is asked for only after the checks of its size (CAP-35).
    #[cfg_attr(
        not(any(test, fuzzing)),
        expect(
            dead_code,
            reason = "for the read of a file on a local disk (docs/decisions/0080), which is not written yet"
        )
    )]
    pub(crate) fn needs(&self, file: Window<'_>) -> Option<usize> {
        if self.at_end(&file) {
            return None;
        }
        match self.look(&file) {
            Err(Stop::Needs(end)) => Some(end),
            Ok(()) | Err(Stop::Enough) => None,
        }
    }

    /// Whether all blocks have been passed. A file has at least one, so where the first one is missing, this is not the end:
    /// reading it fails.
    fn at_end(&self, file: &Window<'_>) -> bool {
        self.at.offset >= file.file_length() && self.at.offset != self.first
    }

    fn look(&self, file: &Window<'_>) -> Result<(), Stop> {
        let end = file.file_length();
        let (count, size_offset) = file.long(self.at.offset, end)?;
        if u64::try_from(count).map_or(true, |count| count > self.limits.max_block_records) {
            return Err(Stop::Enough);
        }
        let (size, data_offset) = file.length(size_offset, end)?;
        if size > self.limits.max_block_bytes {
            return Err(Stop::Enough);
        }
        file.bytes(data_offset, size.saturating_add(SYNC_BYTES), end)?;
        Ok(())
    }

    /// Reads the next block, or returns `None` at the end of the file. It does not move on: until
    /// [`Blocks::pass`] is called, it gives the same block or the same error again.
    ///
    /// If the window is not the whole file, it has to hold what [`Blocks::needs`] asked for.
    pub(crate) fn read<'b>(
        &'b mut self,
        file: Window<'b>,
    ) -> Result<Option<Block<'b>>, DecodeError> {
        let Position {
            offset,
            decompressed,
        } = self.at;
        if self.at_end(&file) {
            return Ok(None);
        }
        let mut cursor = file.cursor(offset);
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
                after.decompressed = decompressed.saturating_add(limits::to_u64(data.len()));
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

    fn read_count(&self, cursor: &mut Cursor<'_>) -> Result<u64, DecodeError> {
        let offset = cursor.pos();
        let count = cursor.read_long("block record count")?;
        if count < 0 {
            return Err(DecodeError::NegativeBlockCount { offset, count });
        }
        let count = count.cast_unsigned();
        let limit = self.limits.max_block_records;
        if count > limit {
            return Err(DecodeError::LimitExceeded {
                offset,
                limit: CaptureLimitName::BlockRecords,
                value: limit,
            });
        }
        Ok(count)
    }

    fn read_size(&self, cursor: &mut Cursor<'_>) -> Result<usize, DecodeError> {
        let offset = cursor.pos();
        let size = cursor.read_len("block data")?;
        let limit = self.limits.max_block_bytes;
        if size > limit {
            return Err(DecodeError::LimitExceeded {
                offset,
                limit: CaptureLimitName::BlockBytes,
                value: limits::to_u64(limit),
            });
        }
        Ok(size)
    }

    /// Decompresses a block whose stored bytes start at `offset`. The smaller of the two limits names the error: the
    /// block's own, or what the whole file has left. If they are equal, it is the block's.
    fn inflate(&mut self, stored: &[u8], offset: usize) -> Result<&[u8], DecodeError> {
        let Limits {
            max_decompressed_block_bytes,
            max_decompressed_file_bytes,
            ..
        } = self.limits;
        let mut limit = max_decompressed_block_bytes.get();
        let mut over = (
            CaptureLimitName::DecompressedBlockBytes,
            limits::to_u64(limit),
        );
        let left = max_decompressed_file_bytes.saturating_sub(self.at.decompressed);
        let left = usize::try_from(left).unwrap_or(usize::MAX);
        if left < limit {
            limit = left;
            over = (
                CaptureLimitName::DecompressedFileBytes,
                max_decompressed_file_bytes,
            );
        }
        self.inflater
            .inflate(stored, limit)
            .map_err(|error| match error {
                InflateError::Corrupt => DecodeError::DeflateCorrupt { offset },
                InflateError::TrailingData => DecodeError::DeflateTrailingData { offset },
                InflateError::OverLimit => DecodeError::LimitExceeded {
                    offset,
                    limit: over.0,
                    value: over.1,
                },
                InflateError::Allocation(bytes) => DecodeError::AllocationFailed { offset, bytes },
            })
    }
}

/// Checks a block's record count against its decompressed data. `offset` is where the block starts.
fn check_count(count: u64, available: usize, offset: usize) -> Result<(), DecodeError> {
    if count > limits::to_u64(available / MIN_RECORD_BYTES) {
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
