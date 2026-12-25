//! A Capture file on a local disk, read one block at a time.

mod disk;
mod disk_source;
mod opened_file;

pub(crate) use disk::Disk;
pub(crate) use disk_source::DiskSource;

use std::fmt;
use std::fs::{self, File, Metadata};
use std::io;
use std::path::Path;

use crate::capture::header::Framing;
use crate::capture::limits::Limits;
use crate::capture::records::CaptureSchema;
use crate::{CaptureBlocks, ReadError};
use opened_file::OpenedFile;

/// A Capture file on a local disk. The crate's page has an example.
///
/// It decodes one block of the file at a time, and reads a bounded number of bytes ahead. So a large file does not have to fit into memory. [`CaptureFile`](crate::CaptureFile)
/// reads a file that is in memory.
///
/// Opening and reading block the thread while they wait for the disk, or for the network if the file system is on one. In an
/// asynchronous program, do both on another thread, for example inside tokio's `spawn_blocking`.
///
/// The file must not change as long as this value is used. Spruit notices only some changes, and then gives a
/// [`ReadError::Io`]. Any other can go unnoticed, or look like damage. The file is closed when the value is dropped.
pub struct LocalCaptureFile {
    file: OpenedFile,
    framing: Framing,
    schema: CaptureSchema,
    limits: Limits,
}

impl LocalCaptureFile {
    /// Opens a file and reads its header. No event is read yet.
    ///
    /// Only a regular file can be read, or a link to one. Opening a pipe waits for its other end, so the path is looked at before
    /// it is opened. A pipe that takes the file's place in between can still make this call wait.
    ///
    /// What the decoder's limits mean is told at
    /// [`CaptureFile::open`](crate::CaptureFile::open). They hold here too.
    ///
    /// An error about the file holds the path, without a query or a fragment as a URL has them, or no path at all if what is
    /// left looks as if it held a password. This cannot find every secret, so the path must hold none.
    ///
    /// # Errors
    ///
    /// [`ReadError::Io`] if the file cannot be opened or read, or is no regular file: a folder, a pipe or a device. On a 32-bit
    /// system, also if the file has 4 GiB or more.
    /// [`ReadError::Capture`] if the header is damaged or goes over a limit, or has a schema or a codec that Spruit does not
    /// read. An empty file is damaged. [`ReadError::OutOfMemory`] if there is not enough memory for the header.
    pub fn open(path: impl AsRef<Path>) -> Result<Self, ReadError> {
        Self::open_with(path.as_ref(), Limits::default())
    }

    /// The same with other limits.
    pub(crate) fn open_with(path: &Path, limits: Limits) -> Result<Self, ReadError> {
        let name = path.to_string_lossy().into_owned();
        let file = open_regular(path, |path| File::open(path))
            .and_then(|file| OpenedFile::new(file, name))
            .map_err(ReadError::Io)?;
        let (framing, schema) = file.read_header(&limits)?;
        Ok(Self {
            file,
            framing,
            schema,
            limits,
        })
    }

    /// The events of the file, in the order stored, in blocks. They come out as [`CaptureFile::blocks`](crate::CaptureFile::blocks)
    /// says, and so does an error about the file.
    ///
    /// Each call begins at the first block again, with a place in the file and memory of its own. So several loops can run side
    /// by side, also on several threads. All of them read the file that [`open`](Self::open) opened, up to the length that it
    /// had then.
    ///
    /// If the disk fails where the next block is, or the file has changed and Spruit notices it, the last item is a
    /// [`ReadError::Io`]. The good events before that come out first. After an error there is nothing more, and Spruit does not
    /// try again. A program that does begins at the first event again.
    #[must_use]
    pub fn blocks(&self) -> CaptureBlocks<'_> {
        CaptureBlocks::new(self.file.events(self.framing, self.schema, self.limits))
    }
}

/// How long it was when it was opened, and nothing of its name or its contents.
impl fmt::Debug for LocalCaptureFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LocalCaptureFile")
            .field("len", &self.file.length())
            .finish_non_exhaustive()
    }
}

/// Opens a path that leads to a regular file. The path is looked at first, since opening a pipe waits for its other end. The
/// opened file is what counts, because another one can have taken its place in between. A test shows that with an `open` that
/// opens another path.
fn open_regular(path: &Path, open: impl FnOnce(&Path) -> io::Result<File>) -> io::Result<File> {
    check_regular(&fs::metadata(path)?)?;
    let file = open(path)?;
    check_regular(&file.metadata()?)?;
    Ok(file)
}

fn check_regular(found: &Metadata) -> io::Result<()> {
    if found.is_file() {
        return Ok(());
    }
    let kind = if found.is_dir() {
        io::ErrorKind::IsADirectory
    } else {
        io::ErrorKind::InvalidInput
    };
    Err(io::Error::new(kind, "the path leads to no regular file"))
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
