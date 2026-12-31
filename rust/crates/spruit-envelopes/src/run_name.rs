//! The name of a run.

use std::fmt;

use crate::digits;
#[cfg(feature = "numbering")]
use crate::run_name_error::RunNameError;
use crate::short_text::ShortText;

/// How many digits a name has as a text.
pub(crate) const DIGITS: usize = 32;

/// The name of a run, which is one stretch of numbers from 1 on. It has 128 bits.
///
/// It prints as 32 hexadecimal digits in small letters, as it stands in the event.
///
/// # As a key
///
/// An honest sender takes a name at random, but a stranger can choose the names, and can invent as many as it likes. If a name is the
/// key of a [`HashMap`](std::collections::HashMap), keep the map's standard hasher. With a hasher that has no secret, a stranger can choose names that all land in the same
/// place and make the map slow. And set a limit for the number of runs that your program remembers.
#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub struct RunName(u128);

impl RunName {
    /// The name that a text gives, if it has the form of one.
    pub(crate) fn from_text(text: &str) -> Option<Self> {
        if text.len() != DIGITS {
            return None;
        }
        digits::small_hexadecimal(text).map(Self)
    }

    /// 128 random bits from the operating system, and from nowhere else: if it gives none, there is no name.
    #[cfg(feature = "numbering")]
    pub(crate) fn random() -> Result<Self, RunNameError> {
        let mut bytes = [0; 16];
        getrandom::fill(&mut bytes).map_err(RunNameError::new)?;
        Ok(Self(u128::from_ne_bytes(bytes)))
    }

    /// One byte for each two digits, from left to right.
    #[cfg(test)]
    pub(crate) fn to_bytes(self) -> [u8; 16] {
        self.0.to_be_bytes()
    }

    /// The text that stands in the event, made without the heap.
    pub(crate) fn to_text(self) -> ShortText<DIGITS> {
        digits::to_small_hexadecimal(self.0)
    }
}

impl fmt::Display for RunName {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{:0DIGITS$x}", self.0)
    }
}

impl fmt::Debug for RunName {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "RunName({self})")
    }
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::string_slice,
    reason = "a test reports failure by panicking"
)]
mod tests;
