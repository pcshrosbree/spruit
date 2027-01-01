//! The bytes of a file that are there and still needed, wherever they come from.

use crate::ReadError;
use crate::capture::window::Window;

/// A stretch of a file. It grows at its end, and lets go of what has been read at its front.
pub(crate) struct FileBuffer {
    /// All of it can be written into. It is longer than what it holds.
    bytes: Vec<u8>,
    /// Where it starts in the file.
    start: usize,
    /// How much of it holds bytes of the file.
    filled: usize,
}

impl FileBuffer {
    /// Holds nothing yet. The first byte that comes is the one at `start` in the file.
    pub(crate) fn new(start: usize) -> Self {
        Self {
            bytes: Vec::new(),
            start,
            filled: 0,
        }
    }

    /// How long it is, whatever it holds.
    #[cfg(test)]
    pub(crate) fn room(&self) -> usize {
        self.bytes.len()
    }

    /// What is there of a file that is `file_length` long.
    pub(crate) fn window(&self, file_length: usize) -> Window<'_> {
        let there = self.bytes.get(..self.filled).unwrap_or_default();
        Window::part(there, self.start, file_length)
    }

    /// Where the bytes that are there end in the file.
    pub(crate) fn end(&self) -> usize {
        self.start.saturating_add(self.filled)
    }

    /// The room behind the bytes that are there, up to the place `target` in the file. [`has_come`](Self::has_come) hears how
    /// much of it was filled. It is empty where [`make_room`](Self::make_room) has made none.
    pub(crate) fn room_up_to(&mut self, target: usize) -> &mut [u8] {
        let to = target.saturating_sub(self.start);
        self.bytes.get_mut(self.filled..to).unwrap_or_default()
    }

    /// So many bytes have been written into the room.
    pub(crate) fn has_come(&mut self, count: usize) {
        self.filled = self.filled.saturating_add(count).min(self.bytes.len());
    }

    /// Makes it long enough to hold the file up to `target`. The bytes before `from` aren't needed again. Bytes are moved to its front only if they are in the way,
    /// so many small blocks from one read are moved once and not each time.
    pub(crate) fn make_room(&mut self, target: usize, from: usize) -> Result<(), ReadError> {
        if target.saturating_sub(self.start) <= self.bytes.len() {
            return Ok(());
        }
        let passed = from.saturating_sub(self.start).min(self.filled);
        #[expect(
            clippy::disallowed_methods,
            reason = "`passed` is at most `filled`, and that at most the buffer's length"
        )]
        self.bytes.copy_within(passed..self.filled, 0);
        self.start = self.start.saturating_add(passed);
        self.filled = self.filled.saturating_sub(passed);
        let length = target.saturating_sub(self.start);
        let more = length.saturating_sub(self.bytes.len());
        // Whoever asks has bounded it.
        self.bytes
            .try_reserve_exact(more)
            .map_err(|_| ReadError::OutOfMemory)?;
        self.bytes.resize(length.max(self.bytes.len()), 0);
        Ok(())
    }
}
