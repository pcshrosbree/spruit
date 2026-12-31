//! Reads one partition as one stream: first its files, and then its hub.
//!
//! The rules on where events are stand in `join.rs`, and those for the hub's events in `live/steps.rs`. This drives the two readers. One
//! receiver is open at most. Whatever does not fit ends the read with an error. Once it is live, it never goes back to the files.
//!
//! What is different at a start at a sequence number stands in `joined_read/at_a_number.rs`, at an offset in `joined_read/at_an_offset.rs`, and at a checkpoint in
//! `joined_read/from_a_checkpoint.rs`. What the read does once the files have run out stands in `joined_read/at_the_end.rs`, and once Capture has stalled, in
//! `joined_read/at_a_stall.rs`.

mod at_a_number;
mod at_a_stall;
mod at_an_offset;
pub(crate) mod at_the_end;
mod from_a_checkpoint;

use std::collections::VecDeque;
use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::behind_the_files::{BehindTheFiles, WaitTimes};
use super::files_error::{FilesError, copied};
use super::join::{Beginning, Known, beginning};
use super::known_events::KnownEvents;
use super::memory_read::MemoryRead;
use super::resume::{Reference, Resume};
use super::search::LastInTheFiles;
use super::{FilesRead, Gap, GapReason, Item};
use crate::ReadError;
use crate::event::EventHubsEvent;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::hub_tries::HubAccess;
use crate::live::jump_check::Heard;
use crate::live::live_read::{
    HubMismatch, HubsWord, LiveRead, LiveReadError, OffsetStart, Trouble,
};
use crate::live::number_start::{NumberStart, SoughtStart};
use crate::live::steps::LiveStart;
use crate::retry::clock::passes;
use crate::storage::partition_files::NotFetched;
use at_a_number::{FirstOfTheFiles, FirstOfTheHub, FoundInTheFiles, HowFar, Purpose};
use at_a_stall::are_there_beside;
use at_the_end::{LaterFiles, Listing, NewFiles, Waiting};
use from_a_checkpoint::{AskedForTheNewest, Checkpoint};

/// Where an item's events come from (ITEM-4).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Origin {
    Files,
    Live,
}

/// What the read gives.
#[derive(Debug)]
pub(crate) enum JoinedItem {
    /// At least one.
    Events {
        origin: Origin,
        events: EventBatch,
    },
    Gap(Gap),
    ModeChange(ModeChange),
}

/// Why the stream goes on in the hub (ITEM-12).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum WhyLive {
    /// The hub has the last event of the files, and nothing says that it is ahead of them for good.
    CaughtUp,
    /// The hub has been ahead for the silence time of the files, and no file has brought an event.
    FilesStalled,
}

impl WhyLive {
    /// The word that the specification has for it.
    pub(crate) const fn word(self) -> &'static str {
        match self {
            Self::CaughtUp => "caught-up",
            Self::FilesStalled => "files-stalled",
        }
    }
}

/// The stream goes on in the other source (ITEM-9 to ITEM-12). So far, that is always from the files to the hub.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ModeChange {
    pub(crate) reason: WhyLive,
    /// The number of the last event of the files. The two sources were joined by it, unless a gap item follows that says that the hub has lost it.
    pub(crate) reference: i64,
}

/// Why the read gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum JoinedReadError {
    #[error(transparent)]
    Files(#[from] FilesError),
    /// New files were looked for, or one was to be fetched.
    #[error(transparent)]
    Storage(NotFetched),
    #[error(transparent)]
    Hub(#[from] LiveReadError),
    /// The hub may have been away all that time. Then the trouble says why.
    #[error("the hub gave no event for {} seconds{}", .time.as_secs_f64(), .trouble.map(|trouble| format!("; the last trouble: {trouble}")).unwrap_or_default())]
    NoAnswer {
        time: Duration,
        trouble: Option<Trouble>,
    },
    /// The words leave the offsets out: they can be any text.
    #[error(
        "the files and the hub hold two events under the sequence number {}: that of the files was enqueued at {}, and the hub's at {}",
        .files.position.sequence_number, .files.position.enqueued_time, .hub.position.enqueued_time
    )]
    TwoEvents { files: Reference, hub: Reference },
    /// The same, but the offset of the hub's event can't be used. So the error has none.
    #[error(
        "the files and the hub hold two events under the sequence number {}: that of the files was enqueued at {}, and the hub's, whose offset can't be used, at {}",
        .files.position.sequence_number, .files.position.enqueued_time, .hub.enqueued_time
    )]
    TwoEventsOneWithoutOffset {
        files: Reference,
        hub: EventPosition,
    },
    /// Within one history, the hub has had each event of the files. So this is another one, or the hub's answers are old.
    #[error(
        "the files and the hub do not fit together: the files hold an event with the sequence number {}{}, but {}",
        .files.sequence_number, .files.enqueued_time.map(|time| format!(", enqueued at {time}")).unwrap_or_default(),
        .hub.as_ref().map_or_else(|| "the hub says that the partition never had one".to_owned(), |hub| {
            format!("the newest one of the hub has the number {}, enqueued at {}", hub.position.sequence_number, hub.position.enqueued_time)
        })
    )]
    HubBehindTheFiles {
        /// The last one that was in hand, or the last one of the files.
        files: LastInTheFiles,
        /// Its newest one, by its last answer. `None` if it says that the partition never had one.
        hub: Option<Reference>,
    },
    #[error(
        "the hub seems to have begun its sequence numbers anew: its first event has the number {} and was enqueued at {}, but that of the \
         files has the number {} and was enqueued at {}",
        .hub.sequence_number, .hub.enqueued_time, .files.sequence_number, .files.enqueued_time
    )]
    TwoHistories {
        files: EventPosition,
        hub: EventPosition,
    },
    /// So far, only a read of files alone can do that (decision 0076).
    #[error("a read of files and hub can't go past files that can't be read; this isn't built yet")]
    PastUnreadable,
    /// Neither source has the event at which the read was to start (ITEM-19).
    #[error("{files}; {hub}")]
    OffsetNotFound {
        /// Always [`FilesError::OffsetNotFound`]. Its number is that of the first event with the offset that either source has given.
        files: FilesError,
        hub: HubsWord,
    },
    #[error(
        "an event is missing: at the beginning, one of the two sources held one with the sequence number {}, enqueued at {}{}",
        .missing.sequence_number, .missing.enqueued_time, .last_sequence_number.map(|last| format!("; the last one that came out has the number {last}")).unwrap_or_default()
    )]
    WouldMiss {
        missing: EventPosition,
        last_sequence_number: Option<i64>,
    },
}

/// How long the read waits, by the set times of decision 0067 and the time between two listings.
#[derive(Debug, Clone, Copy)]
pub(crate) struct JoinedTimes {
    /// So long the hub has to give what is asked for.
    pub(crate) answer: Duration,
    /// Once the files have run out.
    pub(crate) waits: WaitTimes,
}

/// The last event of the files that was given.
struct Last {
    event: Reference,
    /// In milliseconds since 1970. `None` for the event behind which the read began, which the program hasn't had.
    merge_time: Option<i64>,
}

/// A read of the hub whose first event is waited for.
struct Asked<P: HubPartition> {
    read: LiveRead<P>,
    /// Since when the hub is being opened.
    since: Option<Instant>,
}

/// The files, by where the read of them began.
enum FilesPart<'f> {
    FromTheEarliest(MemoryRead<'f>),
    FromAPlace(FilesRead<'f>),
}

impl Iterator for FilesPart<'_> {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        match self {
            Self::FromTheEarliest(files) => files.next(),
            Self::FromAPlace(files) => files.next(),
        }
    }
}

impl FilesPart<'_> {
    fn last_event_in(&self) -> Option<usize> {
        match self {
            Self::FromTheEarliest(files) => files.last_event_in(),
            Self::FromAPlace(files) => files.last_event_in(),
        }
    }
}

/// How far the read is.
enum Phase<'f, P: HubPartition> {
    NotBegun(Box<FilesPart<'f>>),
    /// The read starts at a number.
    NotBegunAtANumber {
        files: Box<FilesRead<'f>>,
        start: SoughtStart,
    },
    /// The files don't hold the number. The hub is asked whether it has come as far as they have.
    AsksHowFar {
        question: Box<HowFar>,
        found: Box<FoundInTheFiles<'f>>,
    },
    /// The files begin behind the number, and the hub is opened there.
    LooksForTheStart {
        first: Box<FirstOfTheFiles<'f>>,
        start: SoughtStart,
        number: Box<NumberStart>,
        purpose: Purpose,
        hub: Box<Asked<P>>,
    },
    /// It gave no event before that of the files, and is asked what it has removed.
    AsksWhatHasGone {
        question: Box<HowFar>,
        first: Box<FirstOfTheFiles<'f>>,
        of_the_hub: Box<FirstOfTheHub>,
    },
    /// The read goes on from a checkpoint that names an event.
    NotBegunAtACheckpoint {
        files: Box<FilesRead<'f>>,
        resume: Box<Resume>,
    },
    /// The files don't hold that event, and the hub is asked for it.
    LooksForTheCheckpoint {
        found: Box<Checkpoint<'f>>,
        hub: Box<Asked<P>>,
    },
    /// The hub gives nothing, and a damaged file can hold the event. So the hub is asked for its newest one.
    AsksForTheNewest {
        question: Box<AskedForTheNewest>,
        found: Box<Checkpoint<'f>>,
        hub: Box<LiveRead<P>>,
    },
    /// The read starts at an offset, and the hub is opened there first.
    LooksForTheOffset {
        files: Box<FilesRead<'f>>,
        hub: Box<LiveRead<P>>,
    },
    /// The files' first events are there. They wait until it is known where the hub begins.
    LooksAtTheHub {
        files: Box<FilesPart<'f>>,
        first: Box<EventBatch>,
        hub: Box<Asked<P>>,
    },
    InTheFiles(Box<FilesPart<'f>>),
    /// The files have run out, and the hub is asked for their last event.
    Switches {
        last: Box<Last>,
        hub: Box<Asked<P>>,
    },
    /// It has given nothing, and is asked for its newest event.
    AsksWhatCameBehind {
        question: Box<AskedForTheNewest>,
        last: Box<Last>,
    },
    /// Nothing is due. The read stays behind this event.
    StaysBehind {
        last: Box<Last>,
    },
    /// The files are listed anew.
    Lists {
        last: Box<Last>,
        listing: Box<Listing>,
        /// A read of the hub that the program needs.
        hub: Option<Box<Asked<P>>>,
    },
    ReadsNewFiles {
        files: Box<NewFiles>,
        hub: Option<Box<Asked<P>>>,
    },
    /// The hub was out of reach for the whole silence of the files. Now it has the time that it has for all tries (decision 0110, point 12).
    NeedsTheHub {
        last: Box<Last>,
        hub: Box<Asked<P>>,
    },
    /// Capture has stalled, and the hub is to be read from the last event of the files on. It isn't known yet whether it still has that one.
    Forces {
        last: Box<Last>,
        hub: Box<Asked<P>>,
        listing: Option<Box<Listing>>,
    },
    InTheHub(Box<LiveRead<P>>),
    Over,
}

/// See the module. After an error it is at its end.
pub(crate) struct JoinedRead<'f, P: HubPartition> {
    partition: P,
    times: JoinedTimes,
    access: HubAccess,
    max_map_entries: u64,
    file_count: usize,
    phase: Phase<'f, P>,
    /// The events that the read knows of and hasn't given, each with why it can't be used, if it can't. That ends the read if the stream would go past it.
    known: KnownEvents<JoinedReadError>,
    /// The two events, if the hub has given another one under a number of the files, at a start at an offset or at a check, and no check has found the files' last one since.
    disagrees: Option<Box<HubMismatch>>,
    /// The greatest number of a later event that the hub has given or named meanwhile. It shows that the hub is ahead of the files, and nothing else: once the read is live, such
    /// an event is not missing.
    named_as_it_disagreed: Option<i64>,
    later: LaterFiles,
    rules: BehindTheFiles,
    /// What the hub has said at a start at a number. Every read of it goes by that too.
    heard: Heard,
    /// `None` until the files have given an event, and again once the hub is asked for it.
    last_of_the_files: Option<Last>,
    last_sequence_number: Option<i64>,
    ready: VecDeque<Result<JoinedItem, JoinedReadError>>,
}

impl<P: HubPartition> fmt::Debug for JoinedRead<'_, P> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("JoinedRead")
            .field("last_sequence_number", &self.last_sequence_number)
            .finish_non_exhaustive()
    }
}

impl<P: HubPartition + HubQuestion> Asked<P>
where
    P::Receiver: 'static,
{
    /// Whether the first event has come, or the read of the hub has ended. Otherwise the answer time is over. It covers the whole look, with all its
    /// openings (decision 0067, point 2). If the future is dropped, it runs on.
    async fn answers(&mut self, answer_time: Duration) -> bool {
        let since = *self.since.get_or_insert_with(Instant::now);
        tokio::select! {
            // An event that is there counts, however late the program looks: after a long absence, one look has to be enough.
            biased;
            () = self.read.meets_the_first_event() => true,
            () = passes(since, answer_time) => false,
        }
    }
}

impl<'f, P: HubPartition + HubQuestion + Clone> JoinedRead<'f, P>
where
    P::Receiver: 'static,
{
    /// `files` begins at the earliest event. The hub has the answer time to give its first event, at the beginning and at the switch, and as long again
    /// to answer at a jump in its numbers.
    pub(crate) fn new(
        files: MemoryRead<'f>,
        later: LaterFiles,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = files.file_count();
        let phase = Phase::NotBegun(Box::new(FilesPart::FromTheEarliest(files)));
        Self::begins_with(
            phase,
            file_count,
            later,
            partition,
            max_map_entries,
            times,
            access,
        )
    }

    /// The read starts at a sequence number (ITEM-19). `files` begins at the same one. A start at the newest event is none for this: it begins in the hub, whatever
    /// the files hold. The rest is as at [`Self::new`], and the hub has as long to answer
    /// each question about the start.
    pub(crate) fn at_a_number(
        files: FilesRead<'f>,
        later: LaterFiles,
        start: SoughtStart,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = files.file_count();
        let phase = Phase::NotBegunAtANumber {
            files: Box::new(files),
            start,
        };
        Self::begins_with(
            phase,
            file_count,
            later,
            partition,
            max_map_entries,
            times,
            access,
        )
    }

    /// The read goes on from a checkpoint that names an event (ITEM-19, decision 0177). The hub has the answer time to give it, if the files don't hold it.
    pub(crate) fn from_a_checkpoint(
        files: FilesRead<'f>,
        later: LaterFiles,
        resume: Resume,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = files.file_count();
        let phase = Phase::NotBegunAtACheckpoint {
            files: Box::new(files),
            resume: Box::new(resume),
        };
        Self::begins_with(
            phase,
            file_count,
            later,
            partition,
            max_map_entries,
            times,
            access,
        )
    }

    /// The read starts at or after an offset (ITEM-19). `files` begins at the same one. The hub is asked first, and has the answer time for that. The rest is as at
    /// [`Self::new`].
    pub(crate) fn at_an_offset(
        files: FilesRead<'f>,
        later: LaterFiles,
        start: OffsetStart,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = files.file_count();
        let hub = LiveRead::at_an_offset(
            partition.clone(),
            start,
            max_map_entries,
            times.answer,
            access.clone(),
        );
        let phase = Phase::LooksForTheOffset {
            files: Box::new(files),
            hub: Box::new(hub),
        };
        Self::begins_with(
            phase,
            file_count,
            later,
            partition,
            max_map_entries,
            times,
            access,
        )
    }

    fn begins_with(
        phase: Phase<'f, P>,
        file_count: usize,
        later: LaterFiles,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        Self {
            partition,
            times,
            access,
            max_map_entries,
            file_count,
            phase,
            known: KnownEvents::default(),
            disagrees: None,
            named_as_it_disagreed: None,
            later,
            rules: BehindTheFiles::new(times.waits, false),
            heard: Heard::default(),
            last_of_the_files: None,
            last_sequence_number: None,
            ready: VecDeque::new(),
        }
    }

    /// The next item. An error is the last thing that comes, and `None` follows.
    ///
    /// If the future is dropped, nothing is lost, and the next call goes on where it was.
    pub(crate) async fn next(&mut self) -> Option<Result<JoinedItem, JoinedReadError>> {
        loop {
            if let Some(ready) = self.ready.pop_front() {
                return Some(ready);
            }
            if matches!(self.phase, Phase::Over) {
                return None;
            }
            // Nothing is taken out of the phase before a wait is over.
            let has_answered = match &mut self.phase {
                Phase::LooksAtTheHub { hub, .. }
                | Phase::Switches { hub, .. }
                | Phase::LooksForTheStart { hub, .. }
                | Phase::LooksForTheCheckpoint { hub, .. }
                | Phase::NeedsTheHub { hub, .. } => {
                    let has_answered = hub.answers(self.times.answer).await;
                    // It counts for the whole read, whatever comes of this look.
                    let heard = hub.read.what_the_hub_said();
                    self.hears(heard);
                    has_answered
                }
                Phase::AsksForTheNewest { question, .. }
                | Phase::AsksWhatCameBehind { question, .. } => {
                    question.is_told(&self.partition, self.times.answer).await;
                    true
                }
                Phase::AsksHowFar { question, .. } | Phase::AsksWhatHasGone { question, .. } => {
                    question.is_told(&self.partition, self.times.answer).await;
                    true
                }
                Phase::LooksForTheOffset { hub, .. } => {
                    hub.meets_the_offset().await;
                    true
                }
                Phase::Forces { hub, listing, .. } => {
                    hub.decides(listing, &self.rules).await;
                    let heard = hub.read.what_the_hub_said();
                    self.hears(heard);
                    true
                }
                Phase::StaysBehind { .. } => {
                    let waiting = Waiting::begins(&mut self.rules);
                    passes(waiting.since(), waiting.left()).await;
                    true
                }
                Phase::Lists { listing, .. } => {
                    listing.is_there().await;
                    true
                }
                Phase::ReadsNewFiles { files, hub } => {
                    are_there_beside(files, hub.as_deref_mut()).await;
                    if let Some(hub) = hub.as_mut().filter(|hub| hub.read.is_deciding()) {
                        let heard = hub.read.what_the_hub_said();
                        self.hears(heard);
                    }
                    true
                }
                Phase::InTheHub(read) => {
                    match read.next().await {
                        Some(Ok(item)) => self.gives(Origin::Live, item),
                        Some(Err(error)) => self.fails(error),
                        None => self.phase = Phase::Over,
                    }
                    continue;
                }
                Phase::NotBegun(_)
                | Phase::NotBegunAtANumber { .. }
                | Phase::NotBegunAtACheckpoint { .. }
                | Phase::InTheFiles(_)
                | Phase::Over => false,
            };
            self.goes_on(has_answered);
        }
    }

    /// Takes over all that the hub has said by now, whatever it was asked for. An event that it has named exists, so the files may not go past it without a word
    /// (decision 0187, point 6). While it disagrees, nothing of it is remembered, and once the read is live, an event of another history isn't missing.
    fn hears(&mut self, heard: Heard) {
        if self.disagrees.is_some() {
            self.named_as_it_disagreed = self.named_as_it_disagreed.max(heard.greatest_newest());
            return;
        }
        self.heard = heard;
        for named in heard.still_to_come() {
            self.known.is_named(named);
        }
    }

    /// The next step. `has_answered` says whether the hub has given what the phase waits for, or its time is over.
    fn goes_on(&mut self, has_answered: bool) {
        match std::mem::replace(&mut self.phase, Phase::Over) {
            Phase::NotBegun(files) => self.begins(files),
            Phase::NotBegunAtANumber { files, start } => self.begins_at_a_number(files, start),
            Phase::NotBegunAtACheckpoint { files, resume } => {
                self.begins_at_a_checkpoint(files, *resume);
            }
            Phase::LooksForTheCheckpoint { found, hub } => {
                self.has_looked_for_the_checkpoint(has_answered, *found, hub.read);
            }
            Phase::AsksForTheNewest {
                question,
                found,
                hub,
            } => self.is_told_the_newest(*question, *found, *hub),
            Phase::AsksHowFar { question, found } => self.is_told_how_far(*question, *found),
            Phase::LooksForTheStart {
                first,
                start,
                number,
                purpose,
                hub,
            } => {
                let number = (start, *number);
                self.has_looked_for_the_start(has_answered, *first, number, purpose, hub.read);
            }
            Phase::AsksWhatHasGone {
                question,
                first,
                of_the_hub,
            } => self.is_told_what_has_gone(*question, *first, *of_the_hub),
            Phase::LooksForTheOffset { files, hub } => {
                self.has_looked_for_the_offset(files, *hub);
            }
            Phase::InTheFiles(files) => self.goes_on_in(files),
            Phase::LooksAtTheHub { hub, .. } if !has_answered => {
                self.fails(self.no_answer(hub.read.trouble()));
            }
            Phase::LooksAtTheHub { files, first, hub } => self.has_looked(files, *first, hub.read),
            Phase::Switches { last, hub } if !has_answered => {
                self.has_checked_in_vain(last, hub.read)
            }
            Phase::Switches { last, hub } => self.joins(last, hub.read, false),
            Phase::AsksWhatCameBehind { question, last } => {
                self.is_told_what_came_behind(*question, last);
            }
            Phase::StaysBehind { last } => self.goes_on_behind(last),
            Phase::Lists { last, listing, hub } => self.has_listed(last, *listing, hub),
            Phase::ReadsNewFiles { files, hub } => self.reads_beside_the_switch(files, hub),
            Phase::NeedsTheHub { last, hub } if !has_answered => {
                self.still_needs_the_hub(last, hub);
            }
            Phase::NeedsTheHub { last, hub } => self.joins(last, hub.read, true),
            Phase::Forces { last, hub, listing } => self.decides_the_switch(last, hub, listing),
            // Neither comes here.
            hub @ Phase::InTheHub(_) => self.phase = hub,
            Phase::Over => {}
        }
    }

    /// How many files the list had. Without any, the read is one of the hub alone, and nothing in the stream says so.
    pub(crate) fn file_count(&self) -> usize {
        self.file_count
    }

    fn asks(&self, start: LiveStart) -> LiveRead<P> {
        let partition = self.partition.clone();
        let access = self.access.clone();
        let mut read = LiveRead::new(
            partition,
            start,
            self.max_map_entries,
            self.times.answer,
            access,
        );
        for event in self.known.events() {
            read.remembers(event);
        }
        read.has_heard(self.heard);
        read
    }

    fn asks_for_the_first_event(&self, start: LiveStart) -> Box<Asked<P>> {
        Box::new(Asked {
            read: self.asks(start),
            since: None,
        })
    }

    fn no_answer(&self, trouble: Option<Trouble>) -> JoinedReadError {
        JoinedReadError::NoAnswer {
            time: self.times.answer,
            trouble,
        }
    }

    fn begins(&mut self, mut files: Box<FilesPart<'f>>) {
        match files.next() {
            Some(Ok(Item::Events(first))) => {
                let hub = self.asks_for_the_first_event(LiveStart::Earliest);
                let first = Box::new(first);
                self.phase = Phase::LooksAtTheHub { files, first, hub };
            }
            Some(Ok(Item::Gap(gap))) => {
                self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                self.phase = Phase::NotBegun(files);
            }
            Some(Err(error)) => self.fails(error),
            // No file has an event, so there is nothing to compare with.
            None => self.phase = Phase::InTheHub(Box::new(self.asks(LiveStart::Earliest))),
        }
    }

    /// The hub's first event is there, or its read has ended.
    fn has_looked(&mut self, files: Box<FilesPart<'f>>, first: EventBatch, mut hub: LiveRead<P>) {
        let Some(hubs_first) = hub.take_first() else {
            // Nothing but an error comes without an event here.
            match hub.take_ready() {
                Some(Err(error)) => self.fails(error),
                Some(Ok(_)) | None => self.fails(self.no_answer(hub.trouble())),
            }
            return;
        };
        let Some(files_first) = first.events().next() else {
            // A block without an event is never given.
            self.phase = Phase::NotBegun(files);
            return;
        };
        let (in_the_files, in_the_hub) = (place_of(&files_first), hubs_first.position);
        match beginning(in_the_files, in_the_hub) {
            Beginning::InTheFiles => {
                // The receiver closes before the first event comes out.
                drop(hub);
                self.known.is_from_the_start(Known::Event(in_the_hub), None);
                self.phase = Phase::InTheFiles(files);
                self.gives(Origin::Files, Item::Events(first));
            }
            Beginning::InTheHub => {
                self.known
                    .is_from_the_start(Known::Event(in_the_files), None);
                // No event behind the hub's first one has been looked at yet.
                hub.remembers(in_the_files);
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Beginning::TwoEvents => {
                self.ready.push_back(Ok(JoinedItem::Gap(Gap {
                    reason: GapReason::PositionMismatch,
                    last_known: None,
                    next_found: None,
                })));
                match written_down(&files_first, String::new()) {
                    Ok(files) => self.fails(JoinedReadError::TwoEvents {
                        files,
                        hub: hubs_first,
                    }),
                    Err(error) => self.fails(error),
                }
            }
            Beginning::TwoHistories => self.fails(JoinedReadError::TwoHistories {
                files: in_the_files,
                hub: in_the_hub,
            }),
        }
    }

    fn goes_on_in(&mut self, mut files: Box<FilesPart<'f>>) {
        match files.next() {
            Some(Ok(item)) => {
                self.phase = Phase::InTheFiles(files);
                self.gives(Origin::Files, item);
            }
            Some(Err(error)) => self.fails(error),
            None => {
                let Some(last) = self.last_of_the_files.take() else {
                    // The files have given an event, or the read would not be in them.
                    self.phase = Phase::InTheHub(Box::new(self.asks(LiveStart::Earliest)));
                    return;
                };
                self.comes_to_the_end(last, files.last_event_in(), self.times.waits);
            }
        }
    }

    /// Hands an item on, up to where the stream would go past the remembered event without it.
    fn gives(&mut self, origin: Origin, item: Item) {
        if origin == Origin::Live {
            self.known.named_ones_are_the_hubs();
        }
        let mut events = match item {
            Item::Events(events) => events,
            Item::Gap(gap) => {
                if let GapReason::EventUnreadable { event } = gap.reason
                    && let Err((missing, fault)) = self.known.meets(event)
                {
                    self.misses(missing, fault);
                } else {
                    // What the hub has lost, the files can still hold, and the read doesn't look there again yet (ITEM-18, "A lost place"). So an item that names the next
                    // event doesn't cover one of the files that is known by its number alone. The error for its time would never come out.
                    let is_of_the_files = matches!(
                        self.known.fault_from_the_start(),
                        Some(JoinedReadError::Files(_))
                    );
                    if gap.reason == GapReason::LivePositionMissing {
                        self.known
                            .are_covered(gap.next_found.is_none() || !is_of_the_files);
                    }
                    self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                }
                return;
            }
        };
        let mut count = 0_usize;
        let mut missing = None;
        let mut last = None;
        for event in events.events() {
            if let Err(remembered) = self.known.meets(place_of(&event)) {
                missing = Some(remembered);
                break;
            }
            count = count.saturating_add(1);
            last = Some(event);
        }
        if let Some(event) = last {
            self.last_sequence_number = Some(event.sequence_number());
            if origin == Origin::Files
                && let Err(error) = note(&mut self.last_of_the_files, &event)
            {
                self.fails(error);
                return;
            }
        }
        if missing.is_some() {
            events.cut_to(count);
        }
        if count > 0 {
            self.ready
                .push_back(Ok(JoinedItem::Events { origin, events }));
        }
        if let Some((missing, fault)) = missing {
            self.misses(missing, fault);
        }
    }

    /// The stream would go past an event that the read knows of. If a question to the hub had failed before in a way that ends the read, it ends with that.
    fn misses(&mut self, missing: Known, fault: Option<JoinedReadError>) {
        if let Phase::InTheHub(hub) = &mut self.phase
            && let Some(failure) = hub.take_failure()
        {
            self.fails(failure);
            return;
        }
        let last_sequence_number = self.last_sequence_number;
        match (missing, fault) {
            (Known::Event(missing), _) => self.fails(JoinedReadError::WouldMiss {
                missing,
                last_sequence_number,
            }),
            (Known::Number(_), Some(fault)) => self.fails(fault),
            // The two are written down together.
            (Known::Number(_), None) => self.fails(self.no_answer(None)),
        }
    }

    /// The read ends behind what is ready. The files and the receiver go now, and not only once the program has heard of it.
    fn fails(&mut self, error: impl Into<JoinedReadError>) {
        self.phase = Phase::Over;
        self.last_of_the_files = None;
        let mut error = error.into();
        if let JoinedReadError::Hub(error) = &mut error {
            match error {
                // The read of the hub knows only of its own events.
                LiveReadError::Ended {
                    last_sequence_number,
                    ..
                }
                | LiveReadError::NotOpened {
                    last_sequence_number,
                    ..
                }
                | LiveReadError::GaveUp {
                    last_sequence_number,
                    ..
                }
                | LiveReadError::NotAsked {
                    last_sequence_number,
                    ..
                } => *last_sequence_number = self.last_sequence_number,
                LiveReadError::StrategyPanicked(_)
                | LiveReadError::Message(_)
                | LiveReadError::NotStarted { .. }
                | LiveReadError::OffsetNotFound(_)
                | LiveReadError::NotReached { .. }
                | LiveReadError::PositionMismatch(_)
                | LiveReadError::HasGoneBack(_)
                | LiveReadError::PlaceRefused { .. }
                | LiveReadError::NotTheSame { .. } => {}
            }
        }
        self.ready.push_back(Err(error));
    }
}

fn place_of(event: &EventHubsEvent<'_>) -> EventPosition {
    EventPosition {
        sequence_number: event.sequence_number(),
        enqueued_time: event.enqueued_time(),
    }
}

/// Writes down that this event is the last one, in the memory of the one before it.
fn note(last: &mut Option<Last>, event: &EventHubsEvent<'_>) -> Result<(), FilesError> {
    let memory = last
        .take()
        .map_or_else(String::new, |last| last.event.offset);
    *last = Some(Last {
        event: written_down(event, memory)?,
        merge_time: Some(event.merge_time().unix_milliseconds()),
    });
    Ok(())
}

/// The event's three fields, with the offset in this memory.
fn written_down(event: &EventHubsEvent<'_>, mut offset: String) -> Result<Reference, FilesError> {
    offset.clear();
    offset
        .try_reserve(event.offset().len())
        .map_err(|_| ReadError::OutOfMemory)?;
    offset.push_str(event.offset());
    Ok(Reference {
        position: place_of(event),
        offset,
    })
}

fn copy_of(event: &Reference) -> Result<Reference, FilesError> {
    Ok(Reference {
        position: event.position,
        offset: copied(&event.offset)?,
    })
}
