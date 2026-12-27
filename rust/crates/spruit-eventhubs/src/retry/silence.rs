//! The 30 seconds without a byte after which a try has failed (decision 0093, point 3).

use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::Duration;

use tokio::time::Instant;

use super::RequestKind;
use super::run::passes;

/// So long nothing may come from storage.
const LONGEST_SILENCE: Duration = Duration::from_secs(30);

/// Since when a try has heard nothing. `None` while a token is fetched in the middle of it: that is no silence of storage.
type SilentSince = Option<Instant>;

/// The silence of one try.
#[derive(Debug)]
pub(crate) struct Silence {
    hearing: Hearing,
}

/// What sends a try tells it here what it hears. Once the silence was too long, nothing changes that any more.
#[derive(Debug, Clone)]
pub(crate) struct Hearing {
    since: Arc<Mutex<SilentSince>>,
    /// How long nothing may come.
    longest: Duration,
}

impl Hearing {
    /// Bytes of the answer have come, or the request goes out again with a new token.
    pub(crate) fn begins_anew(&self) {
        let mut since = self.since();
        if !self.is_over(*since) {
            *since = Some(Instant::now());
        }
    }

    /// Nothing more is waited for from storage: the answer is whole, or storage demands a token and the credential is being asked. The
    /// time stands still until [`begins_anew`](Self::begins_anew).
    pub(crate) fn stands_still(&self) {
        let mut since = self.since();
        if !self.is_over(*since) {
            *since = None;
        }
    }

    /// Whether nothing has come for too long, by now. Then the try has failed, whatever comes after it.
    pub(crate) fn was_too_long(&self) -> bool {
        self.is_over(*self.since())
    }

    /// When the last byte came.
    #[cfg(test)]
    pub(crate) fn heard_at(&self) -> Option<Instant> {
        *self.since()
    }

    /// Nothing can panic while it is held, so it is never poisoned.
    fn since(&self) -> MutexGuard<'_, SilentSince> {
        self.since.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn is_over(&self, since: SilentSince) -> bool {
        since.is_some_and(|since| since.elapsed() >= self.longest)
    }
}

impl Silence {
    /// The request goes out now.
    pub(crate) fn of(kind: RequestKind) -> Self {
        let longest = match kind {
            RequestKind::ListFiles | RequestKind::ReadFile => LONGEST_SILENCE,
            // One call of the program's credential. Spruit sees none of its bytes.
            RequestKind::GetToken => Duration::MAX,
        };
        Self {
            hearing: Hearing {
                since: Arc::new(Mutex::new(Some(Instant::now()))),
                longest,
            },
        }
    }

    pub(crate) fn hearing(&self) -> Hearing {
        self.hearing.clone()
    }

    /// Whether nothing has come for too long, by now.
    pub(crate) fn was_too_long(&self) -> bool {
        self.hearing.was_too_long()
    }

    /// Comes back once nothing has come for too long.
    ///
    /// It sleeps until that can be so at the earliest, and looks again then. A byte in between only makes it later, and if the time
    /// stands still now, all of it is left in any case. So nobody has to wake it.
    pub(crate) async fn is_too_long(&self) {
        while !self.was_too_long() {
            // The clock is read while the time is held. Otherwise it could begin anew in between, and this would sleep for too long.
            let since = self.hearing.since().unwrap_or_else(Instant::now);
            passes(since, self.hearing.longest).await;
        }
    }
}
