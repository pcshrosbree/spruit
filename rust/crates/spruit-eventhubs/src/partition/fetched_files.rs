//! Files of a list that are read one after the other, with the request for the next part of the one whose turn it is.

use super::Item;
use super::begun::Begun;
use super::file_source::{ArrivedPart, AskedPart, FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::listed_read::{Behind, ListedRead, ListedStep};
use super::new_files::FileInTheList;
use super::sought::Sought;
use super::which_error::{Rank, Ranked};
use crate::Timestamp;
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
    /// That was known before the read had an error. Only then can it take the place of that error (decision 0130, point 12).
    is_known_in_time: bool,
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

impl Ranked for NoMoreFiles {
    fn rank(&self) -> Rank {
        match self {
            Self::File(error) => error.rank(),
            Self::Request(error) => error.rank(),
        }
    }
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

    /// Behind a search for the start. `no_more` says why no further bytes of the open file come, if none do. `waits` is what the search has left behind: it counts only if the
    /// search ends the read.
    pub(super) fn begun(
        sought: &Sought,
        begun: Begun<'static>,
        no_more: Option<NoMoreBytes>,
        waits: Option<NotFetched>,
        limits: Limits,
    ) -> Self {
        let waits = waits.filter(|_| begun.error.is_some());
        Self {
            no_more: NoMoreBytes::or_what_waits(no_more, waits),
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
            is_known_in_time: true,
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
            self.is_known_in_time = self.read.failed_as().is_none();
            self.no_more = part.no_more;
            self.read.takes(&part.bytes);
        }
        loop {
            let step = self.read.next(list, |file| source.name_of(file));
            let rank = match &step {
                ListedStep::Give(_) => None,
                ListedStep::Fail(error) => Some(error.rank()),
                ListedStep::Open(_) | ListedStep::Fetch(..) | ListedStep::End => {
                    self.read.failed_as()
                }
            };
            if let Some(rank) = rank.filter(|_| self.is_known_in_time)
                && let Some(why) = NoMoreBytes::goes_before(&mut self.no_more, rank)
            {
                return self.fails(why);
            }
            let no_more = match step {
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

    /// For a read that has no memory for the events that it gave last: what it knows already and what goes before that (decision 0200). Those events stay away, so this is to be asked
    /// before they have come out. It asks for nothing and reads nothing.
    pub(super) fn into_what_has_ended_it(
        mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Option<NoMoreFiles> {
        let sign = self.read.take_the_sign(list, |file| source.name_of(file));
        if let Some(error) = sign {
            return Some(NoMoreFiles::File(error));
        }
        let why = NoMoreBytes::goes_before(&mut self.no_more, Rank::Memory);
        why.map(NoMoreFiles::Request)
    }

    /// As [`Walk::unusable_event`].
    pub(super) fn unusable_event(&self) -> Option<(i64, Option<Timestamp>)> {
        self.read.unusable_event()
    }

    /// What has come of the last request, until the next step takes it.
    pub(super) fn arrived(&mut self) -> Option<&mut ArrivedPart> {
        self.part.as_mut()
    }

    /// The place in the list of the file with the last event that came out.
    pub(super) fn last_event_in(&self) -> Option<usize> {
        self.last_event_in
    }
}
