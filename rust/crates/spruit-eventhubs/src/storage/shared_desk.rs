//! The token desk with its lock, as the requests of a hub and the run of a fetch share it.

use std::sync::{Mutex, MutexGuard, PoisonError};

use tokio::sync::{oneshot, watch};
use tokio::time::Instant;

use super::token_desk::{Answer, Delivery, Look, Reply, TokenDesk};
use crate::date_clock::DateClock;

/// The way of an answer to one that waits. It waits in a task of Spruit's own, so to wake it runs none of the program's code.
pub(super) type Way = oneshot::Sender<Answer>;

impl Reply for Way {
    fn send(self, answer: Answer) {
        // If it is gone, the answer goes here.
        drop(Self::send(self, answer));
    }

    fn is_gone(&self) -> bool {
        self.is_closed()
    }
}

pub(super) struct SharedDesk {
    desk: Mutex<TokenDesk<Way>>,
    since_1970: DateClock,
    /// Who waits has changed, or until when. Each run has a receiver of its own, so an old one takes no news from a newer one.
    changes: watch::Sender<()>,
}

impl SharedDesk {
    pub(super) fn new(since_1970: DateClock) -> Self {
        Self {
            desk: Mutex::default(),
            since_1970,
            changes: watch::Sender::new(()),
        }
    }

    /// One step, with one look at the clocks. In every way out of it, also by a panic, its answers go out once the lock is free.
    pub(super) fn step<T>(
        &self,
        step: impl FnOnce(&mut TokenDesk<Way>, Look, &mut Delivery<Way>) -> T,
    ) -> T {
        self.step_without_date(|desk, out| {
            let look = Look {
                now: Instant::now(),
                since_1970: (self.since_1970)(),
            };
            step(desk, look, out)
        })
    }

    /// The same for a step that must not ask the machine's clock, since that can be what is broken.
    pub(super) fn step_without_date<T>(
        &self,
        step: impl FnOnce(&mut TokenDesk<Way>, &mut Delivery<Way>) -> T,
    ) -> T {
        // It is dropped after the guard.
        let mut out = Delivery::default();
        let mut desk = self.desk();
        step(&mut desk, &mut out)
    }

    /// Tells the runs to look again. Not under the lock.
    pub(super) fn has_changed(&self) {
        self.changes.send_replace(());
    }

    pub(super) fn changes(&self) -> watch::Receiver<()> {
        self.changes.subscribe()
    }

    #[cfg(test)]
    pub(super) fn is_locked(&self) -> bool {
        // One that a panic has left behind is free.
        matches!(
            self.desk.try_lock(),
            Err(std::sync::TryLockError::WouldBlock)
        )
    }

    /// A step that has panicked leaves the fetch on the desk or takes it whole, so the desk is used on.
    fn desk(&self) -> MutexGuard<'_, TokenDesk<Way>> {
        self.desk.lock().unwrap_or_else(PoisonError::into_inner)
    }
}
