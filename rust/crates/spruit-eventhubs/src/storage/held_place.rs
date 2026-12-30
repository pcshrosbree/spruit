//! The place of a request at the fetch of a token, and who can give it back.

use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use tokio::sync::oneshot;

use super::shared_desk::SharedDesk;
use super::token::Mark;
use super::token_desk::{Answer, Asked, Delivery, Member, Need, Own};
use super::token_run::SharedRun;
use crate::retry::clock::TimeLimit;

/// Where a request keeps its place while it waits for a token. What the program holds of the request has it too. So if the program drops that,
/// the place goes in the same step, and not only once the request's own task has run (decision 0126, point 7).
///
/// Each request has a lock of its own here. Whoever holds it may take that of the desk, and never the other way round. Under it, only the desk
/// is asked: nobody is woken, and nothing is dropped that can run the program's code.
#[derive(Debug, Clone, Default)]
pub(crate) struct HeldPlace(Arc<Mutex<Held>>);

#[derive(Default)]
struct Held {
    place: Option<(Arc<SharedDesk>, Member)>,
    /// The program has dropped the request, so it gets no place any more.
    is_dropped: bool,
}

impl std::fmt::Debug for Held {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let member = self.place.as_ref().map(|(_, member)| member);
        formatter.debug_tuple("Held").field(&member).finish()
    }
}

/// What a request gets when it asks the desk through its [`HeldPlace`].
pub(super) enum AskedHere<'h> {
    Has {
        mark: Mark,
        had_run_out: bool,
    },
    TimeIsUp,
    Waits {
        answer: oneshot::Receiver<Answer>,
        /// The fetch is new, and somebody has to carry it out.
        begins: bool,
        keeping: Keeping<'h>,
    },
}

impl HeldPlace {
    /// Asks the desk. If the request has to wait, its place is kept until `keeping` is dropped, or the program drops the request. That comes
    /// either before this or after it. Before, the request gets nothing: `None`.
    ///
    /// If a new fetch begins, `run` learns its number under the desk's lock. So whoever has a share of it can end the fetch from then on.
    pub(super) fn asks(
        &self,
        desk: &Arc<SharedDesk>,
        need: Need,
        own: Option<&Own>,
        limit: TimeLimit,
        run: &SharedRun,
    ) -> Option<AskedHere<'_>> {
        let (way, answer) = oneshot::channel();
        let mut way = Some(way);
        let mut held = self.held();
        if held.is_dropped {
            return None;
        }
        let asked = desk.step(|desk, look, _| {
            let asked = desk.asks(need, own, limit, &mut way, look);
            if let Asked::Begins(member) = &asked {
                run.is_for(member.fetch);
            }
            asked
        });
        let (member, begins) = match asked {
            Asked::Has { mark, had_run_out } => {
                return Some(AskedHere::Has { mark, had_run_out });
            }
            Asked::TimeIsUp => return Some(AskedHere::TimeIsUp),
            Asked::Waits(member) => (member, false),
            Asked::Begins(member) => (member, true),
        };
        // A request waits at one fetch at a time, so there was none.
        held.place = Some((Arc::clone(desk), member));
        Some(AskedHere::Waits {
            answer,
            begins,
            keeping: Keeping(self),
        })
    }

    /// The program has dropped the request.
    pub(crate) fn request_is_dropped(&self) {
        self.gives_back(|held| held.is_dropped = true);
    }

    /// The request leaves the fetch while its own lock is held. So nobody finds the place gone while the fetch still counts it.
    fn gives_back(&self, also: impl FnOnce(&mut Held)) {
        // Both go after the two locks: the first can be the last to hold a panic of the program's.
        let mut out = Delivery::default();
        let left;
        {
            let mut held = self.held();
            also(&mut held);
            left = held.place.take();
            if let Some((desk, member)) = &left {
                desk.step_without_date(|desk, _| desk.leaves(*member, &mut out));
            }
        }
        drop(out);
        if let Some((desk, _)) = left {
            desk.has_changed();
        }
    }

    /// Nothing can panic while it is held but the desk's step, and that leaves nothing half done here.
    fn held(&self) -> MutexGuard<'_, Held> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    #[cfg(test)]
    pub(super) fn is_locked(&self) -> bool {
        matches!(self.0.try_lock(), Err(std::sync::TryLockError::WouldBlock))
    }

    #[cfg(test)]
    pub(super) fn has_a_place(&self) -> bool {
        self.held().place.is_some()
    }
}

/// The request waits as long as this is there.
pub(super) struct Keeping<'h>(&'h HeldPlace);

impl Drop for Keeping<'_> {
    fn drop(&mut self) {
        self.0.gives_back(|_| {});
    }
}
