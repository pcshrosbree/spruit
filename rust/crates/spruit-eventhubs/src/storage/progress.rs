//! When the requests of a source of files last brought something (decision 0186, point 8).

use std::sync::{Arc, Mutex, PoisonError};

use tokio::time::Instant;

/// One for each source. Each request notes here what it brings, and the source reads it. It wakes nobody.
#[derive(Debug, Clone, Default)]
pub(super) struct Progress(Arc<Mutex<Option<Instant>>>);

impl Progress {
    /// A request has brought what it asked for, or some of a file's bytes that no earlier try of it has brought.
    pub(super) fn is_made(&self) {
        *self.0.lock().unwrap_or_else(PoisonError::into_inner) = Some(Instant::now());
    }

    /// `None` if nothing has come yet.
    pub(super) fn last(&self) -> Option<Instant> {
        *self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }
}
