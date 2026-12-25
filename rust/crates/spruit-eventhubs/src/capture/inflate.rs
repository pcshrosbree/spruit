//! Raw deflate decompression into a buffer that is used again, under a size limit.

use super::miniz::TINFLStatus;
use super::miniz::core::inflate_flags::TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF;
use super::miniz::core::{self as raw, DecompressorOxide};

/// The buffer's first size. It doubles from there, up to the limit.
const FIRST_BUFFER_BYTES: usize = 64 * 1024;

/// Why a block could not be decompressed.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum InflateError {
    /// The bytes are not valid deflate, or end before the stream does.
    #[error("the stream is not valid, or ends too early")]
    Corrupt,
    /// Bytes follow the stream's end.
    #[error("the stream is followed by other bytes")]
    TrailingData,
    /// The stream holds more than the limit.
    #[error("the stream holds more than the limit")]
    OverLimit,
    /// There is no memory for the state, or for a buffer of this many bytes.
    #[error("no memory for {0} bytes")]
    Allocation(usize),
}

/// A decompressor and its buffer, both used again for every block of a file.
///
/// It writes straight into the buffer, which holds all of a block's data. So it refuses a distance that reaches before
/// the start of the data; a decompressor with a window of its own can read zeros there instead.
pub(crate) struct Inflater {
    /// One, or none before the first stream. It holds about 10 KB of tables, whatever the file holds. It is not in a `Box`,
    /// since stable Rust has none that returns an error if there is no memory: the program would abort.
    state: Vec<DecompressorOxide>,
    /// Its length only grows, so bytes are allocated and zeroed only for a block larger than any before it.
    buffer: Vec<u8>,
}

impl Inflater {
    /// Allocates nothing yet, since most files have no compressed block.
    pub(crate) const fn new() -> Self {
        Self {
            state: Vec::new(),
            buffer: Vec::new(),
        }
    }

    /// Decompresses `input`, which must be one whole raw deflate stream, into at most `limit` bytes. They are in this
    /// decompressor's buffer until its next call.
    ///
    /// A stream that is not valid can also go over the limit. Then either error is right (CAP-32).
    pub(crate) fn inflate(&mut self, input: &[u8], limit: usize) -> Result<&[u8], InflateError> {
        let Self { state, buffer } = self;
        let state = ready(state)?;
        state.init();
        // One byte more than the limit, so that a stream that writes it is known to be over. The buffer can be larger
        // than that from an earlier block, and must not raise this block's limit.
        let ceiling = limit.saturating_add(1);
        let mut rest = input;
        let mut written: usize = 0;
        // Every pass but the last fills the buffer, which then grows up to the ceiling, so the loop ends.
        loop {
            if written == buffer.len() {
                grow(buffer, ceiling)?;
            }
            let end = buffer.len().min(ceiling);
            let room = buffer.get_mut(..end).ok_or(InflateError::OverLimit)?;
            let (status, read, wrote) = raw::decompress(
                state,
                rest,
                room,
                written,
                TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF,
            );
            rest = rest.get(read..).unwrap_or_default();
            written = written.saturating_add(wrote);
            match status {
                _ if written > limit => return Err(InflateError::OverLimit),
                TINFLStatus::HasMoreOutput => {}
                TINFLStatus::Done if rest.is_empty() => {
                    return buffer.get(..written).ok_or(InflateError::OverLimit);
                }
                TINFLStatus::Done => return Err(InflateError::TrailingData),
                // Not valid, or no more bytes to read.
                TINFLStatus::Failed
                | TINFLStatus::FailedCannotMakeProgress
                | TINFLStatus::NeedsMoreInput
                | TINFLStatus::BadParam
                | TINFLStatus::Adler32Mismatch => return Err(InflateError::Corrupt),
            }
        }
    }

    /// The whole buffer, with what earlier streams left in it.
    #[cfg(test)]
    pub(crate) fn buffer(&self) -> &[u8] {
        &self.buffer
    }

    /// The room for the state, and the state in it. It has none before the first stream.
    #[cfg(test)]
    pub(crate) fn state(&self) -> &Vec<DecompressorOxide> {
        &self.state
    }
}

/// The state, which is made for the first stream and then used again.
fn ready(state: &mut Vec<DecompressorOxide>) -> Result<&mut DecompressorOxide, InflateError> {
    let no_memory = InflateError::Allocation(size_of::<DecompressorOxide>());
    if state.is_empty() {
        state.try_reserve_exact(1).map_err(|_| no_memory)?;
        state.push(DecompressorOxide::default());
    }
    state.first_mut().ok_or(no_memory)
}

/// Doubles the buffer, up to `ceiling` bytes.
fn grow(buffer: &mut Vec<u8>, ceiling: usize) -> Result<(), InflateError> {
    let target = buffer
        .len()
        .saturating_mul(2)
        .clamp(FIRST_BUFFER_BYTES.min(ceiling), ceiling);
    let more = target.saturating_sub(buffer.len());
    buffer
        .try_reserve_exact(more)
        .map_err(|_| InflateError::Allocation(target))?;
    buffer.resize(target, 0);
    Ok(())
}
