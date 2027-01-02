//! The time that the requests of one search share once one of them has failed (decision 0130, points 8 to 10).

use std::time::Duration;

use tokio::time::Instant;

use crate::storage::partition_files::NotFetched;

/// The time of a search that looks through the files from the last one back. It is told what time it is.
#[derive(Debug)]
pub(crate) struct SharedTime {
    /// That of one request, and as long is the one that they share. `None` for no limit: then the search shares none either.
    limit: Option<Duration>,
    /// The failure that has begun the shared time. A later one doesn't begin it anew.
    begun_by: Option<(Instant, NotFetched)>,
}

impl SharedTime {
    /// For a search in which no request has failed yet.
    pub(crate) fn new(limit: Option<Duration>) -> Self {
        Self {
            limit,
            begun_by: None,
        }
    }

    /// How long the next request may take, with all its tries. `None` for no limit.
    ///
    /// # Errors
    ///
    /// If the shared time is over, the search is, with the error that had begun that time.
    pub(crate) fn for_a_request(&mut self, now: Instant) -> Result<Option<Duration>, NotFetched> {
        let left = self.left(now);
        if left != Some(Duration::ZERO) {
            return Ok(left);
        }
        match self.begun_by.take() {
            Some((_, error)) => Err(error),
            // Each request may take no time at all, and ends by itself.
            None => Ok(left),
        }
    }

    /// A request has failed for good, and the search needed what it was to bring. It is none of the failures that [must be heard](NotFetched::must_be_heard). `Ok` if the search goes on without that. If this isn't the first failure, it comes back.
    ///
    /// # Errors
    ///
    /// If the shared time is over, the search ends with the error that had begun it. Otherwise it ends with this one, if no other try could have helped.
    pub(crate) fn has_failed(
        &mut self,
        error: NotFetched,
        now: Instant,
    ) -> Result<Option<NotFetched>, NotFetched> {
        self.for_a_request(now)?;
        if !error.another_try_could_help() {
            return Err(error);
        }
        if self.begun_by.is_some() {
            return Ok(Some(error));
        }
        self.begun_by = Some((now, error));
        Ok(None)
    }

    /// The failure that has begun the shared time, for a search that ends with it.
    pub(crate) fn take_the_first(&mut self) -> Option<NotFetched> {
        self.begun_by.take().map(|(_, error)| error)
    }

    fn left(&self, now: Instant) -> Option<Duration> {
        let limit = self.limit?;
        let passed = (self.begun_by.as_ref()).map_or(Duration::ZERO, |(begun, _)| {
            now.saturating_duration_since(*begun)
        });
        Some(limit.saturating_sub(passed))
    }
}
