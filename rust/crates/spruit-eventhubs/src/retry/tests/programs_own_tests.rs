//! What the program's own things do as Spruit lets go of them holds nobody up, and no panic gets out.

use std::panic::{self, AssertUnwindSafe};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::{Receiver, SyncSender as Lets, sync_channel};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use tokio::runtime::{Builder, Runtime};
use tokio::time;

use super::run_tests::Listening;
use crate::retry::RequestKind;
use crate::retry::clock::TimeLimit;
use crate::retry::programs_own::{Bound, ProgramsOwn, Room, Shared, goes_within, without_a_place};
use crate::retry::run::{NotReady, Request, RequestError, Sender, start};
use crate::retry::silence::Hearing;
use crate::retry::steps::{EndReason, TryFailure};

/// Of real time. Whoever isn't held up needs far less.
const LONG_ENOUGH: Duration = Duration::from_secs(20);

/// Counts as it goes, and does what it is told to.
struct Goes {
    count: Arc<AtomicUsize>,
    /// It waits for the other end, or until that is gone.
    blocks: Option<Receiver<()>>,
    panics: bool,
}

impl Goes {
    fn counted_by(count: &Arc<AtomicUsize>) -> Self {
        Self {
            count: Arc::clone(count),
            blocks: None,
            panics: false,
        }
    }

    fn that_blocks(count: &Arc<AtomicUsize>) -> (Self, Lets<()>) {
        let (lets_go, goes_on) = sync_channel(1);
        let mut own = Self::counted_by(count);
        own.blocks = Some(goes_on);
        (own, lets_go)
    }

    fn that_panics(count: &Arc<AtomicUsize>) -> Self {
        let mut own = Self::counted_by(count);
        own.panics = true;
        own
    }
}

impl Drop for Goes {
    fn drop(&mut self) {
        if let Some(goes_on) = &self.blocks {
            let (Ok(()) | Err(_)) = goes_on.recv_timeout(2 * LONG_ENOUGH);
        }
        self.count.fetch_add(1, Ordering::SeqCst);
        if self.panics {
            panic::resume_unwind(Box::new("as it goes"));
        }
    }
}

fn with_threads(count: usize) -> Runtime {
    let mut builder = if count == 1 {
        Builder::new_current_thread()
    } else {
        Builder::new_multi_thread()
    };
    builder.worker_threads(count).enable_time().build().unwrap()
}

/// Does this while a panic unwinds. Gives whether that panic, and no other, has come out.
fn during_a_panic(own: impl Send + 'static, goes: impl FnOnce()) -> bool {
    struct Then<F: FnOnce()>(Option<F>);

    impl<F: FnOnce()> Drop for Then<F> {
        fn drop(&mut self) {
            if let Some(does) = self.0.take() {
                does();
            }
        }
    }

    let own = ProgramsOwn::new(own);
    let came = panic::catch_unwind(AssertUnwindSafe(move || {
        let _own = own;
        let _then = Then(Some(goes));
        panic::resume_unwind(Box::new("the first"));
    }));
    came.is_err_and(|panic| panic.downcast_ref::<&str>() == Some(&"the first"))
}

/// Also on a runtime with one thread.
#[test]
fn a_thing_that_blocks_as_it_goes_does_not_hold_its_task_up() {
    for threads in [1, 2] {
        let runtime = with_threads(threads);
        let count = Arc::default();
        let (own, lets_go) = Goes::that_blocks(&count);
        let own = ProgramsOwn::new(own);
        let ends = runtime.block_on(async {
            let task = tokio::spawn(async move { drop(own) });
            time::timeout(LONG_ENOUGH, task).await
        });
        assert!(ends.is_ok(), "{threads}");
        assert_eq!(count.load(Ordering::SeqCst), 0, "it still blocks");
        drop(lets_go);
        // The end of the runtime waits for it.
        drop(runtime);
        assert_eq!(count.load(Ordering::SeqCst), 1);
    }
}

#[test]
fn outside_a_runtime_a_thing_goes_on_the_spot() {
    let count = Arc::default();
    drop(ProgramsOwn::new(Goes::that_panics(&count)));
    assert_eq!(count.load(Ordering::SeqCst), 1);
    assert!(during_a_panic(Goes::that_panics(&count), || {}));
    assert_eq!(count.load(Ordering::SeqCst), 2);
}

/// All of Spruit's shares together hold one of the program's. So a request that ends hands nothing over, as long as there is another share.
#[test]
fn only_the_last_of_spruits_shares_hands_over() {
    let runtime = with_threads(1);
    let _guard = runtime.enter();
    let count = Arc::default();
    let own = Arc::new(Mutex::new(Goes::counted_by(&count)));
    let first = Shared::of(Arc::clone(&own));
    let second = first.clone();
    assert_eq!(Arc::strong_count(&own), 2);
    drop(own);
    without_a_place(|| {
        let mut room = Room::default();
        room.during(|| drop(first));
        drop(room);
        assert_eq!(count.load(Ordering::SeqCst), 0);
        let mut room = Room::default();
        room.during(|| drop(second));
        assert_eq!(count.load(Ordering::SeqCst), 0);
        drop(room);
        assert_eq!(count.load(Ordering::SeqCst), 1);
    });
}

/// Nobody can have so large a stack, so tokio gets no thread, and panics. That stays inside.
#[cfg(target_os = "linux")]
#[test]
fn without_a_thread_a_thing_goes_with_the_runtime() {
    let mut builder = Builder::new_current_thread();
    let runtime = builder.thread_stack_size(1 << 60).build().unwrap();
    let count = Arc::default();
    runtime.block_on(async {
        drop(ProgramsOwn::new(Goes::that_panics(&count)));
        assert!(during_a_panic(Goes::that_panics(&count), || {}));
    });
    drop(runtime);
    assert_eq!(count.load(Ordering::SeqCst), 2);
}

/// If it kept it, a program whose things panic would use the bound up for good.
#[test]
fn a_thing_that_panics_gives_its_place_back() {
    static BOUND: Bound = Bound::new(1);
    let count = Arc::default();
    for _ in 0..3 {
        let runtime = with_threads(1);
        runtime.block_on(async { goes_within(&BOUND, Goes::that_panics(&count)) });
        drop(runtime);
        assert_eq!(BOUND.now(), 0);
    }
    assert_eq!(count.load(Ordering::SeqCst), 3);
}

/// The bound is reached by one that blocks. In a task of Spruit's, the next one stays until the task lets go of its room.
#[test]
fn what_finds_no_place_stays_in_the_room_of_its_task() {
    static BOUND: Bound = Bound::new(1);
    let runtime = with_threads(1);
    let count = Arc::default();
    let (first, lets_go) = Goes::that_blocks(&Arc::default());
    let mut room = Room::default();
    runtime.block_on(async {
        room.during(|| {
            goes_within(&BOUND, first);
            goes_within(&BOUND, Goes::that_panics(&count));
        });
    });
    assert_eq!(count.load(Ordering::SeqCst), 0);
    drop(room);
    assert_eq!(count.load(Ordering::SeqCst), 1);
    assert_eq!(BOUND.now(), 1);
    drop(lets_go);
}

/// The program's code can run a runtime of its own inside a call of Spruit's, with other tasks of Spruit's in it. Each task has its own room all the same.
#[test]
fn a_room_inside_another_one_leaves_that_as_it_was() {
    let runtime = with_threads(1);
    let _guard = runtime.enter();
    let (inner_count, outer_count) = (Arc::default(), Arc::default());
    without_a_place(|| {
        let (mut outer, mut inner) = (Room::default(), Room::default());
        outer.during(|| {
            inner.during(|| drop(ProgramsOwn::new(Goes::counted_by(&inner_count))));
            drop(ProgramsOwn::new(Goes::counted_by(&outer_count)));
        });
        assert_eq!(outer_count.load(Ordering::SeqCst), 0);
        drop(outer);
        assert_eq!(outer_count.load(Ordering::SeqCst), 1);
        assert_eq!(inner_count.load(Ordering::SeqCst), 0);
        drop(inner);
        assert_eq!(inner_count.load(Ordering::SeqCst), 1);
    });
}

/// The same in a task of the program's, which has no room. On a runtime with one thread, tokio's handover isn't there to be asked for.
#[test]
fn what_finds_neither_a_place_nor_a_room_goes_on_the_spot() {
    static BOUND: Bound = Bound::new(1);
    for threads in [1, 2] {
        let runtime = with_threads(threads);
        let count = Arc::<AtomicUsize>::default();
        let (first, lets_go) = Goes::that_blocks(&Arc::default());
        let (one, other) = (Goes::that_panics(&count), Goes::that_panics(&count));
        let task = runtime.spawn(async move {
            goes_within(&BOUND, first);
            goes_within(&BOUND, one);
            during_a_panic((), || goes_within(&BOUND, other))
        });
        assert!(runtime.block_on(task).unwrap());
        assert_eq!(count.load(Ordering::SeqCst), 2, "{threads}");
        drop(lets_go);
    }
}

/// Its limit is over, and it still has something of the program's in its hand.
struct IsTooLate(Option<Goes>);

impl Sender for IsTooLate {
    type Answer = ();

    async fn prepare(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        drop(self.0.take().map(ProgramsOwn::new));
        Err(NotReady::TimeIsUp)
    }

    async fn renew(&mut self, _limit: TimeLimit) -> Result<(), NotReady> {
        Ok(())
    }

    async fn send(&mut self, _hearing: Hearing) -> Result<(), TryFailure> {
        Ok(())
    }
}

/// A request ends on time while what it has let go of blocks, whether that has found a thread or not (decision 0126, points 7 and 10).
#[test]
fn a_request_ends_on_time_while_what_it_has_let_go_of_blocks() {
    for has_a_place in [true, false] {
        let runtime = with_threads(2);
        let count = Arc::default();
        let (own, lets_go) = Goes::that_blocks(&count);
        let request = Request {
            number: 1,
            kind: RequestKind::ReadFile,
            limit: Some(Duration::from_secs(60)),
        };
        let ends = || {
            runtime.block_on(async {
                let sender = IsTooLate(Some(own));
                let strategy = Arc::new(Listening::default());
                let started = start(request, Shared::of(strategy), Arc::default(), sender);
                let mut running = started.unwrap();
                time::timeout(LONG_ENOUGH, running.outcome()).await
            })
        };
        let outcome = if has_a_place {
            ends()
        } else {
            without_a_place(ends)
        };
        let Ok(Err(RequestError::Ended { end, .. })) = outcome else {
            panic!("{has_a_place}: {outcome:?}")
        };
        assert_eq!(end.reason, EndReason::TimeIsUp);
        assert_eq!(count.load(Ordering::SeqCst), 0, "it still blocks");
        drop(lets_go);
    }
}
