//! Decodes Event Hubs Capture files, by the rules in `spec/capture-file.md`.
//!
//! [`header::Header::read`] reads the header and [`schema::identify`] says which of the two expected schemas the file has.
//! [`reader::BlockReader`] then reads the blocks, with both codecs, and the records in them.
//!
//! All input is untrusted. Each length is checked against the bytes that are there before they are taken, and each count
//! before the entries or records that it announces are read. Whatever the bytes are, the result is a value or an error:
//! [`DecodeError`], or [`BlockError`] from the reader of the blocks. Either can be made a [`format_error::Failure`]: the public
//! [`CaptureFormatError`], or a lack of memory. That is for the reader, which is still to come. The code knows nothing of Azure: it is given
//! bytes.
//!
//! [`DecodeError`]: error::DecodeError
//! [`BlockError`]: error::BlockError
#![deny(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::panic_in_result_fn
)]

mod batch;
mod blocks;
mod cursor;
mod error;
mod error_kind;
mod format_error;
mod header;
mod inflate;
mod json;
mod limits;
mod map_blocks;
mod reader;
mod records;
mod schema;

pub use error_kind::CaptureErrorKind;
pub use format_error::CaptureFormatError;
pub use limits::CaptureLimitName;

/// Where the header at the start of `input` ends, if it is sound. Its schema is compared too. For the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn header_end(input: &[u8]) -> Option<usize> {
    let limits = limits::Limits::default();
    let header = header::Header::read(input, &limits).ok()?;
    // Either answer is right for some input, so it is not looked at. What is tested is that nothing panics.
    let _ = schema::identify(header.schema_json, header.schema_offset);
    Some(header.end)
}

/// Reads `input` as a whole file, once with each expected schema, and returns how many events each gave. For the fuzz
/// target.
#[cfg(fuzzing)]
pub(crate) fn count_events(input: &[u8]) -> [usize; 2] {
    // Small enough that a compressed input cannot make a run slow.
    const MAX_BYTES: usize = 1024 * 1024;
    let limits = limits::Limits {
        max_decompressed_block_bytes: MAX_BYTES,
        ..limits::Limits::default()
    };
    [
        records::CaptureSchema::Documented,
        records::CaptureSchema::Observed,
    ]
    .map(|schema| {
        let Ok(header) = header::Header::read(input, &limits) else {
            return 0;
        };
        let mut reader = reader::BlockReader::new(input, &header, schema, limits);
        let mut batch = batch::Batch::new();
        let mut events: usize = 0;
        loop {
            let read = reader.read_block(&mut batch);
            events = events.saturating_add(batch.len());
            match read {
                Ok(true) => {}
                Ok(false) => return events,
                Err(fault) => {
                    assert_eq!(batch.len(), 0);
                    assert_eq!(reader.read_block(&mut batch), Err(fault));
                    assert_eq!(batch.len(), 0);
                    return events;
                }
            }
        }
    })
}

#[cfg(kani)]
#[allow(
    clippy::unwrap_used,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a proof fails by panicking, and Kani checks its indexing and arithmetic too"
)]
mod proofs;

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
