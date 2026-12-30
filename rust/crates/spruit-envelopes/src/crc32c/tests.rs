//! The checksum, against values that others published and against the definition, one bit at a time.

use proptest::prelude::*;

use super::Crc32c;

/// The checksum by its definition, without a table. It shares nothing with the product.
pub(crate) fn bit_by_bit(bytes: &[u8]) -> u32 {
    const HIGHEST_FIRST: u32 = 0x1EDC_6F41;
    let mut rest = u32::MAX;
    for byte in bytes {
        for place in 0..8 {
            let bit = u32::from(byte >> place & 1);
            let is_over = rest >> 31 != bit;
            rest <<= 1;
            if is_over {
                rest ^= HIGHEST_FIRST;
            }
        }
    }
    (!rest).reverse_bits()
}

fn checksum(bytes: &[u8]) -> u32 {
    let mut crc = Crc32c::new();
    crc.add(bytes);
    crc.value()
}

#[test]
fn the_nine_digits_give_the_value_of_the_page() {
    assert_eq!(checksum(b"123456789"), 0xE306_9283);
}

/// Appendix B.4 of RFC 3720 shows each value as four bytes, the lowest first.
#[test]
fn the_examples_of_the_rfc_give_its_values() {
    let rising: Vec<u8> = (0..32).collect();
    let falling: Vec<u8> = (0..32).rev().collect();
    assert_eq!(checksum(&[0; 32]).to_le_bytes(), [0xaa, 0x36, 0x91, 0x8a]);
    assert_eq!(
        checksum(&[0xff; 32]).to_le_bytes(),
        [0x43, 0xab, 0xa8, 0x62]
    );
    assert_eq!(checksum(&rising).to_le_bytes(), [0x4e, 0x79, 0xdd, 0x46]);
    assert_eq!(checksum(&falling).to_le_bytes(), [0x5c, 0xdb, 0x3f, 0x11]);
}

#[test]
fn no_bytes_give_zero() {
    assert_eq!(checksum(&[]), 0);
}

#[test]
fn each_single_byte_gives_what_the_definition_says() {
    for byte in 0..=u8::MAX {
        assert_eq!(checksum(&[byte]), bit_by_bit(&[byte]), "{byte}");
    }
}

proptest! {
    /// The table and a border between two pieces change nothing. Random bytes bring many states and entries of the table together.
    /// Two pieces of 0 to 299 random bytes each.
    #[test]
    fn bytes_in_two_pieces_give_what_the_definition_says(
        first in prop::collection::vec(any::<u8>(), 0..300),
        second in prop::collection::vec(any::<u8>(), 0..300),
    ) {
        let mut crc = Crc32c::new();
        crc.add(&first);
        crc.add(&second);
        prop_assert_eq!(crc.value(), bit_by_bit(&[first, second].concat()));
    }
}
