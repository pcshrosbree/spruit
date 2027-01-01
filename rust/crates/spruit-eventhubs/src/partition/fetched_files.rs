//! Files of a list that are read one after the other, with the fetch of the one whose turn it is.

use super::Item;
use super::file_source::{Asked, FileSource};
use super::files_error::FilesError;
use super::listed_file::Unavailable;
use super::listed_read::{Behind, ListedRead, ListedStep};
use super::new_files::FileInTheList;
use crate::capture::limits::Limits;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// What has come of a fetch. The outer error is for a request that has failed for good, and the inner one for a file that can't be had.
type Fetched = Result<Result<Vec<u8>, Unavailable>, NotFetched>;

/// See the module. One file is in memory at most.
pub(crate) struct FetchedFiles {
    read: ListedRead,
    /// The file that is asked for.
    fetch: Option<Asked<Result<Vec<u8>, Unavailable>>>,
    /// What has come of that.
    bytes: Option<Fetched>,
    last_event_in: Option<usize>,
}

/// What comes next.
pub(crate) enum FilesNext {
    /// A file has to come first. [`FetchedFiles::are_there`] waits for it.
    AfterAFile,
    Give(Item),
    /// The read ends with this.
    Fail(NoMoreFiles),
    End,
}

/// Why no further event comes.
#[derive(Debug)]
pub(crate) enum NoMoreFiles {
    File(FilesError),
    Request(NotFetched),
}

impl FetchedFiles {
    /// Over all files of a list with so many.
    pub(crate) fn from_the_earliest(count: usize, limits: Limits) -> Self {
        Self::of(ListedRead::from_the_earliest(count, limits))
    }

    /// Over the files at these places of a list, behind this event.
    pub(super) fn behind(behind: Behind, files: Vec<usize>, limits: Limits) -> Self {
        Self::of(ListedRead::behind(behind, files, limits))
    }

    fn of(read: ListedRead) -> Self {
        Self {
            read,
            fetch: None,
            bytes: None,
            last_event_in: None,
        }
    }

    /// Comes back once the next step can be done. If the future is dropped, the fetch goes on with the next call.
    pub(crate) async fn are_there(&mut self) {
        if let Some(fetch) = &mut self.fetch {
            self.bytes = Some(fetch.as_mut().await);
            self.fetch = None;
        }
    }

    /// The next step. What was given before has been worked off. `list` is the one that the files came with.
    pub(crate) fn next(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> FilesNext {
        match self.bytes.take() {
            Some(Ok(bytes)) => self.read.fetched(bytes),
            Some(Err(error)) if !self.read.has_only_searched() => {
                return FilesNext::Fail(NoMoreFiles::Request(error));
            }
            Some(Err(_)) | None => {}
        }
        match self.read.next(list, |file| source.name_of(file)) {
            ListedStep::Fetch(file) => {
                self.fetch = Some(source.fetches(file));
                FilesNext::AfterAFile
            }
            ListedStep::Give(item) => {
                if let Item::Events(_) = &item {
                    self.last_event_in = self.read.file();
                }
                FilesNext::Give(item)
            }
            ListedStep::Fail(error) => FilesNext::Fail(NoMoreFiles::File(error)),
            ListedStep::End => FilesNext::End,
        }
    }

    /// The place in the list of the file with the last event that came out.
    pub(super) fn last_event_in(&self) -> Option<usize> {
        self.last_event_in
    }
}
