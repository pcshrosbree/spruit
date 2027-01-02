//! A search for a start over files whose bytes have to come first, with the request for the next part.

use super::by_steps::{Over, Search, Wants};
use super::fetched_files::NoMoreFiles;
use super::file_source::{ArrivedPart, AskedPart, FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::new_files::FileInTheList;
use super::search::Place;
use super::sought::Sought;
use crate::capture::limits::Limits;
use crate::capture_file::Stored;
use crate::storage::partition_files::ListedEntry;

/// See the module. Of one file at most, the block that was read last and one part are in memory.
pub(super) struct FetchedSearch<S: Search> {
    search: S,
    /// `None` once it is over.
    wants: Option<Wants<S::Found>>,
    place: Option<Place<'static>>,
    /// The part that is asked for.
    fetch: Option<AskedPart>,
    /// What has come of that.
    part: Option<ArrivedPart>,
    /// Why no further bytes of the open file come. Those that are there are read first.
    no_more: Option<NoMoreBytes>,
}

/// What comes next.
pub(super) enum SearchNext<S: Search> {
    /// Bytes of a file have to come first. [`FetchedSearch::are_there`] waits for them.
    AfterAPart(Box<FetchedSearch<S>>),
    /// It is over. The second one says why no further bytes of the open file come, if none do.
    Over(Box<Over<'static, S>>, Option<NoMoreBytes>),
    /// It ends with this.
    Fails(NoMoreFiles),
}

impl<S: Search> FetchedSearch<S> {
    pub(super) fn new((search, wants): (S, Wants<S::Found>)) -> Box<Self> {
        Box::new(Self {
            search,
            wants: Some(wants),
            place: None,
            fetch: None,
            part: None,
            no_more: None,
        })
    }

    /// Comes back once the next step can be done. If the future is dropped, the fetch goes on with the next call.
    pub(super) async fn are_there(&mut self) {
        if let Some(fetch) = &mut self.fetch {
            self.part = Some(fetch.as_mut().await);
            self.fetch = None;
        }
    }

    /// Goes on until bytes have to come, or to the end. `list` is the one that the search is over.
    pub(super) fn next(
        mut self: Box<Self>,
        sought: &mut Sought,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
        limits: Limits,
    ) -> SearchNext<S> {
        match self.goes_on(sought, source, list, limits) {
            Ok(None) => SearchNext::AfterAPart(self),
            Ok(Some(found)) => {
                let Self {
                    search,
                    place,
                    no_more,
                    ..
                } = *self;
                let over = Over {
                    search,
                    found,
                    place,
                };
                SearchNext::Over(Box::new(over), no_more)
            }
            Err(error) => SearchNext::Fails(error),
        }
    }

    /// `None` if bytes have to come first.
    fn goes_on(
        &mut self,
        sought: &mut Sought,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
        limits: Limits,
    ) -> Result<Option<S::Found>, NoMoreFiles> {
        let mut read = Ok(Stored::End);
        if let Some(part) = self.part.take() {
            self.no_more = part.no_more;
            if let Some(Err(error)) = self.place.as_mut().map(|place| place.takes(&part.bytes)) {
                read = Err(error);
            }
        }
        let mut has_failed = read.is_err();
        loop {
            let wants = match self.wants.take() {
                Some(Wants::Nothing(found)) => return Ok(Some(found)),
                Some(Wants::File(file)) => {
                    sought.next = file.saturating_add(1);
                    self.place = None;
                    self.no_more = None;
                    let Some(listed) = list.get(file) else {
                        debug_assert!(false, "the search knows how many there are");
                        self.wants = Some(self.search.file_is_over());
                        continue;
                    };
                    match source.length_of(listed) {
                        Ok(length) => {
                            let part = source.most_of_a_part();
                            self.place = Some(Place::in_parts(length, part, limits));
                            Wants::Block
                        }
                        Err(why) => self.cannot_be_had(why)?,
                    }
                }
                Some(Wants::Block) => {
                    let Some(place) = &mut self.place else {
                        debug_assert!(false, "a file is open");
                        self.wants = Some(self.search.file_is_over());
                        continue;
                    };
                    if !std::mem::take(&mut has_failed) {
                        read = place.read_stored();
                    }
                    match std::mem::replace(&mut read, Ok(Stored::End)) {
                        Ok(Stored::Block) => {
                            self.search.has_read(place).map_err(NoMoreFiles::File)?
                        }
                        Ok(Stored::End) => self.search.file_is_over(),
                        Ok(Stored::Missing(part)) => {
                            if let Some(why) = self.no_more.take() {
                                self.cannot_be_had(why)?
                            } else {
                                let file = sought.next.saturating_sub(1);
                                // clone: the list stays, and the request needs the file's name and version.
                                let listed = list.get(file).cloned();
                                self.fetch = listed.map(|listed| source.fetches(listed, part));
                                self.wants = Some(Wants::Block);
                                return Ok(None);
                            }
                        }
                        Err(error) => {
                            let failed = self.search.has_failed(error.into());
                            failed.map_err(NoMoreFiles::File)?
                        }
                    }
                }
                None => {
                    debug_assert!(false, "the search is over");
                    return Ok(None);
                }
            };
            self.wants = Some(wants);
        }
    }

    /// The file can't be read, or not on from here.
    fn cannot_be_had(&mut self, why: NoMoreBytes) -> Result<Wants<S::Found>, NoMoreFiles> {
        match why {
            NoMoreBytes::Unavailable(why) => {
                let failed = self.search.has_failed(FilesError::unavailable(why));
                failed.map_err(NoMoreFiles::File)
            }
            NoMoreBytes::Failed(error) => Err(NoMoreFiles::Request(error)),
        }
    }
}
