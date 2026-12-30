//! The bytes of one connection, both ways at once.

use std::pin::Pin;
use std::task::{Context, Poll, ready};
use std::time::Duration;

use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};
use tokio::time::Instant;

use crate::live::talk::LARGEST_FRAME;
use crate::live::talk::written::Written;

/// If the other side takes no byte of ours for so long, the connection counts as broken, whatever it sends itself.
const LONGEST_WAIT: Duration = Duration::from_secs(120);

/// The connection is at its end, or it failed.
#[derive(Debug, PartialEq, Eq)]
pub(super) struct Broken;

/// What has moved.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Moved {
    /// Something new has come.
    Read,
    /// The other side has taken something.
    Wrote,
}

/// All that is half done stands here and not in a future, so to give up a wait loses nothing.
pub(super) struct Line<B> {
    bytes: B,
    /// It has the size of the largest frame, and never grows. So a whole frame always fits.
    buffer: Vec<u8>,
    /// So much of it has come and wasn't used yet.
    filled: usize,
    /// The frame that goes out. The next one waits until this one has gone whole.
    out: Option<Written>,
    /// So many of its bytes have gone.
    gone: usize,
    is_to_flush: bool,
    /// A write has failed beside a read. It is told once there is nothing more to read.
    has_failed: bool,
    /// Since when it has been waiting for the other side to take something.
    waits_since: Instant,
}

impl<B: AsyncRead + AsyncWrite + Unpin> Line<B> {
    /// `None` if there is no memory for the buffer.
    pub(super) fn new(bytes: B, now: Instant) -> Option<Self> {
        let mut buffer = Vec::new();
        buffer.try_reserve_exact(LARGEST_FRAME).ok()?;
        buffer.resize(LARGEST_FRAME, 0);
        Some(Self {
            bytes,
            buffer,
            filled: 0,
            out: None,
            gone: 0,
            is_to_flush: false,
            has_failed: false,
            waits_since: now,
        })
    }

    /// Whether the next frame can go.
    pub(super) const fn is_free(&self) -> bool {
        self.out.is_none()
    }

    /// Whether all has gone.
    pub(super) const fn is_done(&self) -> bool {
        self.is_free() && !self.is_to_flush
    }

    pub(super) fn takes(&mut self, frame: Written, now: Instant) {
        if self.is_done() {
            self.waits_since = now;
        }
        self.gone = 0;
        self.out = Some(frame);
    }

    /// What has come and wasn't used yet.
    pub(super) fn came(&self) -> &[u8] {
        self.buffer.get(..self.filled).unwrap_or_default()
    }

    /// So many bytes from the front are used.
    pub(super) fn uses(&mut self, count: usize) {
        let count = count.min(self.filled);
        if count == 0 {
            return;
        }
        #[expect(
            clippy::disallowed_methods,
            reason = "count is no more than what is filled, and that is no more than the buffer"
        )]
        self.buffer.copy_within(count..self.filled, 0);
        self.filled = self.filled.saturating_sub(count);
    }

    /// When the connection counts as broken if the other side takes nothing until then.
    pub(super) fn end_of_the_wait(&self) -> Option<Instant> {
        self.waits_since
            .checked_add(LONGEST_WAIT)
            .filter(|_| !self.is_done())
    }

    /// Reads before it writes. If the other side says why it ends and closes the connection, that is read before a write fails. But it writes also
    /// if there was something to read: otherwise, whoever always has more to say would keep all of ours back.
    pub(super) fn poll_moves(&mut self, context: &mut Context<'_>) -> Poll<Result<Moved, Broken>> {
        if self.poll_reads(context)?.is_ready() {
            // What has come is heard before a failure.
            match self.poll_writes(context) {
                Poll::Ready(Ok(())) => self.waits_since = Instant::now(),
                Poll::Ready(Err(Broken)) => self.has_failed = true,
                Poll::Pending => {}
            }
            return Poll::Ready(Ok(Moved::Read));
        }
        if self.has_failed {
            return Poll::Ready(Err(Broken));
        }
        if self.poll_writes(context)?.is_ready() {
            self.waits_since = Instant::now();
            return Poll::Ready(Ok(Moved::Wrote));
        }
        Poll::Pending
    }

    fn poll_reads(&mut self, context: &mut Context<'_>) -> Poll<Result<(), Broken>> {
        let room = self.buffer.get_mut(self.filled..).unwrap_or_default();
        let mut room = ReadBuf::new(room);
        let read = Pin::new(&mut self.bytes).poll_read(context, &mut room);
        ready!(read).map_err(|_| Broken)?;
        let count = room.filled().len();
        if count == 0 {
            return Poll::Ready(Err(Broken));
        }
        self.filled = self.filled.saturating_add(count);
        Poll::Ready(Ok(()))
    }

    fn poll_writes(&mut self, context: &mut Context<'_>) -> Poll<Result<(), Broken>> {
        if let Some(frame) = &self.out {
            let rest = frame.bytes().get(self.gone..).unwrap_or_default();
            let count =
                ready!(Pin::new(&mut self.bytes).poll_write(context, rest)).map_err(|_| Broken)?;
            if count == 0 {
                return Poll::Ready(Err(Broken));
            }
            self.gone = self.gone.saturating_add(count);
            if count >= rest.len() {
                // This overwrites it.
                self.out = None;
                self.is_to_flush = true;
            }
            return Poll::Ready(Ok(()));
        }
        if self.is_to_flush {
            ready!(Pin::new(&mut self.bytes).poll_flush(context)).map_err(|_| Broken)?;
            self.is_to_flush = false;
            return Poll::Ready(Ok(()));
        }
        Poll::Pending
    }
}
