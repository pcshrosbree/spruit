//! Why a read ends before its end.

use crate::capture::CaptureFormatError;

/// Why a read gives no more events. There can be more reasons later.
#[derive(Debug, thiserror::Error)]
#[non_exhaustive]
pub enum ReadError {
    /// A Capture file cannot be read, or not to its end. The same bytes fail again.
    #[error(transparent)]
    Capture(CaptureFormatError),
    /// There was not enough memory for the next events. The file need not be at fault, so another try can succeed.
    /// This error does not name the last event that came out.
    #[error("there is not enough memory for the next events")]
    OutOfMemory,
}
