//! A read of the files of a list from a start that has to be looked for, with each file fetched part by part.
//!
//! By itself, it is the read of files alone. The read of files and hub judges some searches in another way, and asks for them one by one.

use std::borrow::Cow;
use std::sync::Arc;

use super::begun::Begun;
use super::by_steps::{Over, Search};
use super::fetched_files::{FetchedFiles, FilesNext, NoMoreFiles};
use super::fetched_search::{AfterAFailure, FetchedSearch, InHand, SearchNext};
use super::file_source::{FileSource, NoMoreBytes};
use super::files_error::FilesError;
use super::first_checkpoint::FirstCheckpoint;
use super::new_files::FileInTheList;
use super::resume::look_up::LookUp;
use super::resume::{
    AtTheCheckpoint, Ended, EventBehind, Hiding, InTheFiles, Met, Reference, Resume, Side, ended,
};
use super::search::{
    AtNumber, AtOffset, AtTime, FaultsAtTheEnd, HOLDS_NONE, LastInTheFiles, Start,
};
use super::sought::Sought;
use super::which_error::{Rank, Ranked};
use crate::ReadError;
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::live::time_start::MetInTheFiles;
use crate::storage::partition_files::{ListedEntry, NotFetched};

/// See the module. After an error it is at its end.
pub(crate) struct StoredFiles {
    sought: Sought,
    limits: Limits,
    after_a_failure: AfterAFailure,
    /// `None` if nothing is under way: a search is still to be asked for, or the read has ended.
    stage: Option<Stage>,
    /// What a search had in hand at its end, if what follows from that isn't settled yet.
    in_hand: InHand,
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

/// What the step in front of the first item has come to.
pub(crate) enum FirstStep {
    /// Bytes of a file have to come first. [`StoredFiles::are_there`] waits for them.
    AfterAPart,
    /// It is done. [`StoredFiles::first_checkpoint`] has what there is.
    Done,
    /// The search for the end has failed, and the read is over.
    Fail(NoMoreFiles),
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
    /// A read of files alone, over all files of a list with so many. It keeps its first checkpoint itself, and its search goes on after a failed request (decision 0130, point 8).
    #[cfg_attr(
        not(test),
        expect(dead_code, reason = "the reader that a program calls uses it")
    )]
    pub(crate) fn alone(
        files: usize,
        start: Start,
        limits: Limits,
        source: &dyn FileSource,
    ) -> Self {
        let mut read = Self {
            after_a_failure: AfterAFailure::GoesOn(source.limit_of_a_request()),
            ..Self::not_begun(files, limits)
        };
        // clone: the search takes what it looks for, and the checkpoint keeps the start as it was given.
        read.sought.first_checkpoint = FirstCheckpoint::of(start.clone());
        read.looks_for(start);
        read
    }

    /// Over all files of a list with so many, for whoever keeps the first checkpoint. The first failed request ends its search.
    pub(crate) fn new(files: usize, start: Start, limits: Limits) -> Self {
        let mut read = Self::not_begun(files, limits);
        read.looks_for(start);
        read
    }

    /// For a read of files and hub that looks in the files first. At a sequence number, its search goes on after a failed request, and leaves the start to the hub only once
    /// each file that can hold the event with that number has answered (decision 0201). The first failed request ends any other search.
    pub(super) fn beside_a_hub(
        files: usize,
        start: Start,
        limits: Limits,
        source: &dyn FileSource,
    ) -> Self {
        let Start::AtNumber(number) = start else {
            return Self::new(files, start, limits);
        };
        let search = FetchedSearch::new(
            AtNumber::begins_beside_a_hub(number, files),
            AfterAFailure::GoesOn(source.limit_of_a_request()),
        );
        Self {
            stage: Some(Stage::AtNumber(number, search)),
            ..Self::not_begun(files, limits)
        }
    }

    /// For [`Self::looks_for_the_checkpoint`].
    pub(super) fn not_begun(files: usize, limits: Limits) -> Self {
        Self {
            sought: Sought::among(files),
            limits,
            after_a_failure: AfterAFailure::Ends,
            stage: None,
            in_hand: InHand::default(),
        }
    }

    fn looks_for(&mut self, start: Start) {
        let (files, limits) = (self.sought.files, self.limits);
        let then = self.after_a_failure;
        self.stage = Some(match start {
            Start::Earliest => {
                Stage::Onwards(Box::new(FetchedFiles::from_the_earliest(files, limits)))
            }
            Start::Newest => {
                Stage::AtTheEnd(FetchedSearch::new(FaultsAtTheEnd::begins(files), then))
            }
            Start::AtNumber(number) => Stage::AtNumber(
                number,
                FetchedSearch::new(AtNumber::begins(number, files), then),
            ),
            Start::AtTime(time) => {
                Stage::AtTime(FetchedSearch::new(AtTime::begins(time, files), then))
            }
            Start::AtOffset {
                offset,
                sequence_number,
            } => Stage::AtOffset(
                Side::At,
                FetchedSearch::new(AtOffset::begins(offset, sequence_number, files), then),
            ),
            Start::AfterOffset {
                offset,
                sequence_number,
            } => Stage::AtOffset(
                Side::After { merge_time: None },
                FetchedSearch::new(AtOffset::begins(offset, sequence_number, files), then),
            ),
            Start::Resume(resume) => {
                self.sought.takes_the_merge_time(resume.side);
                let search = LookUp::begins(&resume, files);
                Stage::Resumes(Arc::new(resume), FetchedSearch::new(search, then))
            }
        });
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
        if let Looked::AfterAPart = self.begins((source, list)) {
            return FilesNext::AfterAPart;
        }
        let mut files = match self.stage.take() {
            Some(Stage::Onwards(files)) => files,
            Some(Stage::HasFailed(error)) => return FilesNext::Fail(NoMoreFiles::Request(error)),
            None => return FilesNext::End,
            Some(_) => {
                debug_assert!(false, "no search is under way");
                return FilesNext::End;
            }
        };
        let next = files.next(source, list);
        if let Some(last) = files.last_event_in() {
            self.sought.last_event_in = Some(last);
        }
        if let FilesNext::Give(item) = &next
            && self.sought.first_checkpoint.sees(item.events()).is_err()
        {
            let lack = || NoMoreFiles::File(ReadError::OutOfMemory.into());
            return FilesNext::Fail(
                files
                    .into_what_has_ended_it(source, list)
                    .unwrap_or_else(lack),
            );
        }
        self.stage = Some(Stage::Onwards(files));
        next
    }

    /// The step in front of the first item (ITEM-19, decision 0197). At a start at the newest event, this looks for the end of the files. At every other one, it does nothing.
    #[cfg_attr(
        not(test),
        expect(dead_code, reason = "the reader that a program calls uses it")
    )]
    pub(crate) fn finds_the_first_checkpoint(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> FirstStep {
        if self.sought.first_checkpoint.is_unknown() {
            if let Looked::AfterAPart = self.begins((source, list)) {
                return FirstStep::AfterAPart;
            }
            // Then the search has failed, and its error is all that comes. It can take more bytes to say where a new read can start.
            if self.sought.first_checkpoint.is_unknown() {
                match self.next(source, list) {
                    FilesNext::AfterAPart => return FirstStep::AfterAPart,
                    FilesNext::Fail(error) => return FirstStep::Fail(error),
                    FilesNext::End => {}
                    FilesNext::Give(_) => debug_assert!(false, "a failed search gives no item"),
                }
            }
        }
        FirstStep::Done
    }

    /// The checkpoint that stands in front of the first item, or right in front of the first event once that has come out. `None` if there is none, or none yet.
    #[cfg_attr(
        not(test),
        expect(dead_code, reason = "the reader that a program calls uses it")
    )]
    pub(crate) fn first_checkpoint(&self) -> Option<&Start> {
        self.sought.first_checkpoint.start()
    }

    /// As if there were none for the copy of an offset that the first checkpoint needs.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for_the_first_checkpoint(&mut self) {
        self.sought.first_checkpoint.lacks_memory = true;
    }

    /// Goes on with the search for the start, if one is under way. Unless bytes have to come first, none is any more.
    fn begins(&mut self, from: From<'_>) -> Looked<()> {
        match self.stage.take() {
            Some(Stage::LooksUp(_)) => {
                debug_assert!(false, "whoever asked for the search goes on with it");
                Looked::Ends
            }
            over @ (None | Some(Stage::HasFailed(_) | Stage::Onwards(_))) => {
                self.stage = over;
                Looked::Found(())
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
                    begins(sought.begins_at_the_end(over))
                })
            }
            Some(Stage::AtOffset(side, search)) => self.goes_on_with_the_search(
                search,
                from,
                |search| Stage::AtOffset(side, search),
                |sought, over| match over.place.filter(|_| over.found) {
                    Some(place) => begins(sought.begins_on(side, place, over.search.into_offset())),
                    None => Err(over.search.not_found(names_of(from))?),
                },
            ),
            Some(Stage::Resumes(resume, search)) => self.goes_on_with_the_search(
                search,
                from,
                |search| Stage::Resumes(Arc::clone(&resume), search),
                |sought, over| begins(sought.resumes(ended(over), &resume)),
            ),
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
                let search = LookUp::begins(resume, self.sought.files);
                FetchedSearch::new(search, self.after_a_failure)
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
        let looked = self.goes_on_with_the_search(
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
        );
        if let Looked::Found(Err(error)) = &looked {
            let mut waits = std::mem::take(&mut self.in_hand).at_an_end();
            if let Some(why) = NoMoreBytes::goes_before(&mut waits, error.rank()) {
                self.stage = Some(Stage::HasFailed(why));
                return Looked::Ends;
            }
        }
        looked
    }

    /// The read goes on with this event, which a search has found. The next item is its block, or its own error.
    pub(super) fn goes_on_with(&mut self, behind: EventBehind<'static>) {
        let InHand { no_more, waits, .. } = std::mem::take(&mut self.in_hand);
        self.goes_on_from(behind.begins(), no_more, waits);
    }

    /// The read ends with the error of the file that can hold the event of a checkpoint and can't be read. It is the next item.
    pub(super) fn is_hidden(&mut self, hiding: Hiding) {
        let begun = self.sought.is_hidden_by(hiding);
        let waits = std::mem::take(&mut self.in_hand).at_an_end();
        self.goes_on_from(begun, waits, None);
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
            SearchNext::Over { over, in_hand } => match found(&mut self.sought, *over) {
                Ok((found, Some(begun))) => {
                    let InHand { no_more, waits, .. } = in_hand;
                    self.goes_on_from(begun, no_more, waits);
                    return Looked::Found(found);
                }
                Ok((found, None)) => {
                    self.in_hand = in_hand;
                    return Looked::Found(found);
                }
                Err(error) => {
                    let mut no_more = in_hand.at_an_end();
                    if let Some(why) = NoMoreBytes::goes_before(&mut no_more, error.rank()) {
                        self.stage = Some(Stage::HasFailed(why));
                        return Looked::Ends;
                    }
                    error
                }
            },
            SearchNext::Fails(NoMoreFiles::File(error)) => error,
            SearchNext::Fails(NoMoreFiles::Request(error)) => {
                self.stage = Some(Stage::HasFailed(error));
                return Looked::Ends;
            }
        };
        // If the files can't be used, a new start is still looked for.
        self.goes_on_from(Begun::failed(error), None, None);
        Looked::Ends
    }

    /// For a read that has no memory to go on: what it knows already and what goes before that (decision 0200), if there is something. The events that it gave last stay away too, so
    /// this is to be asked before they have come out. It asks for nothing and reads nothing. The
    /// read is over then.
    pub(super) fn take_what_has_ended_it(
        &mut self,
        source: &dyn FileSource,
        list: &[FileInTheList<ListedEntry>],
    ) -> Option<NoMoreFiles> {
        match self.stage.take() {
            Some(Stage::Onwards(files)) => files.into_what_has_ended_it(source, list),
            Some(Stage::HasFailed(why)) => {
                (why.rank() < Rank::Memory).then_some(NoMoreFiles::Request(why))
            }
            _ => {
                let InHand { no_more, waits, .. } = std::mem::take(&mut self.in_hand);
                let mut waits = NoMoreBytes::or_what_waits(no_more, waits);
                let why = NoMoreBytes::goes_before(&mut waits, Rank::Memory);
                why.map(NoMoreFiles::Request)
            }
        }
    }

    /// For a live read that looks into the files, as soon as a part has come: a failure of the strategy or a lack of memory that its request has ended with. It ends the read, whatever the bytes of
    /// that part show, since the reader knows of it before it makes events from them (decisions 0186, point 7, and 0200, point 3).
    pub(super) fn take_what_ends_a_look(&mut self) -> Option<NotFetched> {
        let part = match &mut self.stage {
            Some(Stage::LooksUp(search)) => search.arrived(),
            Some(Stage::Onwards(files)) => files.arrived(),
            _ => None,
        };
        NoMoreBytes::goes_before(&mut part?.no_more, Rank::Other)
    }

    /// The number of the files' next event, if that can't be used, and its time if that can be. No more bytes are needed to know it.
    pub(super) fn unusable_event(&self) -> Option<(i64, Option<Timestamp>)> {
        if let Some(Stage::Onwards(files)) = &self.stage {
            files.unusable_event()
        } else {
            None
        }
    }

    fn goes_on_from(
        &mut self,
        begun: Begun<'static>,
        no_more: Option<NoMoreBytes>,
        waits: Option<NotFetched>,
    ) {
        let files = FetchedFiles::begun(&self.sought, begun, no_more, waits, self.limits);
        self.stage = Some(Stage::Onwards(Box::new(files)));
    }
}

/// Where the files come from, and the list of them.
type From<'l> = (&'l dyn FileSource, &'l [FileInTheList<ListedEntry>]);

fn begins(begun: Result<Begun<'static>, FilesError>) -> Found<()> {
    Ok(((), Some(begun?)))
}

/// The name of a file by its place in the list.
fn names_of((source, list): From<'_>) -> impl Fn(usize) -> Option<Cow<'static, str>> {
    move |file| Some(source.name_of(&list.get(file)?.order).into())
}
