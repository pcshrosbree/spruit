//! Where the program's side of a receiver and its task meet.

use std::collections::VecDeque;
use std::sync::{Mutex, MutexGuard, PoisonError};
use std::task::{Context, Poll, Waker};

use tokio::sync::Notify;

use crate::live::hub::{Ending, Message};
use crate::live::progress::Progress;

/// See the module. No code of the program's runs while its lock is held.
#[derive(Debug, Default)]
pub(super) struct Desk {
    state: Mutex<State>,
    progress: Progress,
    /// Something is new for the task.
    for_the_task: Notify,
}

#[derive(Debug, Default)]
struct State {
    is_open: bool,
    /// No more than the program has asked for.
    messages: VecDeque<Message>,
    /// Apart from the messages, so that it always has a place. The first one stays.
    ending: Option<Ending>,
    /// So many messages the program has taken.
    taken: u64,
    /// So many it wants altogether, by its last call.
    goal: u64,
    is_left: bool,
    waits: Option<Waker>,
}

/// The program's side.
impl Desk {
    /// An opening that was done in time counts, however late the program looks, also if the receiver has ended since.
    pub(super) fn poll_opening(&self, context: &Context<'_>) -> Poll<Result<(), Ending>> {
        self.looks(context, |state| {
            if state.is_open {
                return Some(Ok(()));
            }
            state.ending.map(Err)
        })
    }

    /// Takes what waits. Only if nothing does, it asks for more, and that is a goal and no addition: a call that is given up and made again asks for
    /// nothing twice. So what waits, and what the hub may still send, are never more than `most` together.
    pub(super) fn poll_receive(
        &self,
        context: &Context<'_>,
        into: &mut VecDeque<Message>,
        most: usize,
    ) -> Poll<Result<(), Ending>> {
        let mut asks_for_more = false;
        let polled = self.looks(context, |state| {
            if !state.messages.is_empty() {
                state.taken = state.taken.saturating_add(number(state.messages.len()));
                into.append(&mut state.messages);
                return Some(Ok(()));
            }
            if let Some(ending) = state.ending {
                return Some(Err(ending));
            }
            let goal = state.taken.saturating_add(number(most));
            asks_for_more = goal != state.goal;
            state.goal = goal;
            None
        });
        if asks_for_more {
            self.for_the_task.notify_one();
        }
        polled
    }

    /// The program wants nothing more.
    pub(super) fn is_left(&self) {
        let waker = {
            let mut state = self.state();
            state.is_left = true;
            state.messages = VecDeque::new();
            state.waits.take()
        };
        // First, since the program's own code runs as the other goes.
        self.for_the_task.notify_one();
        drop(waker);
    }

    fn looks<T>(
        &self,
        context: &Context<'_>,
        look: impl FnOnce(&mut State) -> Option<T>,
    ) -> Poll<T> {
        // The program's own code makes and drops these, so both happen without the lock.
        let waker = context.waker().clone();
        let mut state = self.state();
        let found = look(&mut state);
        let old = if found.is_some() {
            state.waits.take()
        } else {
            state.waits.replace(waker)
        };
        drop(state);
        drop(old);
        found.map_or(Poll::Pending, Poll::Ready)
    }
}

/// The task's side.
impl Desk {
    pub(super) const fn progress(&self) -> &Progress {
        &self.progress
    }

    pub(super) fn opens(&self) {
        self.tells(|state| state.is_open = true);
    }

    pub(super) fn puts(&self, message: Message) {
        self.tells(|state| {
            if !state.is_left {
                state.messages.push_back(message);
            }
        });
    }

    /// The first ending stays.
    pub(super) fn ends(&self, ending: Ending) {
        self.tells(|state| {
            state.ending.get_or_insert(ending);
        });
    }

    /// So many messages the program wants altogether.
    pub(super) fn goal(&self) -> u64 {
        self.state().goal
    }

    pub(super) fn has_been_left(&self) -> bool {
        self.state().is_left
    }

    /// Comes back once something is new. What came before the call counts.
    pub(super) async fn changes(&self) {
        self.for_the_task.notified().await;
    }

    /// Comes back once the program wants nothing more.
    pub(super) async fn has_no_reader(&self) {
        while !self.has_been_left() {
            self.changes().await;
        }
    }

    fn tells(&self, what: impl FnOnce(&mut State)) {
        let waker = {
            let mut state = self.state();
            what(&mut state);
            state.waits.take()
        };
        if let Some(waker) = waker {
            waker.wake();
        }
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

fn number(count: usize) -> u64 {
    u64::try_from(count).unwrap_or(u64::MAX)
}
