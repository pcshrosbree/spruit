// Adapted from miniz_oxide (https://github.com/Frommi/miniz_oxide), commit
// 760072554b0e80efc832a681e3affba1e652a030, file miniz_oxide/src/shared.rs.
// Changed for Spruit: only the two items that the decompressor uses are kept.
// MIT OR Apache-2.0. Copyright lines and licence text: THIRD-PARTY-NOTICES.md in this crate.

pub const HUFFMAN_LENGTH_ORDER: [u8; 19] = [
    16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
];

pub fn update_adler32(adler: u32, data: &[u8]) -> u32 {
    let mut hash = adler2::Adler32::from_checksum(adler);
    hash.write_slice(data);
    hash.checksum()
}
