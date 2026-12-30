//! Those who wait for a task hear of its end, however it ends, and before anything of the task goes.

use std::future;
use std::pin::pin;
use std::sync::mpsc::{Receiver, sync_channel};
use std::sync::{Arc, Mutex};
use std::task::Poll;
use std::time::Duration;

use tokio::runtime::Builder;
use tokio::sync::Notify;
use tokio::task::yield_now;
use tokio::time;

use crate::retry::outermost::{Promise, Promised};
use crate::retry::programs_own::{ProgramsOwn, without_a_place};

/// What has happened, in its order.
type Log = Arc<Mutex<Vec<&'static str>>>;

struct Told(Log);

impl Promise for Told {
    fn was_lost(&mut self) {
        self.0.lock().unwrap().push("lost");
    }

    fn was_at_fault(&mut self) {
        self.0.lock().unwrap().push("at fault");
    }
}

/// Something that the work holds.
struct Held {
    log: Log,
    panics: bool,
}

impl Drop for Held {
    fn drop(&mut self) {
        self.log.lock().unwrap().push("the work goes");
        assert!(!self.panics, "as it goes");
    }
}

fn log() -> (Log, Promised<Told>) {
    let log = Log::default();
    (Arc::clone(&log), Promised::new(Told(Arc::clone(&log))))
}

fn held(log: &Log, panics: bool) -> Held {
    Held {
        log: Arc::clone(log),
        panics,
    }
}

fn all(log: &Log) -> Vec<&'static str> {
    log.lock().unwrap().clone()
}

#[tokio::test]
async fn work_that_is_done_says_nothing() {
    let (log, promised) = log();
    let held = held(&log, false);
    let task = promised.around(async move {
        yield_now().await;
        drop(held);
    });
    tokio::spawn(task).await.unwrap();
    assert_eq!(all(&log), ["the work goes"]);
}

#[tokio::test]
async fn a_panic_is_told_before_the_work_goes() {
    for panics in [false, true] {
        let (log, promised) = log();
        let held = held(&log, panics);
        // It is not a part of the future's own state, so the panic doesn't drop it.
        let mut polls = 0;
        let work = future::poll_fn(move |context| {
            let _held = &held;
            polls += 1;
            assert!(polls < 2, "a mistake");
            context.waker().wake_by_ref();
            Poll::<()>::Pending
        });
        tokio::spawn(promised.around(work)).await.unwrap();
        assert_eq!(all(&log), ["at fault", "the work goes"]);
    }
}

/// The task has let go of something of the program's that found no thread, and then Spruit's code breaks, or the runtime ends.
#[test]
fn what_has_found_no_thread_goes_after_the_end_is_told() {
    for breaks in [true, false] {
        let (log, promised) = log();
        let own = ProgramsOwn::new(held(&log, true));
        let runtime = Builder::new_current_thread().build().unwrap();
        without_a_place(|| {
            runtime.spawn(promised.around(async move {
                drop(own);
                assert!(!breaks, "a mistake");
                future::pending::<()>().await;
            }));
            runtime.block_on(async {
                for _ in 0..10 {
                    yield_now().await;
                }
            });
            drop(runtime);
        });
        let told = if breaks { "at fault" } else { "lost" };
        assert_eq!(all(&log), [told, "the work goes"]);
    }
}

/// The task wakes another one with its last step, on its own thread, and what it leaves blocks that one. The other thread is free, so the other task goes on.
#[test]
fn a_task_that_was_woken_goes_on_while_what_is_left_blocks() {
    /// It goes once the other task has gone on, and says whether that was so.
    struct Waits(Receiver<()>, Arc<Mutex<Option<bool>>>);

    impl Drop for Waits {
        fn drop(&mut self) {
            // Of real time. Whoever isn't held up needs far less.
            let goes_on = self.0.recv_timeout(Duration::from_secs(20)).is_ok();
            *self.1.lock().unwrap() = Some(goes_on);
        }
    }

    let runtime = Builder::new_multi_thread()
        .worker_threads(2)
        .enable_time()
        .build()
        .unwrap();
    let now = Arc::<Notify>::default();
    let (says, hears) = sync_channel(1);
    let waits_now = Arc::<Notify>::default();
    let other = runtime.spawn({
        let (now, waits_now) = (Arc::clone(&now), Arc::clone(&waits_now));
        async move {
            let mut notified = pin!(now.notified());
            future::poll_fn(|context| {
                let polled = notified.as_mut().poll(context);
                if polled.is_pending() {
                    waits_now.notify_one();
                }
                polled
            })
            .await;
            says.send(()).unwrap();
        }
    });
    // It waits, and its thread has time to go to sleep.
    runtime.block_on(async {
        waits_now.notified().await;
        time::sleep(Duration::from_millis(200)).await;
    });
    let went_on = Arc::default();
    let left = Waits(hears, Arc::clone(&went_on));
    let work = future::poll_fn(move |_| {
        let _left = &left;
        now.notify_one();
        Poll::Ready(())
    });
    let (_, promised) = log();
    runtime.block_on(async {
        tokio::spawn(promised.around(work)).await.unwrap();
        other.await.unwrap();
    });
    assert_eq!(*went_on.lock().unwrap(), Some(true));
}

#[test]
fn the_end_of_the_runtime_is_told_before_the_work_goes() {
    for panics in [false, true] {
        let (log, promised) = log();
        let held = held(&log, panics);
        let runtime = Builder::new_current_thread().build().unwrap();
        runtime.spawn(promised.around(async move {
            let _held = held;
            future::pending::<()>().await;
        }));
        runtime.block_on(async {
            for _ in 0..10 {
                yield_now().await;
            }
        });
        assert!(all(&log).is_empty());
        drop(runtime);
        assert_eq!(all(&log), ["lost", "the work goes"]);
    }
}

#[test]
fn a_task_that_was_never_polled_is_lost_too() {
    let (log, promised) = log();
    let held = held(&log, false);
    let runtime = Builder::new_current_thread().build().unwrap();
    runtime.spawn(promised.around(async move {
        let _held = held;
    }));
    drop(runtime);
    assert_eq!(all(&log), ["lost", "the work goes"]);
}

/// Tokio drops at once what it is given when it has ended.
#[test]
fn a_task_for_a_runtime_that_has_ended_is_lost() {
    let (log, promised) = log();
    let runtime = Builder::new_current_thread().build().unwrap();
    let handle = runtime.handle().clone();
    drop(runtime);
    handle.spawn(promised.around(future::pending()));
    assert_eq!(all(&log), ["lost"]);
}

#[test]
fn a_promise_that_no_task_has_got_is_a_fault() {
    let (log, promised) = log();
    drop(promised);
    assert_eq!(all(&log), ["at fault"]);
}
