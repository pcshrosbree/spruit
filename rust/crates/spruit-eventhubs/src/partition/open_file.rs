//! The file that a read or a search is in, wherever its bytes come from.

use crate::ReadError;
#[cfg(feature = "storage")]
use crate::capture_file::FileInParts;
use crate::capture_file::{FileEvents, Stored, unusable};
use crate::event::batch::EventBatch;
use crate::event::error::EventError;

/// The file that is being read.
pub(super) enum Open<'f> {
    Whole(FileEvents<'f>),
    #[cfg(feature = "storage")]
    InParts(FileInParts),
}

impl Open<'_> {
    /// The next block, with its events as they are stored.
    pub(super) fn read_stored(&mut self, events: &mut EventBatch) -> Result<Stored, ReadError> {
        match self {
            Self::Whole(file) => {
                let has_one = file.read_stored(events)?;
                Ok(if has_one { Stored::Block } else { Stored::End })
            }
            #[cfg(feature = "storage")]
            Self::InParts(file) => file.read_stored(events),
        }
    }

    /// Where the block begins that was read last.
    pub(super) fn block_offset(&self) -> usize {
        match self {
            Self::Whole(file) => file.block_offset(),
            #[cfg(feature = "storage")]
            Self::InParts(file) => file.block_offset(),
        }
    }

    /// The error for an event of that block. None has been given yet.
    pub(super) fn unusable(&self, error: &EventError) -> ReadError {
        unusable(error, self.block_offset(), None)
    }
}
