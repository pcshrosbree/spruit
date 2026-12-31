//! The parts of a receiver, each by itself.

use std::sync::atomic::AtomicBool;
use std::task::Wake;

use tokio::io::{AsyncReadExt, AsyncWriteExt};

use super::*;
use crate::live::hub_receiver::line::{Broken, Line, Moved};
use crate::live::hub_receiver::renewal::{Due, Renewal};
use crate::live::talk::LARGEST_FRAME;
use crate::live::talk::written::Written;

fn waits<T>(polled: &Poll<T>) -> bool {
    polled.is_pending()
}

fn context() -> Context<'static> {
    Context::from_waker(Waker::noop())
}

#[test]
fn an_opening_that_was_done_counts_after_the_end_too() {
    let desk = Desk::default();
    desk.opens();
    let over = ending(EndingKind::TakenOver, Step::Receiving, None);
    desk.ends(over);
    assert_eq!(desk.poll_opening(&context()), Poll::Ready(Ok(())));
    let polled = desk.poll_receive(&context(), &mut VecDeque::new(), 3);
    assert_eq!(polled, Poll::Ready(Err(over)));
}

#[test]
fn nothing_is_kept_for_a_program_that_has_gone() {
    let desk = Desk::default();
    let message = || Message::of(vec![1]).unwrap();
    desk.puts(message());
    desk.is_left();
    desk.puts(message());
    let polled = desk.poll_receive(&context(), &mut VecDeque::new(), 3);
    assert!(waits(&polled));
}

/// What the program's waker does as it goes is the program's own matter. The task knows of the end before.
#[test]
fn the_task_hears_of_a_drop_before_the_programs_code_runs() {
    struct Looks {
        desk: Arc<Desk>,
        has_heard: Arc<AtomicBool>,
    }
    impl Wake for Looks {
        fn wake(self: Arc<Self>) {
            panic!("nothing has come");
        }
    }
    impl Drop for Looks {
        fn drop(&mut self) {
            let has_heard = pin!(self.desk.changes()).poll(&mut context()).is_ready();
            self.has_heard.store(has_heard, Ordering::Relaxed);
        }
    }
    let desk = Arc::new(Desk::default());
    let has_heard = Arc::new(AtomicBool::new(false));
    let waker = Waker::from(Arc::new(Looks {
        desk: Arc::clone(&desk),
        has_heard: Arc::clone(&has_heard),
    }));
    assert!(waits(&desk.poll_opening(&Context::from_waker(&waker))));
    drop(waker);
    desk.is_left();
    assert!(has_heard.load(Ordering::Relaxed));
}

async fn moves<B: AsyncRead + AsyncWrite + Unpin>(
    line: &mut Line<B>,
) -> Option<Result<Moved, Broken>> {
    looks(pin!(poll_fn(|context| line.poll_moves(context)))).await
}

/// The hub says why it ends, and has gone by the time that a frame of ours is due.
#[tokio::test(start_paused = true)]
async fn a_last_word_is_read_before_a_write_fails() {
    let (ours, mut theirs) = duplex(64);
    let now = Instant::now();
    let mut line = Line::new(ours, now).unwrap();
    line.takes(Written::plain(b"ours"), now);
    theirs.write_all(b"theirs").await.unwrap();
    drop(theirs);
    assert_eq!(moves(&mut line).await, Some(Ok(Moved::Read)));
    assert_eq!(line.came(), b"theirs");
    assert_eq!(moves(&mut line).await, Some(Err(Broken)));
}

/// It has a word to read, but no end. Its first write fails, and then it says nothing more of that.
struct FailsOnce {
    word: &'static [u8],
    has_failed: Arc<AtomicBool>,
}

impl AsyncRead for FailsOnce {
    fn poll_read(
        mut self: Pin<&mut Self>,
        _: &mut Context<'_>,
        room: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        if self.word.is_empty() {
            return Poll::Pending;
        }
        room.put_slice(std::mem::take(&mut self.word));
        Poll::Ready(Ok(()))
    }
}

impl AsyncWrite for FailsOnce {
    fn poll_write(self: Pin<&mut Self>, _: &mut Context<'_>, _: &[u8]) -> Poll<io::Result<usize>> {
        if self.has_failed.swap(true, Ordering::Relaxed) {
            return Poll::Pending;
        }
        Poll::Ready(Err(io::ErrorKind::BrokenPipe.into()))
    }

    fn poll_flush(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
        Poll::Ready(Ok(()))
    }

    fn poll_shutdown(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
        Poll::Ready(Ok(()))
    }
}

#[tokio::test(start_paused = true)]
async fn a_failed_write_is_told_behind_what_was_read() {
    let now = Instant::now();
    let has_failed = Arc::new(AtomicBool::new(false));
    let bytes = FailsOnce {
        word: b"theirs",
        has_failed: Arc::clone(&has_failed),
    };
    let mut line = Line::new(bytes, now).unwrap();
    line.takes(Written::plain(b"ours"), now);
    assert_eq!(moves(&mut line).await, Some(Ok(Moved::Read)));
    // Beside the read, and not only after it.
    assert!(has_failed.load(Ordering::Relaxed));
    assert_eq!(line.came(), b"theirs");
    assert_eq!(moves(&mut line).await, Some(Err(Broken)));
}

/// It says that it has taken nothing of a frame that isn't empty. So it never will.
struct TakesNothing;

impl AsyncRead for TakesNothing {
    fn poll_read(
        self: Pin<&mut Self>,
        _: &mut Context<'_>,
        _: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        Poll::Pending
    }
}

impl AsyncWrite for TakesNothing {
    fn poll_write(self: Pin<&mut Self>, _: &mut Context<'_>, _: &[u8]) -> Poll<io::Result<usize>> {
        Poll::Ready(Ok(0))
    }

    fn poll_flush(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
        Poll::Ready(Ok(()))
    }

    fn poll_shutdown(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<io::Result<()>> {
        Poll::Ready(Ok(()))
    }
}

#[tokio::test(start_paused = true)]
async fn a_connection_that_takes_nothing_is_broken() {
    let now = Instant::now();
    let mut line = Line::new(TakesNothing, now).unwrap();
    line.takes(Written::plain(b"ours"), now);
    assert_eq!(moves(&mut line).await, Some(Err(Broken)));
}

/// A token without an attempt that waits for it isn't kept.
#[tokio::test(start_paused = true)]
async fn a_renewal_keeps_no_token_that_it_has_not_asked_for() {
    let now = Instant::now();
    let mut renewal = Renewal::new(date() + HOUR, now);
    let token = HubToken {
        token: Secret::new("made-up"),
        runs_out: date() + 2 * HOUR,
    };
    renewal.goes_to_the_hub(token);
    assert!(renewal.has_failed(now).is_none());
}

/// There is always something to read, and ours goes out all the same.
#[tokio::test(start_paused = true)]
async fn whoever_never_stops_talking_gets_our_frames_too() {
    let (ours, mut theirs) = duplex(4);
    let mut line = Line::new(ours, Instant::now()).unwrap();
    line.takes(Written::plain(b"ours, all of"), Instant::now());
    let mut taken = [0; 4];
    for part in [b"ours", b", al", b"l of"] {
        passes(MINUTE).await;
        theirs.write_all(b"more").await.unwrap();
        assert_eq!(moves(&mut line).await, Some(Ok(Moved::Read)));
        line.uses(4);
        // Without the clock. If nothing had gone out, this would wait for ever.
        let read = looks(pin!(theirs.read_exact(&mut taken))).await;
        assert!(matches!(read, Some(Ok(4))));
        assert_eq!(&taken, part);
        if !line.is_free() {
            // It counts as progress.
            assert_eq!(line.end_of_the_wait(), Some(Instant::now() + 2 * MINUTE));
        }
    }
    assert!(line.is_free());
}

/// Each byte that the other side takes gives it two minutes more, and a line with nothing to write waits for nobody.
#[tokio::test(start_paused = true)]
async fn only_a_line_with_something_to_write_waits() {
    let (ours, mut theirs) = duplex(4);
    let mut line = Line::new(ours, Instant::now()).unwrap();
    assert_eq!(line.end_of_the_wait(), None);
    passes(HOUR).await;
    line.takes(Written::plain(b"12345678"), Instant::now());
    assert_eq!(line.end_of_the_wait(), Some(Instant::now() + 2 * MINUTE));
    assert_eq!(moves(&mut line).await, Some(Ok(Moved::Wrote)));
    assert_eq!(moves(&mut line).await, None);
    passes(MINUTE).await;
    let mut taken = [0; 4];
    theirs.read_exact(&mut taken).await.unwrap();
    assert_eq!(moves(&mut line).await, Some(Ok(Moved::Wrote)));
    assert_eq!(line.end_of_the_wait(), Some(Instant::now() + 2 * MINUTE));
    while !line.is_done() {
        assert_eq!(moves(&mut line).await, Some(Ok(Moved::Wrote)));
    }
    assert_eq!(line.end_of_the_wait(), None);
}

#[tokio::test(start_paused = true)]
async fn the_largest_frame_has_room() {
    let (ours, mut theirs) = duplex(2 * LARGEST_FRAME);
    theirs.write_all(&vec![7; LARGEST_FRAME]).await.unwrap();
    let mut line = Line::new(ours, Instant::now()).unwrap();
    while line.came().len() < LARGEST_FRAME {
        assert_eq!(moves(&mut line).await, Some(Ok(Moved::Read)));
    }
}

/// Longer than a clock can say.
#[tokio::test(start_paused = true)]
async fn a_token_without_an_end_needs_no_renewal() {
    let now = Instant::now();
    let mut renewal = Renewal::new(Duration::MAX, now);
    assert_eq!(renewal.looks(now, date()), Due::Nothing);
    assert!(renewal.wakes_at(now, date()) > now + HOUR);
}
