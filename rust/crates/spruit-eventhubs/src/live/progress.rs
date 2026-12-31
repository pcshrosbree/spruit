//! How far the way to a hub has got.

use std::sync::{Mutex, MutexGuard, PoisonError};

use super::hub::{Condition, ConnectionNumber, Ending, EndingKind, Step};

/// The step at which a receiver is, and its connection. It outlives whoever makes the steps, so an ending can name both even if a time limit or
/// the end of the runtime has cut that short.
#[derive(Debug)]
pub(crate) struct Progress(Mutex<(Step, Option<ConnectionNumber>)>);

/// It begins with a token from the credential, which counts as part of the login.
impl Default for Progress {
    fn default() -> Self {
        Self(Mutex::new((Step::SigningIn, None)))
    }
}

impl Progress {
    pub(crate) fn is_at(&self, step: Step) {
        self.now().0 = step;
    }

    pub(crate) fn has_connected(&self, number: ConnectionNumber) {
        self.now().1 = Some(number);
    }

    /// An ending at this point.
    pub(crate) fn ending(&self, kind: EndingKind, condition: Option<Condition>) -> Ending {
        let (step, connection) = *self.now();
        Ending {
            kind,
            step,
            condition,
            connection,
        }
    }

    fn now(&self) -> MutexGuard<'_, (Step, Option<ConnectionNumber>)> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }
}
