//! Raw deflate decompression into a reused buffer, under a size limit.

use std::fmt;

use miniz_oxide::inflate::TINFLStatus;
use miniz_oxide::inflate::core::inflate_flags::TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF;
use miniz_oxide::inflate::core::{self as raw, DecompressorOxide};

/// The first size of the decompression buffer; it doubles from there, up to the limit.
const INITIAL_CAPACITY: usize = 64 * 1024;

/// Why a block could not be inflated.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum InflateError {
    Corrupt,
    Truncated,
    TrailingData(usize),
    OverLimit,
    /// The buffer could not be grown to this many bytes.
    Allocation(usize),
}

/// The decompressor's state, used again for every block. Boxed, because it holds about 10 KB of tables.
#[derive(Default)]
pub(crate) struct Decompressor(Box<DecompressorOxide>);

impl fmt::Debug for Decompressor {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Decompressor").finish_non_exhaustive()
    }
}

/// Inflates `input`, a whole raw deflate stream, into the start of `buf`, and returns how many
/// bytes it produced: the block's data is `buf[..produced]`.
///
/// Fails if the output would exceed `limit` bytes. Each call to the decompressor may write only
/// up to `limit + 1` bytes in all, one more than the limit so that a stream that writes it is known
/// to be over, whatever room the buffer has from earlier blocks. `buf`'s length only grows: new
/// bytes are zeroed once, when it grows, so a reader reusing it allocates and zeroes only when a
/// block is larger than any before it.
///
/// The decompressor writes straight into `buf`, which holds all of the output. So it refuses a
/// distance that reaches before the start of the data; one with a window of its own can read zeros
/// there instead.
pub(crate) fn inflate(
    decompress: &mut Decompressor,
    input: &[u8],
    buf: &mut Vec<u8>,
    limit: usize,
) -> Result<usize, InflateError> {
    decompress.0.init();
    let ceiling = limit.saturating_add(1);
    let mut rest = input;
    let mut produced: usize = 0;
    // Every pass but the last fills the buffer, which then grows up to the ceiling, so the loop ends.
    loop {
        if produced == buf.len() {
            grow(buf, ceiling)?;
        }
        // guard: inflate-output-window
        let end = buf.len().min(ceiling);
        let window = buf.get_mut(..end).ok_or(InflateError::OverLimit)?;
        let (status, read, wrote) = raw::decompress(
            &mut decompress.0,
            rest,
            window,
            produced,
            TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF,
        );
        rest = rest.get(read..).unwrap_or_default();
        produced = produced.saturating_add(wrote);
        // guard: decompressed-limit
        if produced > limit {
            return Err(InflateError::OverLimit);
        }
        match status {
            TINFLStatus::HasMoreOutput => {}
            // guard: deflate-trailing-data
            TINFLStatus::Done if !rest.is_empty() => {
                return Err(InflateError::TrailingData(rest.len()));
            }
            TINFLStatus::Done => return Ok(produced),
            TINFLStatus::FailedCannotMakeProgress | TINFLStatus::NeedsMoreInput => {
                return Err(InflateError::Truncated);
            }
            _ => return Err(InflateError::Corrupt),
        }
    }
}

/// Doubles `buf`'s length, to at most `ceiling` bytes, with fallible allocation.
fn grow(buf: &mut Vec<u8>, ceiling: usize) -> Result<(), InflateError> {
    let target = buf
        .len()
        .saturating_mul(2)
        .max(INITIAL_CAPACITY)
        .min(ceiling);
    buf.try_reserve_exact(target.saturating_sub(buf.len()))
        .map_err(|_| InflateError::Allocation(target))?;
    buf.resize(target, 0);
    Ok(())
}

#[cfg(test)]
mod tests {
    use std::io::Write as _;

    use flate2::write::DeflateEncoder;

    use super::{Decompressor, InflateError, inflate};

    fn deflate(data: &[u8]) -> Vec<u8> {
        let mut encoder = DeflateEncoder::new(Vec::new(), flate2::Compression::default());
        encoder.write_all(data).unwrap();
        encoder.finish().unwrap()
    }

    /// A buffer grown by a large block must not let a later block with a small allowance write
    /// past that allowance: the output produced is checked, not only the error.
    #[test]
    fn a_grown_buffer_does_not_widen_a_smaller_allowance() {
        let stream = deflate(&[7; 200_000]);
        let mut decompress = Decompressor::default();
        let mut buf = Vec::new();
        assert_eq!(
            inflate(&mut decompress, &stream, &mut buf, 1 << 20),
            Ok(200_000)
        );
        assert!(buf.len() >= 200_000, "the first block grew the buffer");
        buf.fill(0);

        assert_eq!(
            inflate(&mut decompress, &stream, &mut buf, 1000),
            Err(InflateError::OverLimit)
        );
        let written = buf.iter().filter(|byte| **byte == 7).count();
        assert!(
            written <= 1001,
            "{written} bytes were produced under an allowance of 1000"
        );
    }
}
