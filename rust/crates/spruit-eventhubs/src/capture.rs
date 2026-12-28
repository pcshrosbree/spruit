//! Decodes Event Hubs Capture files, by the rules in `spec/capture-file.md`.
//!
//! [`header::Header::read`] reads the header and [`schema::identify`] says which of the two expected schemas the file has.
//! [`reader::BlockReader`] then reads the blocks, with both codecs, and the records in them.
//!
//! All input is untrusted. Each length is checked against the bytes that its input has left before they are taken, and each count
//! before the entries or records that it announces are read. A file can also arrive in pieces: [`window::Window`] is the
//! part that is there, and the decoder says how much more its next step needs. Whatever the bytes are, the result is a value or an error:
//! [`DecodeError`], or [`BlockError`] from the reader of the blocks. Either becomes a [`ReadError`](crate::ReadError) for the program: the public
//! [`CaptureFormatError`], or a lack of memory. The code knows nothing of Azure: it is given bytes.
//!
//! [`DecodeError`]: error::DecodeError
//! [`BlockError`]: error::BlockError

pub(crate) mod batch;
pub(crate) mod blocks;
mod cursor;
pub(crate) mod error;
mod error_kind;
pub(crate) mod error_name;
pub(crate) mod format_error;
pub(crate) mod header;
pub(crate) mod header_needs;
mod inflate;
mod json;
pub(crate) mod limits;
mod map_blocks;
#[expect(
    clippy::allow_attributes_without_reason,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::cast_possible_wrap,
    clippy::cast_sign_loss,
    clippy::disallowed_methods,
    clippy::excessive_nesting,
    clippy::indexing_slicing,
    clippy::manual_is_multiple_of,
    clippy::too_many_lines,
    clippy::unreachable,
    clippy::unwrap_used,
    clippy::wildcard_enum_match_arm,
    reason = "a copy of another project's code, which stays as it was compared with the original on millions of streams (docs/decisions/0046)"
)]
#[cfg_attr(
    not(test),
    expect(
        clippy::wildcard_imports,
        dead_code,
        reason = "as above; neither is reported in a test build"
    )
)]
mod miniz;
#[cfg(any(test, fuzzing))]
#[allow(
    clippy::expect_used,
    clippy::panic,
    clippy::arithmetic_side_effects,
    reason = "no product code: a source that is asked for the wrong bytes reports it by panicking"
)]
mod pieces;
mod property_value;
pub(crate) mod reader;
pub(crate) mod records;
pub(crate) mod schema;
pub(crate) mod window;

pub use error_kind::CaptureErrorKind;
pub use format_error::CaptureFormatError;
pub use limits::CaptureLimitName;
pub use property_value::PropertyValue;

/// Where the header at the start of `input` ends, if it is sound. Its schema is compared too. For the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn header_end(input: &[u8]) -> Option<usize> {
    let limits = limits::Limits::default();
    let read = header::Header::read(window::Window::whole(input), &limits);
    assert_eq!(
        pieces::Pieces::arriving(input, 0).read_header(&limits),
        read
    );
    let header = read.ok()?;
    #[expect(
        clippy::let_underscore_must_use,
        reason = "either answer is right for some input: what is tested is that nothing panics"
    )]
    let _ = schema::identify(header.schema_json, header.schema_offset);
    Some(header.framing.end)
}

/// Reads `input` as a whole file, once with each expected schema, and returns how many events each gave. The same file in
/// pieces has to give the same results and as many events, block by block. For the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn count_events(input: &[u8]) -> [usize; 2] {
    let limits = limits::Limits {
        // For the whole file, and small enough that an input that expands a lot doesn't make a run slow.
        max_decompressed_file_bytes: 1024 * 1024,
        ..limits::Limits::default()
    };
    [
        records::CaptureSchema::Documented,
        records::CaptureSchema::Observed,
    ]
    .map(|schema| {
        let file = window::Window::whole(input);
        let Ok(header) = header::Header::read(file, &limits) else {
            return 0;
        };
        let mut reader = reader::BlockReader::new(header.framing, schema, limits);
        let mut batch = batch::Batch::new();
        let mut events: usize = 0;
        let mut pieces = pieces::Pieces::arriving(input, 0);
        let Ok(other_header) = pieces.read_header(&limits) else {
            panic!("the header in pieces is refused");
        };
        let mut other = reader::BlockReader::new(other_header.framing, schema, limits);
        let mut other_batch = batch::Batch::new();
        loop {
            let read = reader.read_block(file, &mut batch);
            assert_eq!(pieces.read_block(&mut other, &mut other_batch), read);
            assert_eq!(other_batch.len(), batch.len());
            events = events.saturating_add(batch.len());
            match read {
                Ok(true) => {}
                Ok(false) => return events,
                Err(fault) => {
                    assert_eq!(batch.len(), 0);
                    assert_eq!(reader.read_block(file, &mut batch), Err(fault));
                    assert_eq!(batch.len(), 0);
                    return events;
                }
            }
        }
    })
}

/// What a call to [`FuzzDecompressor`] can ask for.
#[cfg(fuzzing)]
pub use miniz::core::inflate_flags as fuzz_inflate_flags;

/// The decompressor alone, one call at a time. For the fuzz targets.
#[cfg(fuzzing)]
#[expect(missing_debug_implementations, reason = "no other build has it")]
#[derive(Default)]
pub struct FuzzDecompressor(Box<miniz::core::DecompressorOxide>);

#[cfg(fuzzing)]
impl FuzzDecompressor {
    /// Starts another stream.
    pub fn init(&mut self) {
        self.0.init();
    }

    /// The status, and how many bytes it read and wrote.
    pub fn step(
        &mut self,
        input: &[u8],
        output: &mut [u8],
        position: usize,
        limit: usize,
        flags: u32,
    ) -> (i8, usize, usize) {
        let (status, read, wrote) =
            miniz::core::decompress_with_limit(&mut self.0, input, output, position, limit, flags);
        (status as i8, read, wrote)
    }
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
pub(crate) mod tests;
