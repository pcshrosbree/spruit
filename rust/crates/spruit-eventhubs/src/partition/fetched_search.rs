//! A search for a start over files whose bytes have to come first, with the request for the next part.

use std::ops::Range;
use std::time::Duration;

use tokio::time::Instant;

use super::by_steps::{Over, Search, Wants};
use super::fetched_files::NoMoreFiles;
use super::file_source::{ArrivedPart, AskedPart, FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::listed_file::Unavailable;
use super::new_files::FileInTheList;
use super::search::Place;
use super::shared_time::SharedTime;
use super::sought::Sought;
use super::which_error::{Ranked, first_of};
use crate::ReadError;
use crate::capture::limits::Limits;
use crate::capture_file::Stored;
use crate::storage::partition_files::{ListedEntry, NotFetched};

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
    /// How a request for a file ended that the search has left since, as what had come of it couldn't be used. It counts only if the search ends the read, and only if it goes before some other errors (decision 0200).
    waits: Option<NotFetched>,
    /// `None` if the first failed request ends the search, whatever it says.
    failures: Option<Failures>,
}

/// What follows once a request of a search has failed for good.
#[derive(Debug, Clone, Copy)]
pub(super) enum AfterAFailure {
    /// The search ends with it.
    Ends,
    /// It goes on, if its rules do and another try could have helped. This is how long any request may take. `None` for no limit.
    GoesOn(Option<Duration>),
}

/// The requests of a search that have failed, and that it goes on without (decision 0130, points 8 to 10).
struct Failures {
    shared_time: SharedTime,
    /// The last failure of each file. The one that began the shared time isn't in here, so a file that has failed only then has none.
    of_files: Vec<(usize, NotFetched)>,
}

impl Failures {
    /// Notes the last failure of this file.
    ///
    /// # Errors
    ///
    /// There is no memory for it. In an outage, many files can fail.
    fn notes(&mut self, file: usize, error: NotFetched) -> Result<(), FilesError> {
        let place = self.place_of(file);
        match self.of_files.get_mut(place) {
            Some((same, last)) if *same == file => *last = error,
            _ => {
                (self.of_files.try_reserve(1)).map_err(|_| ReadError::OutOfMemory)?;
                #[expect(
                    clippy::disallowed_methods,
                    reason = "the place is one of the list's or right behind its last, by `partition_point`"
                )]
                self.of_files.insert(place, (file, error));
            }
        }
        Ok(())
    }

    /// The last failure of this file, or the only one that there was. The search is over.
    fn take(&mut self, file: usize) -> Option<NotFetched> {
        let place = self.place_of(file);
        let last = std::mem::take(&mut self.of_files).into_iter().nth(place);
        last.filter(|(same, _)| *same == file)
            .map(|(_, error)| error)
            .or_else(|| self.shared_time.take_the_first())
    }

    /// From the last file of the list back, as most of them fail.
    fn place_of(&self, file: usize) -> usize {
        self.of_files.partition_point(|(other, _)| *other > file)
    }
}

/// What comes next.
pub(super) enum SearchNext<S: Search> {
    /// Bytes of a file have to come first. [`FetchedSearch::are_there`] waits for them.
    AfterAPart(Box<FetchedSearch<S>>),
    /// It is over.
    Over {
        over: Box<Over<'static, S>>,
        in_hand: InHand,
    },
    /// It ends with this.
    Fails(NoMoreFiles),
}

/// The failed requests that a search has in hand when it is over.
#[derive(Default)]
pub(super) struct InHand {
    /// Why no further bytes of the open file come, if none do.
    pub(super) no_more: Option<NoMoreBytes>,
    /// The open file has given all that the search needed of it.
    is_sound: bool,
    /// See [`FetchedSearch::waits`].
    pub(super) waits: Option<NotFetched>,
}

impl InHand {
    /// What counts if the read doesn't go on in the open file, and ends with an error. Nobody needs more of a file that is sound (decision 0130, point 11).
    pub(super) fn at_an_end(self) -> Option<NoMoreBytes> {
        let no_more = self.no_more.filter(|_| !self.is_sound);
        NoMoreBytes::or_what_waits(no_more, self.waits)
    }
}

impl<S: Search> FetchedSearch<S> {
    pub(super) fn new(
        (search, wants): (S, Wants<S::Found>),
        after_a_failure: AfterAFailure,
    ) -> Box<Self> {
        Box::new(Self {
            search,
            wants: Some(wants),
            place: None,
            fetch: None,
            part: None,
            no_more: None,
            failures: match after_a_failure {
                AfterAFailure::Ends => None,
                AfterAFailure::GoesOn(limit) => Some(Failures {
                    shared_time: SharedTime::new(limit),
                    of_files: Vec::new(),
                }),
            },
            waits: None,
        })
    }

    /// Comes back once the next step can be done. If the future is dropped, the fetch goes on with the next call.
    pub(super) async fn are_there(&mut self) {
        if let Some(fetch) = &mut self.fetch {
            self.part = Some(fetch.as_mut().await);
            self.fetch = None;
        }
    }

    /// What has come of the last request, until the next step takes it.
    pub(super) fn arrived(&mut self) -> Option<&mut ArrivedPart> {
        self.part.as_mut()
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
                let in_hand = self.takes_what_it_has();
                let Self { search, place, .. } = *self;
                let over = Over {
                    search,
                    found,
                    place,
                };
                SearchNext::Over {
                    over: Box::new(over),
                    in_hand,
                }
            }
            Err(error) => {
                let mut no_more = self.takes_what_it_has().at_an_end();
                let first = NoMoreBytes::goes_before(&mut no_more, error.rank());
                SearchNext::Fails(first.map_or(error, NoMoreFiles::Request))
            }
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
        if self.fetch.is_some() {
            // Somebody has given up the wait, and asks again. The request is still under way.
            return Ok(None);
        }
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
                Some(Wants::Failed(file)) => return Err(self.failure_of(file)),
                Some(Wants::File(file)) => {
                    sought.next = file.saturating_add(1);
                    self.leaves_the_file();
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
                        Err(why) => self.cannot_be_had(why, file)?,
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
                                self.cannot_be_had(why, file_of(sought))?
                            } else {
                                self.asks_for(part, file_of(sought), source, list)?;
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

    /// Asks for this part of the open file. If the time that the requests share is over, the search is too.
    fn asks_for(
        &mut self,
        part: Range<usize>,
        file: usize,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Result<(), NoMoreFiles> {
        let limit = match &mut self.failures {
            Some(failures) => failures.shared_time.for_a_request(Instant::now()),
            None => Ok(None),
        };
        let limit = limit.map_err(NoMoreFiles::Request)?;
        // clone: the list stays, and the request needs the file's name and version.
        let listed = list.get(file).cloned();
        self.fetch = listed.map(|listed| source.fetches(listed, part, limit));
        self.wants = Some(Wants::Block);
        Ok(())
    }

    fn takes_what_it_has(&mut self) -> InHand {
        InHand {
            no_more: self.no_more.take(),
            is_sound: self.place.as_ref().is_some_and(Place::is_sound),
            waits: self.waits.take(),
        }
    }

    fn leaves_the_file(&mut self) {
        let is_sound = self.place.take().is_some_and(|place| place.is_sound());
        if let Some(NoMoreBytes::Failed(why)) = self.no_more.take().filter(|_| !is_sound) {
            self.waits = Some(first_of(why, self.waits.take()));
        }
    }

    /// The file can't be read, or not on from here.
    fn cannot_be_had(
        &mut self,
        why: NoMoreBytes,
        file: usize,
    ) -> Result<Wants<S::Found>, NoMoreFiles> {
        match why {
            NoMoreBytes::Unavailable(why) => {
                let failed = self.search.has_failed(FilesError::unavailable(why));
                failed.map_err(NoMoreFiles::File)
            }
            NoMoreBytes::Failed(error) => self.goes_on_without(error, file),
        }
    }

    fn goes_on_without(
        &mut self,
        error: NotFetched,
        file: usize,
    ) -> Result<Wants<S::Found>, NoMoreFiles> {
        let Some(failures) = &mut self.failures else {
            return Err(NoMoreFiles::Request(error));
        };
        // Before the note, for which there can be no memory, and before the look at the time.
        if error.must_be_heard() {
            return Err(NoMoreFiles::Request(error));
        }
        let wants = self.search.is_not_heard().map_err(NoMoreFiles::File)?;
        let Some(wants) = wants else {
            return Err(NoMoreFiles::Request(error));
        };
        let failed = failures.shared_time.has_failed(error, Instant::now());
        if let Some(another) = failed.map_err(NoMoreFiles::Request)? {
            failures.notes(file, another).map_err(NoMoreFiles::File)?;
        }
        self.place = None;
        Ok(wants)
    }

    /// See [`Failures::take`].
    fn failure_of(&mut self, file: usize) -> NoMoreFiles {
        let failures = self.failures.as_mut();
        let failure = failures.and_then(|failures| failures.take(file));
        failure.map_or_else(
            || {
                debug_assert!(false, "a request for the file has failed");
                NoMoreFiles::File(FilesError::unavailable(Unavailable::Gone))
            },
            NoMoreFiles::Request,
        )
    }
}

/// The place in the list of the open file.
fn file_of(sought: &Sought) -> usize {
    sought.next.saturating_sub(1)
}
