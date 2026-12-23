//! A container file's block framing, shared by the specialised and the generic reader: each
//! block's record count, size, data and sync marker, and its decompression, all under [`Limits`].

use std::ops::Range;

use flate2::Decompress;

use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::header::{Codec, Header, SYNC_BYTES};
use crate::inflate::{InflateError, inflate};
use crate::limits::Limits;

/// Reads a file's blocks one at a time, after its header.
#[derive(Debug)]
pub(crate) struct BlockFraming<'f> {
    input: &'f [u8],
    /// Where the first block starts.
    first: usize,
    pos: usize,
    codec: Codec,
    sync: [u8; SYNC_BYTES],
    limits: Limits,
    decompress: Option<Decompress>,
    scratch: Vec<u8>,
    decompressed_total: u64,
    /// Where the last block's data is: in the file, or the first bytes of `scratch`.
    current: Current,
}

#[derive(Debug, Clone)]
enum Current {
    Stored(Range<usize>),
    Inflated(usize),
}

/// The framing of one block, whose data [`BlockFraming::data`] then gives.
#[derive(Debug, Clone, Copy)]
pub(crate) struct BlockInfo {
    /// Where the block starts in the file.
    pub(crate) offset: usize,
    /// The number of records it claims.
    pub(crate) count: u64,
}

impl<'f> BlockFraming<'f> {
    pub(crate) fn new(input: &'f [u8], header: &Header<'f>, limits: Limits) -> Self {
        Self {
            input,
            first: header.end,
            pos: header.end,
            codec: header.codec,
            sync: header.sync,
            limits,
            decompress: None,
            scratch: Vec::new(),
            decompressed_total: 0,
            current: Current::Stored(0..0),
        }
    }

    pub(crate) fn codec(&self) -> Codec {
        self.codec
    }

    pub(crate) fn limits(&self) -> &Limits {
        &self.limits
    }

    /// Reads and checks the next block's framing and decompresses its data, or returns `None`
    /// at the end of the file. A file must have at least one block, though it may have no records:
    /// one that ends after its header may have been cut there. A block that claims more than [`Limits::max_block_records`] is
    /// refused before its data is read. `min_record_bytes` is the fewest bytes one record can
    /// take; a block that claims more records than its data could hold is refused, unless it is
    /// 0, when only the limit bounds the count. A block of no records must have no data.
    pub(crate) fn next(
        &mut self,
        min_record_bytes: usize,
    ) -> Result<Option<BlockInfo>, DecodeError> {
        // guard: no-blocks. At the first block, the read below finds the end of the file.
        if self.pos >= self.input.len() && self.pos != self.first {
            return Ok(None);
        }
        let offset = self.pos;
        let mut cursor = Cursor::at(self.input, offset);
        let count = read_count(&mut cursor, offset, self.limits.max_block_records)?;
        let stored = self.read_stored(&mut cursor, offset)?;
        let sync = cursor.take_array::<SYNC_BYTES>("block sync marker")?;
        // guard: sync-marker
        if sync != self.sync {
            return Err(DecodeError::BadSyncMarker { offset });
        }
        self.pos = cursor.pos();
        self.current = match self.codec {
            Codec::Null => Current::Stored(stored),
            Codec::Deflate => Current::Inflated(self.inflate_block(stored, offset)?),
        };
        let data_bytes = self.data().len();
        check_count(count, data_bytes, min_record_bytes, offset)?;
        // guard: empty-block-data
        if count == 0 && data_bytes > 0 {
            return Err(DecodeError::BlockTrailingBytes {
                offset,
                extra: data_bytes,
            });
        }
        Ok(Some(BlockInfo { offset, count }))
    }

    /// The data of the block [`BlockFraming::next`] last returned, decompressed.
    pub(crate) fn data(&self) -> &[u8] {
        let data = match &self.current {
            Current::Stored(range) => self.input.get(range.clone()),
            Current::Inflated(len) => self.scratch.get(..*len),
        };
        data.unwrap_or_default()
    }

    /// Reads the block's size and returns where its stored bytes are in the file.
    fn read_stored(
        &self,
        cursor: &mut Cursor<'f>,
        offset: usize,
    ) -> Result<Range<usize>, DecodeError> {
        let size = cursor.read_len("block size")?;
        // guard: block-too-large
        if size > self.limits.max_block_bytes {
            return Err(DecodeError::BlockTooLarge {
                offset,
                size: u64::try_from(size).unwrap_or(u64::MAX),
                limit: self.limits.max_block_bytes,
            });
        }
        let start = cursor.pos();
        cursor.take(size, "block data")?;
        Ok(start..cursor.pos())
    }

    /// Inflates the block stored at `stored` into `scratch`, and returns its decompressed size.
    fn inflate_block(&mut self, stored: Range<usize>, offset: usize) -> Result<usize, DecodeError> {
        let input: &'f [u8] = self.input;
        let stored = input.get(stored).unwrap_or_default();
        let budget = self.limits.max_file_decompressed_bytes;
        let budget_left = budget.saturating_sub(self.decompressed_total);
        // guard: compression-ratio
        let ratio_limit = stored
            .len()
            .saturating_mul(self.limits.max_compression_ratio);
        // guard: file-budget
        let budget_limit = usize::try_from(budget_left).unwrap_or(usize::MAX);
        // The smallest bound applies, and names the error if the block exceeds it.
        let bounds = [
            (self.limits.max_decompressed_block_bytes, Bound::Block),
            (ratio_limit, Bound::Ratio),
            (budget_limit, Bound::Budget),
        ];
        let (limit, bound) = bounds
            .into_iter()
            .min_by_key(|&(limit, _)| limit)
            .unwrap_or((0, Bound::Block));
        let decompress = self
            .decompress
            .get_or_insert_with(|| Decompress::new(false));
        let produced =
            inflate(decompress, stored, &mut self.scratch, limit).map_err(|error| match error {
                InflateError::Corrupt => DecodeError::DeflateCorrupt { offset },
                InflateError::Truncated => DecodeError::DeflateTruncated { offset },
                InflateError::TrailingData(extra) => {
                    DecodeError::DeflateTrailingData { offset, extra }
                }
                InflateError::OverLimit => bound.error(offset, &self.limits),
                InflateError::Allocation(bytes) => DecodeError::AllocationFailed { offset, bytes },
            })?;
        let produced_total = u64::try_from(produced).unwrap_or(u64::MAX);
        self.decompressed_total = self.decompressed_total.saturating_add(produced_total);
        Ok(produced)
    }
}

/// Which bound limited a block's decompression.
#[derive(Debug, Clone, Copy)]
enum Bound {
    Block,
    Ratio,
    Budget,
}

impl Bound {
    fn error(self, offset: usize, limits: &Limits) -> DecodeError {
        match self {
            Self::Block => DecodeError::DecompressedTooLarge {
                offset,
                limit: limits.max_decompressed_block_bytes,
            },
            Self::Ratio => DecodeError::CompressionRatioExceeded {
                offset,
                ratio: limits.max_compression_ratio,
            },
            Self::Budget => DecodeError::FileBudgetExceeded {
                offset,
                limit: limits.max_file_decompressed_bytes,
            },
        }
    }
}

/// Reads a block's record count, which must be zero or more and at most `max_records`.
fn read_count(
    cursor: &mut Cursor<'_>,
    offset: usize,
    max_records: u64,
) -> Result<u64, DecodeError> {
    let count = cursor.read_long("block record count")?;
    // guard: negative-block-count
    if count < 0 {
        return Err(DecodeError::NegativeBlockCount { offset, count });
    }
    let count = count.cast_unsigned();
    // guard: block-records-limit
    if count > max_records {
        return Err(DecodeError::BlockTooManyRecords {
            offset,
            count,
            limit: max_records,
        });
    }
    Ok(count)
}

fn check_count(
    count: u64,
    data_bytes: usize,
    min_record_bytes: usize,
    offset: usize,
) -> Result<(), DecodeError> {
    let Some(fits) = data_bytes.checked_div(min_record_bytes) else {
        // A record can take no bytes: no bound from the data, only `max_block_records`.
        return Ok(());
    };
    let fits = u64::try_from(fits).unwrap_or(u64::MAX);
    // guard: block-count-exceeds-data
    if count > fits {
        return Err(DecodeError::BlockCountExceedsData {
            offset,
            count,
            data_bytes,
        });
    }
    Ok(())
}
