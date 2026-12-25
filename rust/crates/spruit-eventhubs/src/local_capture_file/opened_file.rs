//! An opened file, with what holds for all loops over it.

use std::fs::File;
use std::io;

use super::disk::Disk;
use super::disk_source::DiskSource;
use crate::ReadError;
use crate::capture::header::{Framing, Header};
use crate::capture::header_needs::HeaderNeeds;
use crate::capture::limits::{self, Limits};
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;
use crate::capture::schema;
use crate::capture_file::FileEvents;

/// A file, how long it was when it was opened, and its name for an error.
#[derive(Debug)]
pub(crate) struct OpenedFile<D = File> {
    disk: D,
    length: usize,
    name: String,
}

impl<D: Disk> OpenedFile<D> {
    /// Asks the file for its length. `name` is the path that the program gave.
    pub(super) fn new(disk: D, name: String) -> io::Result<Self> {
        let length = usize::try_from(disk.length()?)
            .map_err(|_| io::Error::other("the file is too long for this system"))?;
        Ok(Self { disk, length, name })
    }

    pub(super) fn disk(&self) -> &D {
        &self.disk
    }

    /// Nothing is read beyond it, also if the file has grown since (CAP-37).
    pub(super) fn length(&self) -> usize {
        self.length
    }

    /// Reads the header, and nothing of it is kept but what the blocks need.
    pub(super) fn read_header(
        &self,
        limits: &Limits,
    ) -> Result<(Framing, CaptureSchema), ReadError> {
        self.header(limits).map_err(|error| self.confirm(error))
    }

    fn header(&self, limits: &Limits) -> Result<(Framing, CaptureSchema), ReadError> {
        let mut source = DiskSource::new(self, 0, limits);
        let mut needs = HeaderNeeds::new(limits);
        let window = source.bring(0, |window| needs.next(window))?;
        let header = Header::read(window, limits)?;
        let schema = schema::identify(header.schema_json, header.schema_offset)?;
        Ok((header.framing, schema))
    }

    /// A new loop over the events, from the first block on.
    pub(super) fn events(
        &self,
        framing: Framing,
        schema: CaptureSchema,
        limits: Limits,
    ) -> FileEvents<'_, D> {
        let source = DiskSource::new(self, framing.end, &limits);
        FileEvents::on_disk(source, BlockReader::new(framing, schema, limits))
    }

    /// The error that the program gets. One about the file names it, and it counts only if the file still has the length that
    /// it had: otherwise what looks like damage can come from the change (CAP-37).
    pub(crate) fn confirm(&self, error: ReadError) -> ReadError {
        let ReadError::Capture(error) = error else {
            return error;
        };
        match self.disk.length() {
            Ok(length) if length == limits::to_u64(self.length) => {
                ReadError::Capture(error.in_file(&self.name))
            }
            Ok(_) => ReadError::Io(changed()),
            Err(error) => ReadError::Io(error),
        }
    }
}

pub(super) fn changed() -> io::Error {
    io::Error::other("the file has changed since it was opened")
}
