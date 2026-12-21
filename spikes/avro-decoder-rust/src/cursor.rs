//! Reads Avro's binary primitives from a borrowed byte slice.

use crate::error::DecodeError;

/// The longest encoding of a 64-bit variable-length integer.
const MAX_VARINT_BYTES: u32 = 10;
/// Bits of value in each byte of a variable-length integer.
const VARINT_BITS: u32 = 7;
const VARINT_CONTINUE: u8 = 0x80;
const VARINT_VALUE: u8 = 0x7f;

/// A position in a borrowed slice. Every read checks the bytes left first, and nothing it returns
/// is copied: strings and byte strings are slices of the input.
#[derive(Debug, Clone)]
pub(crate) struct Cursor<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    pub(crate) fn new(data: &'a [u8]) -> Self {
        Self { data, pos: 0 }
    }

    pub(crate) fn at(data: &'a [u8], pos: usize) -> Self {
        Self { data, pos }
    }

    pub(crate) fn pos(&self) -> usize {
        self.pos
    }

    pub(crate) fn data(&self) -> &'a [u8] {
        self.data
    }

    pub(crate) fn remaining(&self) -> usize {
        self.data.len().saturating_sub(self.pos)
    }

    /// Ends the input at `end`, which must not be past the current end, and returns the input as
    /// it was, for [`Cursor::widen`]. Offsets are unchanged: the input keeps its start.
    pub(crate) fn narrow(&mut self, end: usize) -> &'a [u8] {
        let outer = self.data;
        self.data = outer.get(..end).unwrap_or(outer);
        outer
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
        // guard: cursor-take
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
            // guard: varint-overflow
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
        // guard: negative-length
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
        // guard: length-exceeds-input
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
        // guard: string-utf8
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
        // guard: union-index-range. The one check that `index` names a branch, 0 <= index <
        // branches.len(): the conversion to `u32` refuses a negative index or one past
        // `u32::MAX`, and the lookup refuses one past the union. Converting to `u32`, not
        // straight to `usize`, gives every target the conversion that a 32-bit `usize` needs, so
        // a test on a 64-bit target sees it: an index that a cast would wrap into the union is
        // refused there too. On 32- and 64-bit targets, the `usize` conversion cannot fail.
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

#[cfg(test)]
mod tests {
    use super::Cursor;
    use crate::error::DecodeError;

    /// Nine bytes with the continuation bit set, then `tenth`: the longest encoding of a `long`.
    fn ten_byte_long(tenth: u8) -> Vec<u8> {
        let mut input = vec![0xff; 9];
        input.push(tenth);
        input
    }

    /// The tenth byte holds more than the one bit a 64-bit value has left. Read as a bare `long`,
    /// so that no check of what the value means can be what refuses it.
    #[test]
    fn a_long_that_overflows_in_its_tenth_byte() {
        let input = ten_byte_long(0x02);
        let result = Cursor::new(&input).read_long("long");
        assert!(
            matches!(result, Err(DecodeError::VarintOverflow { offset: 0 })),
            "{result:?}"
        );
    }

    /// The control: one bit in the tenth byte is allowed, and these ten bytes are `i64::MIN`.
    #[test]
    fn a_long_with_one_bit_in_its_tenth_byte() {
        let input = ten_byte_long(0x01);
        let result = Cursor::new(&input).read_long("long");
        assert!(matches!(result, Ok(i64::MIN)), "{result:?}");
    }
}
