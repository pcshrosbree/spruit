//! A short text of a length that is known when the crate is compiled.

/// A text of `N` characters of ASCII. It is kept in place, so that making one takes no memory from the heap.
///
/// Only the two functions here fill it. Digits are always ASCII, and so are the pieces that this crate joins.
pub(crate) struct ShortText<const N: usize>([u8; N]);

impl<const N: usize> ShortText<N> {
    /// Digits from the last one to the first, each as its value from 0 to 15.
    pub(crate) fn from_last(mut next_digit: impl FnMut() -> u8) -> Self {
        let mut bytes = [0; N];
        for byte in bytes.iter_mut().rev() {
            *byte = match next_digit() {
                // The digits stand from 0x30 on, where the lowest four bits are free.
                digit @ 0..=9 => b'0' | digit,
                // The letters follow one another too, and `a` has the value 10.
                digit => digit.wrapping_add(b'a' - 10),
            };
        }
        Self(bytes)
    }

    /// The pieces one after the other. They have `N` characters together.
    pub(crate) fn joined(pieces: &[&str]) -> Self {
        let mut bytes = [0; N];
        let given = pieces.iter().flat_map(|piece| piece.bytes());
        for (byte, given) in bytes.iter_mut().zip(given) {
            *byte = given;
        }
        Self(bytes)
    }

    /// The bytes are ASCII, so they are always a text.
    pub(crate) fn as_str(&self) -> &str {
        str::from_utf8(&self.0).unwrap_or_default()
    }
}
