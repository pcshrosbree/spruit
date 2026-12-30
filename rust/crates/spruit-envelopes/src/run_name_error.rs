//! The error of a new run that gets no name.

use std::error::Error;
use std::fmt;

/// There was no usable name for a new run. Nothing was sent, and nothing has changed. It has two causes:
///
/// - The operating system gave no random bits.
/// - The bits are the name of an earlier run that the new one has to name. By chance, that is next to impossible, so the source of the
///   bits is most likely broken.
///
/// [`source`](Error::source) says what the system answered, or that something unexpected happened.
#[derive(Debug)]
pub struct RunNameError(getrandom::Error);

impl RunNameError {
    /// No `From` does this, since a program would see that, and the crate that gives the bits is no part of the public interface:
    ///
    /// ```compile_fail,E0277
    /// use spruit_envelopes::RunNameError;
    /// let error = RunNameError::from(getrandom::Error::UNSUPPORTED);
    /// ```
    ///
    /// That fails for this reason and not for a name, since this compiles:
    ///
    /// ```
    /// use spruit_envelopes::RunNameError;
    /// let error: Option<RunNameError> = None;
    /// let inside = getrandom::Error::UNSUPPORTED;
    /// ```
    pub(crate) fn new(error: getrandom::Error) -> Self {
        Self(error)
    }

    /// For a source that gave 128 bits that a run has already.
    pub(crate) fn for_a_repeated_name() -> Self {
        Self(getrandom::Error::UNEXPECTED)
    }
}

impl fmt::Display for RunNameError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("there was no usable name for a new run")
    }
}

impl Error for RunNameError {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        Some(&self.0)
    }
}
