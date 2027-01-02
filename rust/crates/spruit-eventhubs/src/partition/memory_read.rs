//! Reads the files of a list whose bytes are in memory.

use std::iter::FusedIterator;

use super::Item;
use super::begun::Begun;
use super::files_error::FilesError;
use super::listed_file::ListedFile;
use super::search::events_of;
use super::sought::Sought;
use super::walk::{Next, Walk};
use crate::capture::limits::Limits;

/// Goes over the files of a list, in its order. After an error it is at its end.
pub(crate) struct MemoryRead<'f> {
    files: &'f [ListedFile<'f>],
    limits: Limits,
    pub(super) walk: Walk<'f>,
    /// The place of the file that was opened last.
    #[cfg(feature = "storage")]
    open: Option<usize>,
    #[cfg(feature = "storage")]
    last_event_in: Option<usize>,
}

impl<'f> MemoryRead<'f> {
    /// The files are in the order of their windows. The read starts at the first event.
    pub(crate) fn from_the_earliest(files: &'f [ListedFile<'f>], limits: Limits) -> Self {
        Self {
            files,
            limits,
            walk: Walk::from_the_earliest(files.len()),
            #[cfg(feature = "storage")]
            open: None,
            #[cfg(feature = "storage")]
            last_event_in: None,
        }
    }

    /// Behind a search.
    pub(super) fn begun(
        files: &'f [ListedFile<'f>],
        limits: Limits,
        sought: &Sought,
        begun: Begun<'f>,
    ) -> Self {
        Self {
            walk: Walk::begun(sought, begun),
            #[cfg(feature = "storage")]
            open: sought.next.checked_sub(1),
            ..Self::from_the_earliest(files, limits)
        }
    }

    #[cfg(test)]
    pub(super) fn without_memory_for(mut self, number: Option<i64>) -> Self {
        self.walk.given.no_memory_for = number;
        self
    }

    /// As [`Walk::take_the_sign`].
    pub(super) fn take_the_sign(&mut self) -> Option<FilesError> {
        let files = self.files;
        (self.walk).take_the_sign(|file| files.get(file).map_or("", |file| file.name).into())
    }

    /// The place in the list of the file with the last event that came out.
    #[cfg(feature = "storage")]
    pub(super) fn last_event_in(&self) -> Option<usize> {
        self.last_event_in
    }
}

impl Iterator for MemoryRead<'_> {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        self.walk.is_asked();
        loop {
            let files = self.files;
            match self
                .walk
                .next(|file| files.get(file).map_or("", |file| file.name).into())
            {
                Next::Open(file) => {
                    let Some(listed) = files.get(file) else {
                        debug_assert!(false, "the machine knows how many files there are");
                        return None;
                    };
                    self.walk.opened(events_of(listed, self.limits));
                    #[cfg(feature = "storage")]
                    {
                        self.open = Some(file);
                    }
                }
                Next::Block => self.walk.reads_block(),
                Next::Give(item) => {
                    #[cfg(feature = "storage")]
                    if let Item::Events(_) = &item {
                        self.last_event_in = self.open;
                    }
                    return Some(Ok(item));
                }
                Next::Fail(error) => return Some(Err(error)),
                Next::End => return None,
            }
        }
    }
}

impl FusedIterator for MemoryRead<'_> {}
