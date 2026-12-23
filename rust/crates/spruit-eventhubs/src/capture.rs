//! Decodes Event Hubs Capture files, by the rules in `spec/capture-file.md`.
//!
//! Written so far: Avro's basic values, the blocks of a map, and the file's header. Blocks, records and the
//! comparison of schemas follow.
//!
//! All input is untrusted. Each length and count is checked against the bytes that are there before
//! the data that it announces is read, and whatever the bytes are, the result is a value or a [`DecodeError`]. The code knows
//! nothing of Azure: it is given bytes.
//!
//! [`DecodeError`]: error::DecodeError
#![deny(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::panic_in_result_fn
)]

mod cursor;
mod error;
mod header;
mod limits;
mod map_blocks;

/// Where the header at the start of `input` ends, if it is sound. For the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn header_end(input: &[u8]) -> Option<usize> {
    let limits = limits::Limits::default();
    header::Header::read(input, &limits)
        .ok()
        .map(|header| header.end)
}

#[cfg(test)]
#[allow(
    clippy::expect_used,
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
