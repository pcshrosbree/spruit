//! The error of a send whose end nobody knows.

use std::error::Error;
use std::fmt;

/// The program's function was called and ended with an error. The hub can have the events or not: *nobody knows*.
///
/// The run is over. Don't send the same batch once more. The program's own error is inside, and [`source`](Error::source) gives it. The texts
/// of this error leave it out, since it can hold what no log should get.
///
/// To pass this on, pass it on as it is, or put it into an error of your own. A caller can then tell it from an error that came before
/// anything was sent.
pub struct NotKnown(Box<dyn Error + Send + Sync>);

impl NotKnown {
    pub(crate) fn new(error: impl Into<Box<dyn Error + Send + Sync>>) -> Self {
        Self(error.into())
    }
}

/// The name alone, without the program's own error.
impl fmt::Debug for NotKnown {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("NotKnown").finish_non_exhaustive()
    }
}

impl fmt::Display for NotKnown {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(
            "the send ended with an error, and it is not known whether the hub has the events",
        )
    }
}

impl Error for NotKnown {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        Some(&*self.0)
    }
}
