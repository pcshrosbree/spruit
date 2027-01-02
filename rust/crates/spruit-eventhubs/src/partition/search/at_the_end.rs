//! The end of the files: from the last file back, each one to its end.

use crate::partition::by_steps::{Search, Wants, before};
use crate::partition::files_error::{FilesError, Group};
use crate::partition::search::Place;

/// The fault that decides, with its file.
pub(in crate::partition) type Deciding = Option<(Group, usize, FilesError)>;

/// Looks for the last file with an event that can be read, and for faults from there on. No file before that one is needed.
pub(in crate::partition) struct FaultsAtTheEnd {
    /// The file that is open, or was the last one.
    at: usize,
    has_events: bool,
    deciding: Deciding,
}

impl FaultsAtTheEnd {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(files: usize) -> (Self, Wants<Deciding>) {
        let mut search = Self {
            at: files,
            has_events: false,
            deciding: None,
        };
        let wants = search.file_is_over();
        (search, wants)
    }
}

impl Search for FaultsAtTheEnd {
    type Found = Deciding;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Deciding>, FilesError> {
        self.has_events |= place.first().is_some();
        Ok(Wants::Block)
    }

    fn file_is_over(&mut self) -> Wants<Deciding> {
        let further = if self.has_events {
            None
        } else {
            before(&mut self.at)
        };
        further.unwrap_or_else(|| Wants::Nothing(self.deciding.take()))
    }

    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Deciding>, FilesError> {
        let error = error.passed_over()?;
        let group = error.group();
        // Within a group, the first file of the list decides, and the search goes backwards.
        if (self.deciding.as_ref()).is_none_or(|(least, ..)| group <= *least) {
            self.deciding = Some((group, self.at, error));
        }
        Ok(self.file_is_over())
    }
}
