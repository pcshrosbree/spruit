//! The error of a run that a program wanted to end.

use std::error::Error;
use std::fmt;

use crate::not_known::NotKnown;
use crate::run_name_error::RunNameError;

/// Why [`EventNumbering::end_run`](crate::EventNumbering::end_run) has no good end.
///
/// It has the message and the [`source`](Error::source) of the error inside.
#[derive(Debug)]
pub enum EndRunError {
    /// The closing event would have begun a new run, and there was no name for it. Nothing was sent, and nothing has changed.
    NoRunName(RunNameError),
    /// The program's function was called and ended with an error. Nobody knows whether the hub has the closing event. The run is over.
    NotKnown(NotKnown),
}

impl fmt::Display for EndRunError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::NoRunName(error) => error.fmt(f),
            Self::NotKnown(error) => error.fmt(f),
        }
    }
}

impl Error for EndRunError {
    fn source(&self) -> Option<&(dyn Error + 'static)> {
        match self {
            Self::NoRunName(error) => error.source(),
            Self::NotKnown(error) => error.source(),
        }
    }
}
