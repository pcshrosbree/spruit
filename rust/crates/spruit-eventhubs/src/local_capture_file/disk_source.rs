//! Brings a file's bytes from a local disk as the decoder asks for them.

use std::fs::File;
use std::io;

use super::disk::Disk;
use super::opened_file::{OpenedFile, changed};
use crate::ReadError;
use crate::capture::limits::{self, Limits};
use crate::capture::window::Window;
use crate::capture_file::FileBuffer;

/// How much one read asks for at least, so that small blocks do not need a call to the system each.
const READ_BYTES: usize = 64 * 1024;

/// The place of one loop in an opened file, and the bytes that it has read and still needs.
pub(crate) struct DiskSource<'f, D = File> {
    file: &'f OpenedFile<D>,
    /// How far it reads ahead at most. 0 once a read that asked for bytes ahead has failed.
    most_ahead: usize,
    buffer: FileBuffer,
}

impl<'f, D: Disk> DiskSource<'f, D> {
    /// `start` is where the loop begins in the file. Nothing before it is read.
    pub(super) fn new(file: &'f OpenedFile<D>, start: usize, limits: &Limits) -> Self {
        Self {
            file,
            most_ahead: limits.max_block_bytes,
            buffer: FileBuffer::new(start),
        }
    }

    pub(crate) fn file(&self) -> &'f OpenedFile<D> {
        self.file
    }

    /// How long the buffer is, whatever it holds.
    #[cfg(test)]
    pub(super) fn room(&self) -> usize {
        self.buffer.room()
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
        self.buffer.window(self.file.length())
    }

    /// Reads the bytes up to `needed`, a place in the file behind those that are there, and some ahead of it.
    ///
    /// If a read that also asks for bytes ahead fails, it asks once more for the needed ones alone: a failure in reading ahead
    /// waits until its bytes are needed (CAP-36). It reads nothing ahead from then on. Otherwise each small block before the bad
    /// place would ask for that place again, and a failing disk can take seconds each time.
    fn read_up_to(&mut self, needed: usize, from: usize) -> Result<(), ReadError> {
        let mut target = self
            .buffer
            .end()
            .saturating_add(READ_BYTES)
            .min(needed.saturating_add(self.most_ahead))
            .min(self.file.length())
            .max(needed);
        // The decoder has checked the length of what it asks for against the file and its limits.
        self.buffer.make_room(target, from)?;
        while self.buffer.end() < needed {
            let place = limits::to_u64(self.buffer.end());
            let room = self.buffer.room_up_to(target);
            match self.file.disk().read_at(room, place) {
                Ok(0) => return Err(ReadError::Io(changed())),
                Ok(read) => self.buffer.has_come(read),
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
}
