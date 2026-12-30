//! Threads for work that may block: asking the system for a name, and reading the machine's certificates.

use std::sync::Arc;

use tokio::sync::Semaphore;
use tokio::task;

/// So many threads of one connector at most are busy at once. An opening that is given up leaves its work behind, since nothing can end that.
/// Without a bound, a name server that is silent would take a thread with every try.
const MOST_THREADS: usize = 4;

#[derive(Clone)]
pub(super) struct Threads {
    places: Arc<Semaphore>,
}

impl Threads {
    pub(super) fn new() -> Self {
        Self {
            places: Arc::new(Semaphore::new(MOST_THREADS)),
        }
    }

    #[cfg(test)]
    pub(super) fn free(&self) -> usize {
        self.places.available_permits()
    }

    /// No more work begins.
    #[cfg(test)]
    pub(super) fn close(&self) {
        self.places.close();
    }

    /// Waits for a place first, and the time of the opening goes on. `None` if the work has panicked, or the runtime has ended before it began.
    pub(super) async fn run<T: Send + 'static>(
        &self,
        work: impl FnOnce() -> T + Send + 'static,
    ) -> Option<T> {
        // Only a test closes the semaphore.
        let place = Arc::clone(&self.places).acquire_owned().await.ok()?;
        let work = task::spawn_blocking(move || {
            // Given back when the work is over, and not when the opening is given up.
            let _place = place;
            work()
        });
        work.await.ok()
    }
}
