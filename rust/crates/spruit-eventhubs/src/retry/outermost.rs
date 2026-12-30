//! The outermost layer of each task that Spruit starts for storage. Whatever becomes of the task, those who wait for it hear of its end.

use std::future::Future;
use std::pin::Pin;
use std::task::{Context, Poll};

use tokio::runtime::{Handle, RuntimeFlavor};
use tokio::task;

use super::programs_own::Room;
use super::run::caught;

/// Runs code of the program's, which can block this thread, in a task that Spruit has started. If the runtime has several threads, all other tasks can
/// go on meanwhile: that is what tokio says of [`task::block_in_place`]. Without it, one that this task has woken just before can be bound to
/// this thread, and stands still with it although other threads are free.
///
/// Not for a drop that a runtime makes as it ends, nor for a task of the program's: tokio can refuse it there with a panic.
pub(crate) fn may_block<T>(call: impl FnOnce() -> T) -> T {
    let runtime = Handle::try_current();
    if runtime.is_ok_and(|runtime| runtime.runtime_flavor() == RuntimeFlavor::MultiThread) {
        task::block_in_place(call)
    } else {
        call()
    }
}

/// What those who wait are told if the task doesn't get to its end.
///
/// Neither may wait for anything or call the program's code: the task's work is still there, and it goes only after this. So does the promise.
pub(crate) trait Promise: Send + 'static {
    /// The runtime has dropped the task, since it ends.
    fn was_lost(&mut self);

    /// Code of Spruit's own has panicked in the task, or the task was never begun.
    fn was_at_fault(&mut self);
}

/// A promise that was not given to a task yet. If it never is, Spruit is at fault.
#[derive(Debug)]
pub(crate) struct Promised<P: Promise>(Option<P>);

/// The work of a task with the promise around it.
///
/// The work tells of its own end. So once it is done, the promise goes without a word.
///
/// If an `async` block panics, what it holds in its own variables goes at once, before this layer hears of the panic. So what calls the program as it goes,
/// such as a call of `ended` that is owed, has to be kept outside such a block.
#[derive(Debug)]
pub(crate) struct Outermost<W, P: Promise> {
    /// `None` once it is over.
    work: Option<Pin<Box<W>>>,
    promise: Option<P>,
    room: Room,
}

impl<P: Promise> Promised<P> {
    pub(crate) fn new(promise: P) -> Self {
        Self(Some(promise))
    }

    /// From here on, the task has it, also before it is polled for the first time.
    pub(crate) fn around<W>(mut self, work: W) -> Outermost<W, P> {
        Outermost {
            work: Some(Box::pin(work)),
            promise: self.0.take(),
            room: Room::default(),
        }
    }
}

impl<P: Promise> Drop for Promised<P> {
    fn drop(&mut self) {
        if let Some(mut promise) = self.0.take() {
            promise.was_at_fault();
        }
    }
}

impl<W, P: Promise> Outermost<W, P> {
    /// What the two hold can call the program as it goes, and that can panic. Each share of the work goes here, also the last one. What has found no thread
    /// goes last.
    fn lets_go(&mut self) {
        let work = self.work.take();
        let promise = self.promise.take();
        self.room.during(|| {
            drop(caught(move || drop(work)));
            drop(caught(move || drop(promise)));
        });
        self.room = Room::default();
    }
}

/// The promise is moved, and never pinned.
impl<W, P: Promise> Unpin for Outermost<W, P> {}

impl<W: Future<Output = ()>, P: Promise> Future for Outermost<W, P> {
    type Output = ();

    fn poll(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<()> {
        let this = &mut *self;
        let Some(work) = &mut this.work else {
            return Poll::Ready(());
        };
        let polled = this.room.during(|| caught(|| work.as_mut().poll(context)));
        if matches!(polled, Ok(Poll::Pending)) {
            return Poll::Pending;
        }
        if let (Err(_), Some(promise)) = (&polled, &mut this.promise) {
            promise.was_at_fault();
        }
        // Everybody has been told by now, so nothing here can hold anybody up.
        may_block(|| {
            drop(polled);
            self.lets_go();
        });
        Poll::Ready(())
    }
}

impl<W, P: Promise> Drop for Outermost<W, P> {
    /// If the work is over, nothing is left here.
    fn drop(&mut self) {
        if let Some(promise) = &mut self.promise {
            promise.was_lost();
        }
        self.lets_go();
    }
}
