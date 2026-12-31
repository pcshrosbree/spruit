//! The error of a check that gets no secret key.

use std::error::Error;
use std::fmt;

/// The operating system gave no random bits, so there is no check. [`source`](Error::source) says what the system answered.
///
/// It is made without the key, so it can't show a part of it.
#[derive(Debug)]
pub(in crate::check) struct NoRandomBits(getrandom::Error);

impl NoRandomBits {
    pub(super) fn new(error: getrandom::Error) -> Self {
        Self(error)
    }
}

impl fmt::Display for NoRandomBits {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("the system gave no random bits, which the check for repeated events needs")
    }
}

impl Error for NoRandomBits {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        Some(&self.0)
    }
}
