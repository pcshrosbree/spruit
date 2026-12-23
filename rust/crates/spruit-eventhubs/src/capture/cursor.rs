//! Reads Avro's binary primitives from a borrowed byte slice.

use super::error::DecodeError;

/// The longest encoding of a 64-bit variable-length integer.
const MAX_VARINT_BYTES: u32 = 10;
/// Bits of value in each byte of a variable-length integer.
const VARINT_BITS: u32 = 7;
const VARINT_CONTINUE: u8 = 0x80;
const VARINT_VALUE: u8 = 0x7f;

/// A position in a borrowed slice. Every read checks the bytes left first, and nothing
/// is allocated: strings and byte strings borrow from the input, and numbers are copied out of it.
#[derive(Debug)]
pub(crate) struct Cursor<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    pub(crate) fn new(data: &'a [u8]) -> Self {
        Self::at(data, 0)
    }

    /// A cursor that starts at `pos`, and counts its offsets from the start of `data`.
    pub(crate) fn at(data: &'a [u8], pos: usize) -> Self {
        Self { data, pos }
    }

    pub(crate) fn pos(&self) -> usize {
        self.pos
    }

    pub(crate) fn remaining(&self) -> usize {
        self.data.len().saturating_sub(self.pos)
    }

    /// Ends the input after the next `length` bytes. Returns that end, and the input as it was, for
    /// [`Cursor::widen`]. Offsets are unchanged: the input keeps its start.
    pub(crate) fn narrow(
        &mut self,
        length: usize,
        what: &'static str,
    ) -> Result<(usize, &'a [u8]), DecodeError> {
        let outer = self.data;
        let narrowed = self
            .pos
            .checked_add(length)
            .and_then(|end| Some((end, outer.get(..end)?)));
        let (end, inner) = narrowed.ok_or_else(|| self.truncated(self.pos, what))?;
        self.data = inner;
        Ok((end, outer))
    }

    /// Restores the input that [`Cursor::narrow`] returned.
    pub(crate) fn widen(&mut self, outer: &'a [u8]) {
        self.data = outer;
    }

    fn truncated(&self, start: usize, what: &'static str) -> DecodeError {
        DecodeError::Truncated {
            offset: start,
            end: self.data.len(),
            what,
        }
    }

    /// Takes the next `n` bytes.
    pub(crate) fn take(&mut self, n: usize, what: &'static str) -> Result<&'a [u8], DecodeError> {
        let rest = self
            .data
            .get(self.pos..)
            .ok_or_else(|| self.truncated(self.pos, what))?;
        let Some((head, _)) = rest.split_at_checked(n) else {
            return Err(self.truncated(self.pos, what));
        };
        // `head` is within `data`, so the sum is at most `data.len()`.
        self.pos = self.pos.saturating_add(n);
        Ok(head)
    }

    /// Takes the next `N` bytes as an array.
    pub(crate) fn take_array<const N: usize>(
        &mut self,
        what: &'static str,
    ) -> Result<[u8; N], DecodeError> {
        let start = self.pos;
        let bytes = self.take(N, what)?;
        bytes.try_into().map_err(|_| self.truncated(start, what))
    }

    fn next_byte(&mut self, start: usize, what: &'static str) -> Result<u8, DecodeError> {
        let [byte] = self
            .take_array::<1>(what)
            .map_err(|_| self.truncated(start, what))?;
        Ok(byte)
    }

    /// Reads a zigzag-encoded variable-length `long`.
    pub(crate) fn read_long(&mut self, what: &'static str) -> Result<i64, DecodeError> {
        let start = self.pos;
        let mut value: u64 = 0;
        for index in 0..MAX_VARINT_BYTES {
            let byte = self.next_byte(start, what)?;
            if index == MAX_VARINT_BYTES - 1 && byte > 1 {
                return Err(DecodeError::VarintOverflow { offset: start });
            }
            let shift = index.saturating_mul(VARINT_BITS);
            let bits = u64::from(byte & VARINT_VALUE)
                .checked_shl(shift)
                .ok_or(DecodeError::VarintOverflow { offset: start })?;
            value |= bits;
            if byte & VARINT_CONTINUE == 0 {
                return Ok(((value >> 1) ^ (value & 1).wrapping_neg()).cast_signed());
            }
        }
        Err(DecodeError::VarintOverflow { offset: start })
    }

    /// Reads a length: a `long` that must be zero or more and no more than the bytes left.
    pub(crate) fn read_len(&mut self, what: &'static str) -> Result<usize, DecodeError> {
        let offset = self.pos;
        let value = self.read_long(what)?;
        if value < 0 {
            return Err(DecodeError::NegativeLength {
                offset,
                value,
                what,
            });
        }
        let length = value.cast_unsigned();
        let available = self.remaining();
        let too_long = DecodeError::LengthExceedsInput {
            offset,
            length,
            available,
            what,
        };
        let length = usize::try_from(length).map_err(|_| too_long)?;
        if length > available {
            return Err(DecodeError::LengthExceedsInput {
                offset,
                length: value.cast_unsigned(),
                available,
                what,
            });
        }
        Ok(length)
    }

    /// Reads Avro `bytes`.
    pub(crate) fn read_bytes(&mut self, what: &'static str) -> Result<&'a [u8], DecodeError> {
        let length = self.read_len(what)?;
        self.take(length, what)
    }

    /// Reads an Avro `string`, which must be UTF-8.
    pub(crate) fn read_str(&mut self, what: &'static str) -> Result<&'a str, DecodeError> {
        let length = self.read_len(what)?;
        let offset = self.pos;
        let bytes = self.take(length, what)?;
        std::str::from_utf8(bytes).map_err(|_| DecodeError::InvalidUtf8 { offset, what })
    }

    /// Reads an Avro `double`: eight bytes, little-endian.
    pub(crate) fn read_double(&mut self, what: &'static str) -> Result<f64, DecodeError> {
        Ok(f64::from_le_bytes(self.take_array::<8>(what)?))
    }

    /// Reads a union's branch index and returns that branch of `branches`.
    pub(crate) fn read_union<T: Copy>(
        &mut self,
        branches: &[T],
        what: &'static str,
    ) -> Result<T, DecodeError> {
        let offset = self.pos;
        let index = self.read_long(what)?;
        // The conversion refuses a negative index, and one that a 32-bit `usize` would cut down to
        // a branch of the union. Going through `u32` makes a 64-bit target refuse the same ones, so
        // that a test there covers both.
        let branch = u32::try_from(index)
            .ok()
            .and_then(|index| usize::try_from(index).ok())
            .and_then(|index| branches.get(index));
        branch.copied().ok_or(DecodeError::UnionIndexOutOfRange {
            offset,
            index,
            branches: branches.len(),
            what,
        })
    }
}
