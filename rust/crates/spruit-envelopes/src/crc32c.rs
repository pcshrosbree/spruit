//! The CRC-32C of ENV-5: the checksum with the Castagnoli polynomial, as in RFC 3720, section 12.1.

/// The polynomial 0x1EDC6F41 with its bits in reverse order, since the checksum takes the lowest bit of each byte first.
const POLYNOMIAL: u32 = 0x82F6_3B78;

/// The remainder of each byte, so that a byte takes one step and not eight.
static REMAINDERS: [u32; 256] = remainders();

#[expect(
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "it runs when the crate is compiled, and a fault would stop that"
)]
const fn remainders() -> [u32; 256] {
    let mut table = [0; 256];
    let mut byte: u32 = 0;
    while byte < 256 {
        let mut rest = byte;
        let mut bit = 0;
        while bit < u8::BITS {
            let is_odd = rest & 1 == 1;
            rest >>= 1;
            if is_odd {
                rest ^= POLYNOMIAL;
            }
            bit += 1;
        }
        table[byte as usize] = rest;
        byte += 1;
    }
    table
}

/// A checksum over bytes that come piece by piece.
pub(crate) struct Crc32c(u32);

impl Crc32c {
    pub(crate) fn new() -> Self {
        Self(u32::MAX)
    }

    pub(crate) fn add(&mut self, bytes: &[u8]) {
        for byte in bytes {
            let [lowest, ..] = self.0.to_le_bytes();
            #[expect(
                clippy::indexing_slicing,
                reason = "a byte is always a place in a table of 256"
            )]
            let remainder = REMAINDERS[usize::from(lowest ^ byte)];
            self.0 = (self.0 >> u8::BITS) ^ remainder;
        }
    }

    pub(crate) fn value(&self) -> u32 {
        !self.0
    }
}

#[cfg(test)]
#[allow(
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    reason = "the numbers are the test's own"
)]
pub(crate) mod tests;
