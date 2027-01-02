//! A read of the files of a list from a start that has to be looked for, with each file fetched part by part.
//!
//! By itself, it is the read of files alone. The read of files and hub judges some searches in another way, and asks for them one by one.

use std::borrow::Cow;
use std::sync::Arc;

use super::begun::Begun;
use super::by_steps::{Over, Search};
use super::fetched_files::{FetchedFiles, FilesNext, NoMoreFiles};
use super::fetched_search::{FetchedSearch, SearchNext};
use super::file_source::{FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::new_files::FileInTheList;
use super::resume::look_up::LookUp;
use super::resume::{
    AtTheCheckpoint, Ended, EventBehind, Hiding, InTheFiles, Met, Reference, Resume, Side, ended,
};
use super::search::{
    AtNumber, AtOffset, AtTime, FaultsAtTheEnd, HOLDS_NONE, LastInTheFiles, Start,
};
use super::sought::Sought;
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::event::time::rounded_up;
use crate::live::time_start::MetInTheFiles;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// See the module. After an error it is at its end.
pub(crate) struct StoredFiles {
    sought: Sought,
    limits: Limits,
    /// `None` if nothing is under way: a search is still to be asked for, or the read has ended.
    stage: Option<Stage>,
    /// Why no further bytes come of the file that a search has left open, if none do.
    no_more: Option<NoMoreBytes>,
}

/// How far the read is. Each search has with it what its end needs.
enum Stage {
    AtNumber(i64, Box<FetchedSearch<AtNumber>>),
    AtTime(Box<FetchedSearch<AtTime>>),
    AtTheEnd(Box<FetchedSearch<FaultsAtTheEnd>>),
    AtOffset(Side, Box<FetchedSearch<AtOffset>>),
    Resumes(Arc<Resume>, Box<FetchedSearch<LookUp>>),
    /// The read of files and hub looks for an event.
    LooksUp(Box<FetchedSearch<LookUp>>),
    Onwards(Box<FetchedFiles>),
    /// A request has failed for good, and the program hasn't heard of it yet.
    HasFailed(NotFetched),
}

/// What a search has come to.
pub(super) enum Looked<T> {
    /// Bytes of a file have to come first. [`StoredFiles::are_there`] waits for them.
    AfterAPart,
    Found(T),
    /// It has failed. The next item is its error, and nothing comes before that.
    Ends,
}

/// What a search has found, and where the read goes on, if that is settled.
type Found<T> = Result<(T, Option<Begun<'static>>), FilesError>;

impl StoredFiles {
    /// Over all files of a list with so many.
    pub(crate) fn new(files: usize, start: Start, limits: Limits) -> Self {
        let mut read = Self::not_begun(files, limits);
        read.stage = Some(match start {
            Start::Earliest => {
                Stage::Onwards(Box::new(FetchedFiles::from_the_earliest(files, limits)))
            }
            Start::Newest => Stage::AtTheEnd(FetchedSearch::new(FaultsAtTheEnd::begins(files))),
            Start::AtNumber(number) => {
                Stage::AtNumber(number, FetchedSearch::new(AtNumber::begins(number, files)))
            }
            Start::AtTime(time) => at_a_millisecond(rounded_up(time), files),
            Start::AtOffset {
                offset,
                sequence_number,
            } => Stage::AtOffset(
                Side::At,
                FetchedSearch::new(AtOffset::begins(offset, sequence_number, files)),
            ),
            Start::AfterOffset {
                offset,
                sequence_number,
            } => Stage::AtOffset(
                Side::After { merge_time: None },
                FetchedSearch::new(AtOffset::begins(offset, sequence_number, files)),
            ),
            Start::Resume(resume) => {
                read.sought.takes_the_merge_time(resume.side);
                // clone: the search and what follows from it each need the event.
                let search = LookUp::begins(resume.event.clone(), files);
                Stage::Resumes(Arc::new(resume), FetchedSearch::new(search))
            }
        });
        read
    }

    /// The same at the first event of this time or later.
    pub(super) fn at_a_time(files: usize, time: Timestamp, limits: Limits) -> Self {
        Self {
            stage: Some(at_a_millisecond(time.unix_milliseconds(), files)),
            ..Self::not_begun(files, limits)
        }
    }

    /// For [`Self::looks_for_the_checkpoint`].
    pub(super) fn not_begun(files: usize, limits: Limits) -> Self {
        Self {
            sought: Sought::among(files),
            limits,
            stage: None,
            no_more: None,
        }
    }

    /// As [`FetchedFiles::are_there`].
    pub(crate) async fn are_there(&mut self) {
        match &mut self.stage {
            Some(Stage::AtNumber(_, search)) => search.are_there().await,
            Some(Stage::AtTime(search)) => search.are_there().await,
            Some(Stage::AtTheEnd(search)) => search.are_there().await,
            Some(Stage::AtOffset(_, search)) => search.are_there().await,
            Some(Stage::Resumes(_, search) | Stage::LooksUp(search)) => search.are_there().await,
            Some(Stage::Onwards(files)) => files.are_there().await,
            Some(Stage::HasFailed(_)) | None => {}
        }
    }

    /// As [`FetchedFiles::next`].
    pub(crate) fn next(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> FilesNext {
        let from = (source, list);
        let looked = match self.stage.take() {
            None => return FilesNext::End,
            Some(Stage::HasFailed(error)) => {
                return FilesNext::Fail(NoMoreFiles::Request(error));
            }
            Some(Stage::LooksUp(_)) => {
                debug_assert!(false, "whoever asked for the search goes on with it");
                return FilesNext::End;
            }
            Some(Stage::Onwards(mut files)) => {
                let next = files.next(source, list);
                if let Some(last) = files.last_event_in() {
                    self.sought.last_event_in = Some(last);
                }
                self.stage = Some(Stage::Onwards(files));
                return next;
            }
            Some(Stage::AtNumber(number, search)) => self.goes_on_with_the_search(
                search,
                from,
                |search| Stage::AtNumber(number, search),
                |sought, over| begins(Ok(sought.begins_at_a_number(number, over))),
            ),
            Some(Stage::AtTime(search)) => {
                self.goes_on_with_the_search(search, from, Stage::AtTime, |sought, over| {
                    begins(sought.begins_at_a_time(over))
                })
            }
            Some(Stage::AtTheEnd(search)) => {
                self.goes_on_with_the_search(search, from, Stage::AtTheEnd, |sought, over| {
                    begins(sought.begins_at_the_end(over.found))
                })
            }
            Some(Stage::AtOffset(side, search)) => self.goes_on_with_the_search(
                search,
                from,
                |search| Stage::AtOffset(side, search),
                |_, over| match over.place.filter(|_| over.found) {
                    Some(place) => begins(Begun::on(side, place)),
                    None => Err(over.search.not_found(names_of(from))?),
                },
            ),
            Some(Stage::Resumes(resume, search)) => self.goes_on_with_the_search(
                search,
                from,
                |search| Stage::Resumes(Arc::clone(&resume), search),
                |sought, over| begins(sought.resumes(ended(over), &resume)),
            ),
        };
        match looked {
            Looked::AfterAPart => FilesNext::AfterAPart,
            Looked::Found(()) | Looked::Ends => self.next(source, list),
        }
    }

    /// The place in the list of the file with the last event that came out.
    pub(super) fn last_event_in(&self) -> Option<usize> {
        self.sought.last_event_in
    }

    /// What the search for a time has passed over. To be taken once the first item has come, or none has.
    pub(super) fn take_what_it_has_met(&mut self) -> MetInTheFiles {
        std::mem::take(&mut self.sought.met)
    }

    /// The last event of the files. To be taken once a start at a number or at a time has found none from there on.
    pub(super) fn take_their_last_event(&mut self) -> Option<LastInTheFiles> {
        self.sought.last.take()
    }

    /// Looks for the event of a checkpoint, for a read that can ask the hub for it too (decision 0177). If the files settle it by themselves, the next item is what follows from
    /// that.
    pub(super) fn looks_for_the_checkpoint(
        &mut self,
        resume: &Resume,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Looked<AtTheCheckpoint<'static>> {
        self.looks_up(resume, (source, list), Sought::settles_the_checkpoint)
    }

    /// Looks for an event that the hub has given (decision 0055, point 11). If the files hold it too, the next item is what comes from there on, or from right behind it.
    /// Otherwise this read of them is over.
    pub(super) fn looks_for_the_hubs_event(
        &mut self,
        resume: &Resume,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Looked<InTheFiles> {
        self.looks_up(resume, (source, list), Sought::has_the_hubs_event)
    }

    fn looks_up<T>(
        &mut self,
        resume: &Resume,
        from: From<'_>,
        judged: impl FnOnce(&mut Sought, (Ended<'static>, Met), &Resume) -> Found<T>,
    ) -> Looked<T> {
        let search = match self.stage.take() {
            Some(Stage::LooksUp(search)) => search,
            _ => {
                self.sought.takes_the_merge_time(resume.side);
                // clone: the search and what follows from it each need the event.
                FetchedSearch::new(LookUp::begins(resume.event.clone(), self.sought.files))
            }
        };
        self.goes_on_with_the_search(search, from, Stage::LooksUp, |sought, over| {
            judged(sought, ended(over), resume)
        })
    }

    /// Looks for the offset at which this read starts. This is the event with it, or the error if no file has it. The next item is what comes from there on.
    pub(super) fn begins_at_its_offset(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Looked<Result<(Reference, Side), FilesError>> {
        let Some(Stage::AtOffset(side, search)) = self.stage.take() else {
            debug_assert!(false, "the read starts at an offset");
            return Looked::Found(Err(HOLDS_NONE));
        };
        let from = (source, list);
        self.goes_on_with_the_search(
            search,
            from,
            |search| Stage::AtOffset(side, search),
            |sought, over| {
                let Some(place) = over.place.filter(|_| over.found) else {
                    return Ok((Err(over.search.not_found(names_of(from))?), None));
                };
                let offset = over.search.into_offset();
                let (event, begun) = sought.begins_at_an_offset(place, offset, side)?;
                Ok((Ok((event, side)), Some(begun)))
            },
        )
    }

    /// The read goes on with this event, which a search has found. The next item is its block, or its own error.
    pub(super) fn goes_on_with(&mut self, behind: EventBehind<'static>) {
        let no_more = self.no_more.take();
        self.goes_on_from(behind.begins(), no_more);
    }

    /// The read ends with the error of the file that can hold the event of a checkpoint and can't be read. It is the next item.
    pub(super) fn is_hidden(&mut self, hiding: Hiding) {
        let begun = self.sought.is_hidden_by(hiding);
        self.goes_on_from(begun, None);
    }

    /// `stage` is where the search waits for bytes, and `found` says what follows from its end.
    fn goes_on_with_the_search<S: Search, T>(
        &mut self,
        search: Box<FetchedSearch<S>>,
        (source, list): From<'_>,
        stage: impl FnOnce(Box<FetchedSearch<S>>) -> Stage,
        found: impl FnOnce(&mut Sought, Over<'static, S>) -> Found<T>,
    ) -> Looked<T> {
        let error = match search.next(&mut self.sought, source, list, self.limits) {
            SearchNext::AfterAPart(search) => {
                self.stage = Some(stage(search));
                return Looked::AfterAPart;
            }
            SearchNext::Over(over, no_more) => match found(&mut self.sought, *over) {
                Ok((found, Some(begun))) => {
                    self.goes_on_from(begun, no_more);
                    return Looked::Found(found);
                }
                Ok((found, None)) => {
                    self.no_more = no_more;
                    return Looked::Found(found);
                }
                Err(error) => error,
            },
            SearchNext::Fails(NoMoreFiles::File(error)) => error,
            SearchNext::Fails(NoMoreFiles::Request(error)) => {
                self.stage = Some(Stage::HasFailed(error));
                return Looked::Ends;
            }
        };
        // If the files can't be used, a new start is still looked for.
        self.goes_on_from(Begun::failed(error), None);
        Looked::Ends
    }

    fn goes_on_from(&mut self, begun: Begun<'static>, no_more: Option<NoMoreBytes>) {
        let files = FetchedFiles::begun(&self.sought, begun, no_more, self.limits);
        self.stage = Some(Stage::Onwards(Box::new(files)));
    }
}

/// Where the files come from, and the list of them.
type From<'l> = (&'l dyn FileSource, &'l [FileInTheList<ListedEntry>]);

fn at_a_millisecond(time: i64, files: usize) -> Stage {
    Stage::AtTime(FetchedSearch::new(AtTime::begins(time, files)))
}

fn begins(begun: Result<Begun<'static>, FilesError>) -> Found<()> {
    Ok(((), Some(begun?)))
}

/// The name of a file by its place in the list.
fn names_of((source, list): From<'_>) -> impl Fn(usize) -> Option<Cow<'static, str>> {
    move |file| Some(source.name_of(&list.get(file)?.order).into())
}
