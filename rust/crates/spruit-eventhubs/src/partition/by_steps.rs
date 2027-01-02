//! The searches for a start, step by step.
//!
//! A search opens no file and reads none. It says what it wants next, and is told what came. So its rules don't wait for anything, and it doesn't matter to them whether the files
//! are in memory or have to come first.

use super::FilesRead;
use super::files_error::FilesError;
use super::listed_file::Unavailable;
use super::search::Place;

/// What a search wants next.
pub(super) enum Wants<T> {
    /// This file of the list, from its beginning, with its first block.
    File(usize),
    /// The next block of the open file.
    Block,
    /// It is over, with this.
    Nothing(T),
    /// It is over, and ends with the last failed request for this file.
    #[cfg_attr(
        not(feature = "storage"),
        allow(dead_code, reason = "only a file from storage needs a request")
    )]
    Failed(usize),
}

/// A search over the files of a list. An error ends it.
pub(super) trait Search {
    type Found;

    /// A block has come, and the place is at its first event. There can be none.
    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Self::Found>, FilesError>;

    /// The open file has no further block.
    fn file_is_over(&mut self) -> Wants<Self::Found>;

    /// The file can't be read, or not on from here.
    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Self::Found>, FilesError>;

    /// A request for the file has failed, and the search needed what it was to bring. Another try could have helped. `None` if the search ends with that.
    #[cfg_attr(
        not(feature = "storage"),
        allow(dead_code, reason = "only a file from storage needs a request")
    )]
    fn is_not_heard(&mut self) -> Result<Option<Wants<Self::Found>>, FilesError> {
        Ok(None)
    }
}

/// A search that is over.
pub(super) struct Over<'f, S: Search> {
    pub(super) search: S,
    pub(super) found: S::Found,
    /// The file that was open last, with its last block. `None` if it could not be opened.
    pub(super) place: Option<Place<'f>>,
}

/// The file `before` this one in the list.
pub(super) fn before<T>(file: &mut usize) -> Option<Wants<T>> {
    *file = file.checked_sub(1)?;
    Some(Wants::File(*file))
}

/// The file behind this one, if the list of so many `files` has one.
pub(super) fn behind<T>(file: &mut usize, files: usize) -> Option<Wants<T>> {
    let next = file.checked_add(1).filter(|next| *next < files)?;
    *file = next;
    Some(Wants::File(next))
}

impl<'f> FilesRead<'f> {
    /// Runs a search over files in memory, from what it wants first.
    pub(super) fn runs<S: Search>(
        &mut self,
        (mut search, mut wants): (S, Wants<S::Found>),
    ) -> Result<Over<'f, S>, FilesError> {
        let mut place = None;
        loop {
            let file = match wants {
                Wants::File(file) => Some(file),
                Wants::Block => None,
                Wants::Nothing(found) => {
                    return Ok(Over {
                        search,
                        found,
                        place,
                    });
                }
                Wants::Failed(_) => {
                    debug_assert!(false, "files in memory need no request");
                    return Err(FilesError::unavailable(Unavailable::Gone));
                }
            };
            let read = self.reads(file, &mut place);
            wants = match (read, &mut place) {
                (Ok(true), Some(place)) => search.has_read(place)?,
                (Ok(_), _) => search.file_is_over(),
                (Err(error), _) => search.has_failed(error)?,
            };
        }
    }

    /// Reads the next block of the open file, or the first one of this file. `false` if there is none.
    fn reads(
        &mut self,
        file: Option<usize>,
        open: &mut Option<Place<'f>>,
    ) -> Result<bool, FilesError> {
        if let Some(index) = file {
            *open = None;
            let files = self.files;
            *open = (files.get(index).map(|file| self.open(index, file))).transpose()?;
        }
        Ok(open.as_mut().map_or(Ok(false), Place::read_block)?)
    }
}
