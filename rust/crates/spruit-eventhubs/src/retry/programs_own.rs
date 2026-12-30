//! What belongs to the program and is held by Spruit: its strategy, its credential, and what these leave behind.
//!
//! To drop such a thing runs the program's own code, and that can block or panic. **So it never goes while somebody waits for a task of Spruit's:** as Spruit
//! lets go of it, it is handed to one of tokio's threads for blocking work. A drop that never comes back takes that thread for good.
//!
//! No token of Spruit's own waits with it. What the program keeps in its own things, such as a token inside its credential's future, is out of Spruit's sight.

use std::cell::RefCell;
use std::fmt;
use std::mem;
use std::ops::{Deref, DerefMut};
use std::panic::{self, AssertUnwindSafe};
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};

use tokio::runtime::Handle;

use super::outermost::may_block;

/// How many things can be with tokio's threads at once. Once those threads are all taken, tokio keeps the rest in a queue without a bound of its own.
pub(super) struct Bound {
    most: usize,
    now: AtomicUsize,
}

impl Bound {
    pub(super) const fn new(most: usize) -> Self {
        Self {
            most,
            now: AtomicUsize::new(0),
        }
    }

    #[cfg(test)]
    pub(super) fn now(&self) -> usize {
        self.now.load(Ordering::SeqCst)
    }
}

/// Does this as if things that block had taken all places of the process.
#[cfg(test)]
pub(super) fn without_a_place<T>(does: impl FnOnce() -> T) -> T {
    BOUND.now.fetch_add(BOUND.most, Ordering::SeqCst);
    let done = does();
    BOUND.now.fetch_sub(BOUND.most, Ordering::SeqCst);
    done
}

/// For the whole process. The number is chosen and not measured: far more than ever go at one moment, and few enough to hold.
static BOUND: Bound = Bound::new(32);

/// A thing of the program's, held by Spruit alone.
pub(crate) struct ProgramsOwn<T: Send + 'static>(Option<T>);

/// A strategy or a credential, which Spruit shares among many tasks. The program can have shares of its own. Only the last of Spruit's is handed over, so an
/// ordinary request has nothing to do with that.
pub(crate) struct Shared<D: ?Sized + Send + Sync + 'static>(Arc<ProgramsOwn<Arc<D>>>);

/// Lets go of a thing of the program's. This never panics, also while another panic unwinds.
///
/// Outside a runtime, the thing goes on the spot: then a thread of the program's is here. So it does if the runtime ends and takes no new work, and whoever
/// waits has been told by then. If too many are under way, it stays in the [`Room`] of this task.
pub(super) fn goes_elsewhere(own: impl Send + 'static) {
    goes_within(&BOUND, own);
}

pub(super) fn goes_within(bound: &'static Bound, own: impl Send + 'static) {
    let Ok(runtime) = Handle::try_current() else {
        drop(Content::new(own, None));
        return;
    };
    if bound.now.fetch_add(1, Ordering::Relaxed) >= bound.most {
        bound.now.fetch_sub(1, Ordering::Relaxed);
        stays(Content::new(own, None));
        return;
    }
    let content = Content::new(own, Some(bound));
    // Tokio panics if the system gives it no thread. The content is in its queue then, and goes with the runtime at the latest.
    quietly(|| drop(runtime.spawn_blocking(|| drop(content))));
}

/// Without a room, it goes on the spot, and the other tasks of this thread can go on meanwhile: this is a task of the program's, which holds an outcome.
fn stays(content: Content<impl Send + 'static>) {
    let mut content = Some(content);
    // It fails only as the thread ends.
    let (Ok(()) | Err(_)) = ROOM.try_with(|room| {
        if let Some(room) = &mut *room.borrow_mut()
            && let Some(content) = content.take()
        {
            room.push(Box::new(content));
        }
    });
    if let Some(content) = content {
        quietly(|| may_block(|| drop(content)));
    }
}

/// Goes wherever it is dropped, and no panic gets out. So it is safe in a closure that is never called.
struct Content<T> {
    own: Option<T>,
    /// Where it counts. Its place is given back also if its drop panics.
    bound: Option<&'static Bound>,
}

impl<T> Content<T> {
    fn new(own: T, bound: Option<&'static Bound>) -> Self {
        Self {
            own: Some(own),
            bound,
        }
    }
}

impl<T> Drop for Content<T> {
    fn drop(&mut self) {
        let own = self.own.take();
        quietly(|| drop(own));
        if let Some(bound) = self.bound {
            bound.now.fetch_sub(1, Ordering::Relaxed);
        }
    }
}

thread_local! {
    /// The room of the task that runs on this thread, if it is one of Spruit's.
    static ROOM: RefCell<Option<Vec<Box<dyn Send>>>> = const { RefCell::new(None) };
}

/// Where a task of Spruit's keeps what found no thread, until it has told everybody of its end.
///
/// Five such things at most come here in the life of a task, so it needs no bound of its own: what the strategy has panicked with, twice at most, or the
/// credential's future and its error; the last share of an answer to several; and the last shares of the strategy and of the credential.
#[derive(Default)]
pub(super) struct Room(Vec<Box<dyn Send>>);

impl Room {
    /// Whatever stays here meanwhile comes into this room. The one before it is back afterwards.
    pub(super) fn during<T>(&mut self, does: impl FnOnce() -> T) -> T {
        struct Back<'r>(&'r mut Room, Option<Vec<Box<dyn Send>>>);

        impl Drop for Back<'_> {
            fn drop(&mut self) {
                if let Ok(mine) = ROOM.try_with(|room| room.replace(self.1.take())) {
                    self.0.0 = mine.unwrap_or_default();
                }
            }
        }

        // As a thread ends, a runtime can end with it, after the thread's own values have gone.
        let Ok(before) = ROOM.try_with(|room| room.replace(Some(mem::take(&mut self.0)))) else {
            return does();
        };
        let _back = Back(self, before);
        does()
    }
}

impl fmt::Debug for Room {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.debug_tuple("Room").field(&self.0.len()).finish()
    }
}

/// What it panics with is left alone: to drop that can panic once more.
fn quietly(does: impl FnOnce()) {
    if let Err(panic) = panic::catch_unwind(AssertUnwindSafe(does)) {
        mem::forget(panic);
    }
}

impl<T: Send + 'static> ProgramsOwn<T> {
    pub(crate) fn new(own: T) -> Self {
        Self(Some(own))
    }
}

#[expect(
    clippy::expect_used,
    reason = "it is taken out only as this is dropped"
)]
impl<T: Send + 'static> Deref for ProgramsOwn<T> {
    type Target = T;

    fn deref(&self) -> &T {
        self.0.as_ref().expect("it is there until the drop")
    }
}

#[expect(
    clippy::expect_used,
    reason = "it is taken out only as this is dropped"
)]
impl<T: Send + 'static> DerefMut for ProgramsOwn<T> {
    fn deref_mut(&mut self) -> &mut T {
        self.0.as_mut().expect("it is there until the drop")
    }
}

impl<T: Send + 'static> Drop for ProgramsOwn<T> {
    fn drop(&mut self) {
        if let Some(own) = self.0.take() {
            goes_elsewhere(own);
        }
    }
}

/// Its own text could hold a secret.
impl<T: Send + 'static> fmt::Debug for ProgramsOwn<T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("ProgramsOwn")
    }
}

impl<D: ?Sized + Send + Sync + 'static> Shared<D> {
    pub(crate) fn of(own: Arc<D>) -> Self {
        Self(Arc::new(ProgramsOwn::new(own)))
    }
}

impl<D: ?Sized + Send + Sync + 'static> Clone for Shared<D> {
    fn clone(&self) -> Self {
        Self(Arc::clone(&self.0))
    }
}

impl<D: ?Sized + Send + Sync + 'static> Deref for Shared<D> {
    type Target = D;

    fn deref(&self) -> &D {
        &self.0
    }
}

impl<D: ?Sized + Send + Sync + 'static> fmt::Debug for Shared<D> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("Shared")
    }
}
