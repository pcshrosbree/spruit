//! Threads for work that may block, such as asking the system for a name. There is a limit for how many are busy at once.

use std::sync::Arc;

use tokio::sync::Semaphore;
use tokio::task;

/// So many threads. A clone shares them.
#[derive(Clone)]
pub(crate) struct Threads {
    places: Arc<Semaphore>,
}

impl Threads {
    pub(crate) fn new(most: usize) -> Self {
        Self {
            places: Arc::new(Semaphore::new(most)),
        }
    }

    #[cfg(test)]
    pub(crate) fn free(&self) -> usize {
        self.places.available_permits()
    }

    /// No more work begins.
    #[cfg(test)]
    pub(crate) fn close(&self) {
        self.places.close();
    }

    /// Waits for a place first, and the time of whoever calls goes on. `None` if the work has panicked, or the runtime has ended before it began.
    pub(crate) async fn run<T: Send + 'static>(
        &self,
        work: impl FnOnce() -> T + Send + 'static,
    ) -> Option<T> {
        // Only a test closes the semaphore.
        let place = Arc::clone(&self.places).acquire_owned().await.ok()?;
        let work = task::spawn_blocking(move || {
            // Given back when the work is over, and not when nobody waits for it any more.
            let _place = place;
            work()
        });
        work.await.ok()
    }
}
