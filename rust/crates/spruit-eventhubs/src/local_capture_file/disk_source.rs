//! Brings a file's bytes from a local disk as the decoder asks for them.

use std::fs::File;
use std::io;

use super::disk::Disk;
use super::opened_file::{OpenedFile, changed};
use crate::ReadError;
use crate::capture::limits::{self, Limits};
use crate::capture::window::Window;

/// How much one read asks for at least, so that small blocks do not need a call to the system each.
const READ_BYTES: usize = 64 * 1024;

/// The place of one loop in an opened file, and the bytes that it has read and still needs.
pub(crate) struct DiskSource<'f, D = File> {
    file: &'f OpenedFile<D>,
    /// How far it reads ahead at most. 0 once a read that asked for bytes ahead has failed.
    most_ahead: usize,
    /// All of it can be read into. It is longer than what it holds.
    buffer: Vec<u8>,
    /// Where the buffer starts in the file.
    start: usize,
    /// How much of the buffer holds bytes of the file.
    filled: usize,
}

impl<'f, D: Disk> DiskSource<'f, D> {
    /// `start` is where the loop begins in the file. Nothing before it is read.
    pub(super) fn new(file: &'f OpenedFile<D>, start: usize, limits: &Limits) -> Self {
        Self {
            file,
            most_ahead: limits.max_block_bytes,
            buffer: Vec::new(),
            start,
            filled: 0,
        }
    }

    pub(crate) fn file(&self) -> &'f OpenedFile<D> {
        self.file
    }

    /// How long the buffer is, whatever it holds.
    #[cfg(test)]
    pub(super) fn room(&self) -> usize {
        self.buffer.len()
    }

    /// Reads until the decoder can take its next step. `needs` says up to where it needs the file, or `None` if it can go on.
    /// It does not need the bytes before `from` again, and those can be gone from the window.
    pub(crate) fn bring(
        &mut self,
        from: usize,
        mut needs: impl FnMut(Window<'_>) -> Option<usize>,
    ) -> Result<Window<'_>, ReadError> {
        while let Some(end) = needs(self.window()) {
            self.read_up_to(end, from)?;
        }
        Ok(self.window())
    }

    fn window(&self) -> Window<'_> {
        let there = self.buffer.get(..self.filled).unwrap_or_default();
        Window::part(there, self.start, self.file.length())
    }

    /// Where the bytes that are there end.
    fn end(&self) -> usize {
        self.start.saturating_add(self.filled)
    }

    /// Reads the bytes up to `needed`, a place in the file behind those that are there, and some ahead of it.
    ///
    /// If a read that also asks for bytes ahead fails, it asks once more for the needed ones alone: a failure in reading ahead
    /// waits until its bytes are needed (CAP-36). It reads nothing ahead from then on. Otherwise each small block before the bad
    /// place would ask for that place again, and a failing disk can take seconds each time.
    fn read_up_to(&mut self, needed: usize, from: usize) -> Result<(), ReadError> {
        let mut target = self
            .end()
            .saturating_add(READ_BYTES)
            .min(needed.saturating_add(self.most_ahead))
            .min(self.file.length())
            .max(needed);
        self.make_room(target, from)?;
        while self.end() < needed {
            let place = limits::to_u64(self.end());
            let to = target.saturating_sub(self.start);
            let room = self.buffer.get_mut(self.filled..to).unwrap_or_default();
            match self.file.disk().read_at(room, place) {
                Ok(0) => return Err(ReadError::Io(changed())),
                Ok(read) => self.filled = self.filled.saturating_add(read),
                // The system broke the call off for a signal: nothing has failed.
                Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
                Err(_) if target > needed => {
                    self.most_ahead = 0;
                    target = needed;
                }
                Err(error) => return Err(ReadError::Io(error)),
            }
        }
        Ok(())
    }

    /// Makes the buffer long enough to hold the file up to `target`. Bytes are moved to its front only if they are in the way,
    /// so many small blocks from one read are moved once and not each time.
    fn make_room(&mut self, target: usize, from: usize) -> Result<(), ReadError> {
        if target.saturating_sub(self.start) <= self.buffer.len() {
            return Ok(());
        }
        let passed = from.saturating_sub(self.start).min(self.filled);
        #[expect(
            clippy::disallowed_methods,
            reason = "`passed` is at most `filled`, and that at most the buffer's length"
        )]
        self.buffer.copy_within(passed..self.filled, 0);
        self.start = self.start.saturating_add(passed);
        self.filled = self.filled.saturating_sub(passed);
        let length = target.saturating_sub(self.start);
        let more = length.saturating_sub(self.buffer.len());
        // The decoder has checked the length of what it asks for against the file and its limits.
        self.buffer
            .try_reserve_exact(more)
            .map_err(|_| ReadError::OutOfMemory)?;
        self.buffer.resize(length.max(self.buffer.len()), 0);
        Ok(())
    }
}
