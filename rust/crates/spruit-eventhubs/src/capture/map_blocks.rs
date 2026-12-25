//! The block structure of an Avro map. The header's metadata is one, and so are an event's two sets of
//! properties.
//!
//! A map is a series of blocks, each a `long` count followed by that many entries, ended by a
//! block of count zero. A negative count means its absolute value, followed by the block's size
//! in bytes.

use super::cursor::{Cursor, Outer};
use super::error::DecodeError;
use super::limits::CaptureLimitName;

/// The fewest bytes one map entry can take: a one-byte key length and a one-byte value (a union
/// index or a byte-string length).
pub(super) const MIN_ENTRY_BYTES: usize = 2;

/// Walks a map's block headers, so that the caller reads only keys and values.
///
/// While the cursor is inside a block with a declared size, its input ends at the block's
/// declared end, so an entry cannot be read from the bytes after the block; the block must then
/// end exactly there.
#[derive(Debug)]
pub(crate) struct MapBlocks<'a> {
    entries_left_in_block: u64,
    /// For a block with a declared size: where it ends, and the cursor's input outside it.
    sized: Option<(usize, Outer<'a>)>,
    total: u64,
    limit: CaptureLimitName,
    max_entries: u64,
    finished: bool,
}

impl<'a> MapBlocks<'a> {
    /// A map of at most `max_entries` entries. `limit` is the name of that limit.
    pub(crate) fn new(limit: CaptureLimitName, max_entries: u64) -> Self {
        Self {
            entries_left_in_block: 0,
            sized: None,
            total: 0,
            limit,
            max_entries,
            finished: false,
        }
    }

    /// The entries of the current block that are still to come. The proof of a map's first block needs it to check the
    /// count without reading an entry.
    #[cfg(kani)]
    pub(crate) fn entries_left_in_block(&self) -> u64 {
        self.entries_left_in_block
    }

    /// Moves to the next entry. `Ok(true)` means an entry follows at the cursor; `Ok(false)` means
    /// the map has ended and the cursor is past it.
    pub(crate) fn next_entry(&mut self, cursor: &mut Cursor<'a>) -> Result<bool, DecodeError> {
        if self.finished {
            return Ok(false);
        }
        if self.entries_left_in_block == 0 {
            self.end_sized_block(cursor)?;
            let entries = self.read_block_header(cursor)?;
            if entries == 0 {
                self.finished = true;
                return Ok(false);
            }
            self.entries_left_in_block = entries;
        }
        self.entries_left_in_block = self.entries_left_in_block.saturating_sub(1);
        Ok(true)
    }

    /// Checks that a block with a declared size ended exactly there, and gives the cursor back
    /// its outer input.
    fn end_sized_block(&mut self, cursor: &mut Cursor<'a>) -> Result<(), DecodeError> {
        if let Some((declared_end, outer)) = self.sized.take() {
            if cursor.pos() != declared_end {
                return Err(DecodeError::MapBlockSizeMismatch {
                    offset: cursor.pos(),
                    declared_end,
                });
            }
            cursor.widen(outer);
        }
        Ok(())
    }

    /// Reads one block header and returns its entry count, zero at the end of the map.
    fn read_block_header(&mut self, cursor: &mut Cursor<'a>) -> Result<u64, DecodeError> {
        let offset = cursor.pos();
        let count = cursor.read_long("map block count")?;
        if count == 0 {
            return Ok(0);
        }
        let entries = if count < 0 {
            let Some(entries) = count.checked_neg() else {
                return Err(DecodeError::MapCountOverflow { offset });
            };
            let size = cursor.read_len("map block size")?;
            // Entries, and the count check below, use only the block's
            // declared bytes.
            self.sized = Some(cursor.narrow(size, "map block")?);
            entries
        } else {
            count
        }
        .cast_unsigned();
        self.total = self.total.saturating_add(entries);
        if self.total > self.max_entries {
            return Err(DecodeError::LimitExceeded {
                offset,
                limit: self.limit,
                value: self.max_entries,
            });
        }
        let available = cursor.remaining();
        let fits = u64::try_from(available / MIN_ENTRY_BYTES).unwrap_or(u64::MAX);
        if entries > fits {
            return Err(DecodeError::MapCountExceedsData {
                offset,
                count: entries,
                available,
            });
        }
        Ok(entries)
    }
}
