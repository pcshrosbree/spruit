//! A Capture file, read from bytes that a program supplies.

mod blocks;
mod file_events;

pub use blocks::{CaptureBlock, CaptureBlocks};
pub(crate) use file_events::{BlockEvents, FileEvents, unusable};

use std::fmt;

use crate::ReadError;
use crate::capture::header::Header;
use crate::capture::limits::Limits;
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;
use crate::capture::schema;
use crate::capture::window::Window;

/// A Capture file, read from bytes that a program supplies. [`LocalCaptureFile`](crate::LocalCaptureFile) reads one from a
/// local disk.
pub struct CaptureFile<'f> {
    file: Window<'f>,
    header: Header<'f>,
    schema: CaptureSchema,
    limits: Limits,
}

impl<'f> CaptureFile<'f> {
    /// Reads the header of a file, given all of its bytes. No event is read yet.
    ///
    /// The decoder has limits, so the memory that a damaged or hostile file can make it use is bounded. The bound is not tight:
    /// a crafted file of less than 1 MB can need about 700 MiB. If the system refuses memory for the schema's text, a
    /// block's data or the events, the read ends with [`ReadError::OutOfMemory`]. If one of a few small allocations fails, the
    /// process ends instead. Linux can also kill the process if it goes over a container's memory limit.
    ///
    /// A sound file can go over a limit too, and is then refused with
    /// [`LimitExceeded`](crate::CaptureErrorKind::LimitExceeded): here for its header, and by the iterator of
    /// [`blocks`](Self::blocks) for a block, for instance a very large one. A program cannot set the limits yet.
    /// [`CaptureLimitName`](crate::CaptureLimitName) gives their values.
    ///
    /// # Errors
    ///
    /// [`ReadError::Capture`] if the header is damaged or goes over a limit, or has a schema or a codec that Spruit does not
    /// read. [`ReadError::OutOfMemory`] if there is not enough memory for it.
    pub fn open(file: &'f [u8]) -> Result<Self, ReadError> {
        Self::open_with(file, Limits::default())
    }

    /// The same with other limits.
    pub(crate) fn open_with(file: &'f [u8], limits: Limits) -> Result<Self, ReadError> {
        let file = Window::whole(file);
        let header = Header::read(file, &limits)?;
        let schema = schema::identify(header.schema_json, header.schema_offset)?;
        Ok(Self {
            file,
            header,
            schema,
            limits,
        })
    }

    /// The events of the file, in the order stored, in blocks: the file has them in groups that are decoded one by one.
    /// Each call decodes the blocks again from the first one.
    ///
    /// Decoding keeps the thread busy and never waits. In an asynchronous program, do it on another thread if the file is large,
    /// for example inside tokio's `spawn_blocking`: move the bytes in there, open the file there, and go through its blocks there.
    ///
    /// If the file is damaged, or an event in it cannot be used, the good events before the fault come out, then the error, and
    /// then nothing more. Of a damaged block, no event comes out.
    /// [`last_sequence_number`](crate::CaptureFormatError::last_sequence_number) names the last event that the program has had.
    ///
    /// Collecting the blocks into one `Result` gives the error alone: the good events are lost. To keep them, add each block to
    /// a list in a loop. Do not use `flatten`, which passes over an error in silence.
    ///
    /// One file cannot show whether there are events before its first one or after its last one. A file that was cut off exactly
    /// between two blocks looks whole.
    #[must_use]
    pub fn blocks(&self) -> CaptureBlocks<'f> {
        CaptureBlocks::new(self.events())
    }

    /// The same for a read that goes on in other files, and so keeps its state itself.
    pub(crate) fn events(&self) -> FileEvents<'f> {
        FileEvents::new(self.file, self.reader())
    }

    /// The same as [`open_with`](Self::open_with) and [`events`](Self::events) for bytes that go once the file is over.
    #[cfg_attr(
        not(feature = "storage"),
        expect(dead_code, reason = "only a read that lists files again keeps them so")
    )]
    pub(crate) fn events_of(
        bytes: Vec<u8>,
        limits: Limits,
    ) -> Result<FileEvents<'static>, ReadError> {
        let reader = CaptureFile::open_with(&bytes, limits)?.reader();
        Ok(FileEvents::with_its_own(bytes, reader))
    }

    fn reader(&self) -> BlockReader {
        BlockReader::new(self.header.framing, self.schema, self.limits)
    }
}

/// How long it is, and nothing of its contents.
impl fmt::Debug for CaptureFile<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CaptureFile")
            .field("len", &self.file.file_length())
            .finish_non_exhaustive()
    }
}

#[cfg(test)]
#[allow(
    clippy::expect_used,
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
