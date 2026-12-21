//! The block structure of an Avro map, shared by the header's metadata and the property maps.
//!
//! A map is a series of blocks, each a `long` count followed by that many entries, ended by a
//! block of count zero. A negative count means its absolute value, followed by the block's size
//! in bytes.

use crate::cursor::Cursor;
use crate::error::DecodeError;

/// The fewest bytes one map entry can take: a one-byte key length and a one-byte value (a union
/// index or a byte-string length).
const MIN_ENTRY_BYTES: usize = 2;

/// Walks a map's block headers, so that the caller reads only keys and values.
///
/// While the cursor is inside a block with a declared size, its input ends at the block's
/// declared end, so an entry cannot be read from the bytes after the block; the block must then
/// end exactly there.
#[derive(Debug, Clone)]
pub(crate) struct MapBlocks<'a> {
    entries_left_in_block: u64,
    /// For a block with a declared size: where it ends, and the cursor's input outside it.
    sized: Option<(usize, &'a [u8])>,
    total: u64,
    max_entries: u64,
    finished: bool,
}

impl<'a> MapBlocks<'a> {
    pub(crate) fn new(max_entries: u64) -> Self {
        Self {
            entries_left_in_block: 0,
            sized: None,
            total: 0,
            max_entries,
            finished: false,
        }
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
            // guard: map-block-size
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
            // guard: map-count-overflow
            let Some(entries) = count.checked_neg() else {
                return Err(DecodeError::MapCountOverflow { offset });
            };
            let size = cursor.read_len("map block size")?;
            // `read_len` checked that `size` bytes remain, so this cannot overflow.
            let declared_end = cursor.pos().saturating_add(size);
            // guard: map-block-bound. Entries, and the count check below, use only the block's
            // declared bytes.
            let outer = cursor.narrow(declared_end);
            self.sized = Some((declared_end, outer));
            entries
        } else {
            count
        }
        .cast_unsigned();
        self.total = self.total.saturating_add(entries);
        // guard: map-too-large
        if self.total > self.max_entries {
            return Err(DecodeError::MapTooLarge {
                offset,
                limit: self.max_entries,
            });
        }
        let available = cursor.remaining();
        let fits = u64::try_from(available / MIN_ENTRY_BYTES).unwrap_or(u64::MAX);
        // guard: map-count-exceeds-data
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

#[cfg(test)]
mod tests {
    use super::MapBlocks;
    use crate::cursor::Cursor;
    use crate::error::DecodeError;

    /// The bytes the sized block below declares: at most seven entries fit.
    const DECLARED: usize = 14;
    /// Input after the declared bytes, in which ten more entries would fit.
    const AFTER: usize = 100;

    /// A sized map block claims ten entries in 14 declared bytes, and the input goes on for 100
    /// bytes more. The count check must use only the declared bytes. The input holds nothing but
    /// the block header and zeros, and the error comes from reading the header, before any entry,
    /// so no other check is reached.
    #[test]
    fn a_sized_block_count_is_checked_against_its_declared_size() {
        // The block's count, -10, and its size, 14, zigzag-encoded.
        let mut input = vec![19, 28];
        input.resize(2 + DECLARED + AFTER, 0);
        let mut cursor = Cursor::new(&input);
        let result = MapBlocks::new(u64::MAX).next_entry(&mut cursor);
        assert!(
            matches!(
                result,
                Err(DecodeError::MapCountExceedsData {
                    offset: 0,
                    count: 10,
                    available: DECLARED,
                })
            ),
            "{result:?}"
        );
    }
}
