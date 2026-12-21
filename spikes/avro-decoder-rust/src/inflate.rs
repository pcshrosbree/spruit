//! Raw deflate decompression into a reused buffer, under a size limit.

use flate2::{Decompress, FlushDecompress, Status};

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

/// Inflates `input`, a whole raw deflate stream, into the start of `buf`, and returns how many
/// bytes it produced: the block's data is `buf[..produced]`.
///
/// Fails if the output would exceed `limit` bytes. Each call to the decompressor may write only
/// up to `limit + 1` bytes in all, one more than the limit so that a stream that writes it is known
/// to be over, whatever room the buffer has from earlier blocks. `buf`'s length only grows: new
/// bytes are zeroed once, when it grows, so a reader reusing it allocates and zeroes only when a
/// block is larger than any before it.
pub(crate) fn inflate(
    decompress: &mut Decompress,
    input: &[u8],
    buf: &mut Vec<u8>,
    limit: usize,
) -> Result<usize, InflateError> {
    decompress.reset(false);
    let ceiling = limit.saturating_add(1);
    let mut produced: usize = 0;
    // A call that makes progress consumes input or produces output, so no stream needs more calls
    // than this. The bound turns a stall the guard below misses into an error, not a hang.
    let max_calls = input.len().saturating_add(ceiling).saturating_add(1);
    for _ in 0..max_calls {
        if produced == buf.len() {
            grow(buf, ceiling)?;
        }
        // guard: inflate-output-window
        let end = buf.len().min(ceiling);
        // `produced` is below `end`: it is at most `limit` here, and `buf` was grown past it.
        let window = buf.get_mut(produced..end).ok_or(InflateError::OverLimit)?;
        let (in_before, out_before) = (decompress.total_in(), decompress.total_out());
        let rest = input
            .get(total(in_before)?..)
            .ok_or(InflateError::Corrupt)?;
        let status = decompress
            .decompress(rest, window, FlushDecompress::None)
            .map_err(|_| InflateError::Corrupt)?;
        let read = decompress.total_in().saturating_sub(in_before);
        let wrote = total(decompress.total_out().saturating_sub(out_before))?;
        produced = produced.saturating_add(wrote);
        // guard: decompressed-limit
        if produced > limit {
            return Err(InflateError::OverLimit);
        }
        if status == Status::StreamEnd {
            let extra = input.len().saturating_sub(total(decompress.total_in())?);
            // guard: deflate-trailing-data
            if extra > 0 {
                return Err(InflateError::TrailingData(extra));
            }
            return Ok(produced);
        }
        // guard: inflate-stalled. With room left in the window, a call that makes no progress
        // means the input ran out before the stream's end.
        if read == 0 && wrote == 0 {
            return Err(InflateError::Truncated);
        }
    }
    Err(InflateError::Corrupt)
}

fn total(count: u64) -> Result<usize, InflateError> {
    usize::try_from(count).map_err(|_| InflateError::Corrupt)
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

    use flate2::Decompress;
    use flate2::write::DeflateEncoder;

    use super::{InflateError, inflate};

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
        let mut decompress = Decompress::new(false);
        let mut buf = Vec::new();
        assert_eq!(
            inflate(&mut decompress, &stream, &mut buf, 1 << 20),
            Ok(200_000)
        );
        assert!(buf.len() >= 200_000, "the first block grew the buffer");

        assert_eq!(
            inflate(&mut decompress, &stream, &mut buf, 1000),
            Err(InflateError::OverLimit)
        );
        assert!(
            decompress.total_out() <= 1001,
            "{} bytes were produced under an allowance of 1000",
            decompress.total_out()
        );
    }
}
