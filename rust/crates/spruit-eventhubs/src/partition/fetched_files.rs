//! Files of a list that are read one after the other, with the request for the next part of the one whose turn it is.

use super::Item;
use super::begun::Begun;
use super::file_source::{ArrivedPart, AskedPart, FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::listed_read::{Behind, ListedRead, ListedStep};
use super::new_files::FileInTheList;
use super::sought::Sought;
use crate::capture::limits::Limits;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// See the module. Of one file at most, the block that is being read and one part are in memory.
pub(crate) struct FetchedFiles {
    read: ListedRead,
    /// The part that is asked for.
    fetch: Option<AskedPart>,
    /// What has come of that.
    part: Option<ArrivedPart>,
    /// Why no further bytes of the open file come. Those that are there are read first, and this counts only if they aren't enough (decision 0083, point 1).
    no_more: Option<NoMoreBytes>,
    /// A request has failed for good, and a gap item goes before that.
    fails_next: Option<NotFetched>,
    /// A request has failed for good, and the program has heard of it. Nothing is asked for any more (decision 0130, point 11).
    has_failed: bool,
    last_event_in: Option<usize>,
}

/// What comes next.
pub(crate) enum FilesNext {
    /// Bytes of a file have to come first. [`FetchedFiles::are_there`] waits for them.
    AfterAPart,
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

    /// Behind a search for the start. `no_more` says why no further bytes of the open file come, if none do.
    pub(super) fn begun(
        sought: &Sought,
        begun: Begun<'static>,
        no_more: Option<NoMoreBytes>,
        limits: Limits,
    ) -> Self {
        Self {
            no_more,
            ..Self::of(ListedRead::begun(sought, begun, limits))
        }
    }

    fn of(read: ListedRead) -> Self {
        Self {
            read,
            fetch: None,
            part: None,
            no_more: None,
            fails_next: None,
            has_failed: false,
            last_event_in: None,
        }
    }

    /// Comes back once the next step can be done. If the future is dropped, the fetch goes on with the next call.
    pub(crate) async fn are_there(&mut self) {
        if let Some(fetch) = &mut self.fetch {
            self.part = Some(fetch.as_mut().await);
            self.fetch = None;
        }
    }

    /// The next step. What was given before has been worked off. `list` is the one that the files came with.
    pub(crate) fn next(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> FilesNext {
        if self.has_failed {
            return FilesNext::End;
        }
        if self.fetch.is_some() {
            // Somebody has given up the wait, and asks again. The request is still under way.
            return FilesNext::AfterAPart;
        }
        if let Some(error) = self.fails_next.take() {
            return self.fails(error);
        }
        if let Some(part) = self.part.take() {
            self.read.takes(&part.bytes);
            self.no_more = part.no_more;
        }
        loop {
            let no_more = match self.read.next(list, |file| source.name_of(file)) {
                ListedStep::Open(file) => {
                    // What there was of the file before is over.
                    self.no_more = None;
                    match source.length_of(&file) {
                        Ok(length) => {
                            self.read.opens(length, source.most_of_a_part());
                            continue;
                        }
                        Err(why) => why,
                    }
                }
                ListedStep::Fetch(file, part) => match self.no_more.take() {
                    Some(why) => why,
                    None => {
                        self.fetch = Some(source.fetches(file, part, None));
                        return FilesNext::AfterAPart;
                    }
                },
                ListedStep::Give(item) => {
                    if let Item::Events(_) = &item {
                        self.last_event_in = self.read.file();
                    }
                    return FilesNext::Give(item);
                }
                ListedStep::Fail(error) => return FilesNext::Fail(NoMoreFiles::File(error)),
                ListedStep::End => return FilesNext::End,
            };
            match no_more {
                NoMoreBytes::Unavailable(why) => self.read.cannot_be_had(why),
                NoMoreBytes::Failed(error) => {
                    if !self.read.has_only_searched() {
                        if let Some(unproven) = self.read.take_the_unproven() {
                            self.fails_next = Some(error);
                            return FilesNext::Give(Item::Gap(unproven));
                        }
                        return self.fails(error);
                    }
                }
            }
        }
    }

    fn fails(&mut self, error: NotFetched) -> FilesNext {
        self.has_failed = true;
        FilesNext::Fail(NoMoreFiles::Request(error))
    }

    /// The place in the list of the file with the last event that came out.
    pub(super) fn last_event_in(&self) -> Option<usize> {
        self.last_event_in
    }
}
