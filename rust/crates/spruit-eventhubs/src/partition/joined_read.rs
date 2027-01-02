//! Reads one partition as one stream: first its files, and then its hub.
//!
//! The rules on where events are stand in `join.rs`, and those for the hub's events in `live/steps.rs`. This drives the two readers. One
//! receiver is open at most. Whatever does not fit ends the read with an error. Once it is live, it goes back to the files only for a place that the hub
//! has lost (`joined_read/at_a_lost_place.rs`).
//!
//! What is different at a start at a sequence number or at a time stands in `joined_read/at_a_number.rs`, at an offset in `joined_read/at_an_offset.rs`, and at a checkpoint in
//! `joined_read/from_a_checkpoint.rs`. All of them search the files first or later, and `joined_read/in_a_search.rs` has what waits for that. What the read does once the files have run out stands in `joined_read/at_the_end.rs`, and once Capture has stalled, in
//! `joined_read/at_a_stall.rs`.

mod at_a_lost_place;
mod at_a_number;
mod at_a_stall;
mod at_an_offset;
pub(crate) mod at_the_end;
mod from_a_checkpoint;
mod in_a_search;

use self::at_a_lost_place::LookForItsPlace;
use std::collections::VecDeque;
use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::behind_the_files::{Ahead, BehindTheFiles, WaitTimes};
use super::fetched_files::{FilesNext, NoMoreFiles};
use super::files_error::{FilesError, copied};
use super::first_checkpoint::FirstCheckpoint;
use super::join::{Beginning, beginning};
use super::known_events::{KnownEvent, KnownEvents};
use super::resume::{Reference, Resume};
use super::search::{LastInTheFiles, Start};
use super::stored_files::StoredFiles;
#[cfg(test)]
use super::way_back::WayBack;
use super::which_error::{Rank, Ranked, first_of};
use super::{Gap, GapReason, Item};
use crate::event::EventHubsEvent;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::hub_start::{HubStart, SoughtHubStart};
use crate::live::hub_tries::HubAccess;
use crate::live::jump_check::Heard;
use crate::live::live_read::{
    HubMismatch, HubsWord, LiveRead, LiveReadError, OffsetStart, Trouble, WithEpoch,
};
use crate::live::number_start::{SoughtStart, Wanted};
use crate::live::reader::LiveError;
use crate::live::steps::LiveStart;
use crate::retry::clock::passes;
use crate::storage::partition_files::NotFetched;
use crate::{ReadError, Timestamp};
use at_a_number::{
    ANOTHER_HISTORY, FirstOfTheFiles, FirstOfTheHub, FoundInTheFiles, HowFar, Purpose,
};
use at_a_stall::are_there_beside;
use at_the_end::{LaterFiles, Listing, NewFiles, Waiting};
use from_a_checkpoint::{AskedForTheNewest, Checkpoint, are_of_two_histories};
use in_a_search::Aim;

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

impl JoinedItem {
    /// `None` if it has none.
    fn events(&self) -> Option<&EventBatch> {
        match self {
            Self::Events { events, .. } => Some(events),
            Self::Gap(_) | Self::ModeChange(_) => None,
        }
    }
}

/// Why the stream goes on in the hub (ITEM-12).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum WhyElsewhere {
    /// The hub has the last event of the files, and nothing says that it is ahead of them for good.
    CaughtUp,
    /// The hub has been ahead for the silence time of the files, and no file has brought an event.
    FilesStalled,
    /// The hub no longer has the last event, and the files go on behind it. Only this one leads from the hub to the files.
    LivePositionExpired,
}

impl WhyElsewhere {
    /// Whether the read goes live.
    pub(crate) const fn is_to_the_hub(self) -> bool {
        match self {
            Self::CaughtUp | Self::FilesStalled => true,
            Self::LivePositionExpired => false,
        }
    }

    /// The word that the specification has for it.
    pub(crate) const fn word(self) -> &'static str {
        match self {
            Self::CaughtUp => "caught-up",
            Self::FilesStalled => "files-stalled",
            Self::LivePositionExpired => "live-position-expired",
        }
    }
}

/// The stream goes on in the other source (ITEM-9 to ITEM-12).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ModeChange {
    pub(crate) reason: WhyElsewhere,
    /// The number of the last event of the source that the read leaves. The two were joined by it, unless a gap item follows that says that the hub has lost it.
    pub(crate) reference: i64,
}

/// Why the read gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum JoinedReadError {
    #[error(transparent)]
    Files(#[from] FilesError),
    /// Files were looked for, or one was to be fetched.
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
    /// The hub's event has the lower number and is clearly later, as if the hub had been made again (decision 0162). The words leave the offsets out, and say no reason.
    #[error(
        "the files and the hub do not fit together: the files hold the event with the sequence number {}, enqueued at {}, and the hub gives the one with the \
         number {}, enqueued at {}",
        .files.position.sequence_number, .files.position.enqueued_time, .hub.position.sequence_number, .hub.position.enqueued_time
    )]
    TwoHistories { files: Reference, hub: Reference },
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
}

impl JoinedReadError {
    /// The same error, behind this last event that the program has had. Files know only of what they have given out, and some of that can have stayed away.
    fn after(self, last_sequence_number: Option<i64>) -> Self {
        if let Self::Files(error) = self {
            error.after(last_sequence_number).into()
        } else {
            self
        }
    }
}

impl Ranked for JoinedReadError {
    fn rank(&self) -> Rank {
        match self {
            Self::Files(error) => error.rank(),
            Self::Hub(error) => error.rank(),
            Self::Storage(error) => error.rank(),
            // The last five come behind a gap item, or say that nobody has the event.
            Self::NoAnswer { .. }
            | Self::PastUnreadable
            | Self::TwoEvents { .. }
            | Self::TwoEventsOneWithoutOffset { .. }
            | Self::HubBehindTheFiles { .. }
            | Self::TwoHistories { .. }
            | Self::OffsetNotFound { .. } => Rank::Other,
        }
    }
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

impl From<NoMoreFiles> for JoinedReadError {
    fn from(why: NoMoreFiles) -> Self {
        match why {
            NoMoreFiles::File(error) => Self::Files(error),
            NoMoreFiles::Request(error) => Self::Storage(error),
        }
    }
}

/// How far the read is.
enum Phase<P: HubPartition> {
    NotBegun(Box<StoredFiles>),
    /// The files are searched for something that the start needs. See `joined_read/in_a_search.rs`.
    SearchesTheFiles {
        files: Box<StoredFiles>,
        aim: Box<Aim<P>>,
    },
    /// The files alone don't show where the read begins. The hub is asked whether it has come as far as they have.
    AsksHowFar {
        question: Box<HowFar>,
        found: Box<FoundInTheFiles>,
    },
    /// The hub can hold events in front of the files' first one, and is opened there.
    LooksForTheStart {
        first: Box<FirstOfTheFiles>,
        start: SoughtHubStart,
        number: Box<HubStart>,
        purpose: Purpose,
        hub: Box<Asked<P>>,
    },
    /// It gave no event before that of the files, and is asked what it has removed.
    AsksWhatHasGone {
        question: Box<HowFar>,
        first: Box<FirstOfTheFiles>,
        of_the_hub: Box<FirstOfTheHub>,
    },
    /// The files don't hold the event of the checkpoint, and the hub is asked for it.
    LooksForTheCheckpoint {
        found: Box<Checkpoint>,
        hub: Box<Asked<P>>,
    },
    /// The hub gives nothing, and a damaged file can hold the event. So the hub is asked for its newest one.
    AsksForTheNewest {
        question: Box<AskedForTheNewest>,
        found: Box<Checkpoint>,
        hub: Box<LiveRead<P>>,
    },
    /// The read starts at an offset, and the hub is opened there first.
    LooksForTheOffset {
        files: Box<StoredFiles>,
        hub: Box<LiveRead<P>>,
    },
    /// The files' first events are there. They wait until it is known where the hub begins.
    LooksAtTheHub {
        files: Box<StoredFiles>,
        first: Box<EventBatch>,
        hub: Box<Asked<P>>,
    },
    InTheFiles(Box<StoredFiles>),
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
    /// The hub no longer has the last event, and the files are searched for it. See `joined_read/at_a_lost_place.rs`.
    LooksForItsPlace(Box<LookForItsPlace<P>>),
    Over,
}

/// See the module. After an error it is at its end.
pub(crate) struct JoinedRead<P: HubPartition> {
    partition: P,
    times: JoinedTimes,
    access: HubAccess,
    max_map_entries: u64,
    /// `None` if nobody has listed the files.
    file_count: Option<usize>,
    phase: Phase<P>,
    /// The events that the read knows of and hasn't given. Once it is live, the read of the hub has them.
    known: KnownEvents,
    /// What a gap item has as its last known event.
    last_known: Option<EventPosition>,
    /// The rest of a block of the files, behind a gap item in the middle of it.
    rest: Option<EventBatch>,
    /// The two events, if the hub has given another one under a number of the files, at a start at an offset or at a check, and no check has found the files' last one since.
    disagrees: Option<Box<HubMismatch>>,
    /// The greatest number of a later event that the hub has given or named meanwhile, or had given before it disagreed. It shows that the hub is ahead of the files, and nothing
    /// else: once the read is live, such an event is not missing.
    named_as_it_disagreed: Option<i64>,
    later: LaterFiles,
    rules: BehindTheFiles,
    /// What the hub has said at a start at a number or at a time. Every read of it goes by that too.
    heard: Heard,
    /// `None` until the files have given an event, and again once the hub is asked for it.
    last_of_the_files: Option<Last>,
    last_sequence_number: Option<i64>,
    /// Whether the last event that came out is from the hub.
    has_given_live: bool,
    /// The hub's event with which the read last went to the files. It counts while the read is there, and a check that leaves it there changes nothing here.
    left_with: Option<WithEpoch>,
    /// What the last look at a lost place has said.
    #[cfg(test)]
    pub(super) last_way_back: Option<WayBack>,
    first_checkpoint: FirstCheckpoint,
    ready: VecDeque<Result<JoinedItem, JoinedReadError>>,
    /// A test sets it, since it can't use up the memory: there is none for the copy of the files' last event.
    #[cfg(test)]
    pub(crate) has_no_memory_for_the_last_event: bool,
}

impl<P: HubPartition> fmt::Debug for JoinedRead<P> {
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

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    /// The read begins at the earliest event of the files that `later` has listed. The hub has the answer time to give its first event, at the beginning and at the switch, and as long again
    /// to answer at a jump in its numbers.
    pub(crate) fn new(
        later: LaterFiles,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = Some(later.file_count());
        let phase = Phase::NotBegun(later.read_from(Start::Earliest));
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

    /// The read starts at the newest event (ITEM-19). It begins in the hub, whatever the files hold. So nobody lists them for it, and a list that can't be had ends no
    /// such read. `later` has no first list then. The rest is as at [`Self::at_a_number`].
    pub(crate) fn at_the_newest(
        later: LaterFiles,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let hub = LiveRead::at_a_number(
            partition.clone(),
            SoughtStart::newest(),
            max_map_entries,
            times.answer,
            access.clone(),
        );
        let phase = Phase::InTheHub(Box::new(hub));
        Self {
            first_checkpoint: FirstCheckpoint::of(Start::Newest),
            ..Self::begins_with(
                phase,
                None,
                later,
                partition,
                max_map_entries,
                times,
                access,
            )
        }
    }

    /// The read starts at a sequence number (ITEM-19). A start at the newest event is none for this: see [`Self::at_the_newest`]. The rest
    /// is as at [`Self::new`], and the hub has as long to answer each question about the start.
    pub(crate) fn at_a_number(
        later: LaterFiles,
        start: SoughtStart,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = Some(later.file_count());
        let files = later.read_from(start.wanted().start());
        let phase = at_the_first_event(files, SoughtHubStart::Number(start));
        Self {
            first_checkpoint: FirstCheckpoint::of(start.wanted().start()),
            ..Self::begins_with(
                phase,
                file_count,
                later,
                partition,
                max_map_entries,
                times,
                access,
            )
        }
    }

    /// The read starts with the first event of this time or later (ITEM-19, decision 0165). The rest is as at [`Self::at_a_number`].
    pub(crate) fn at_a_time(
        later: LaterFiles,
        time: Timestamp,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = Some(later.file_count());
        let files = later.read_from(Wanted::Time(time).start());
        let phase = at_the_first_event(files, SoughtHubStart::Time(time));
        Self {
            first_checkpoint: FirstCheckpoint::of(Wanted::Time(time).start()),
            ..Self::begins_with(
                phase,
                file_count,
                later,
                partition,
                max_map_entries,
                times,
                access,
            )
        }
    }

    /// The read goes on from a checkpoint that names an event (ITEM-19, decision 0177). The hub has the answer time to give it, if the files don't hold it.
    pub(crate) fn from_a_checkpoint(
        later: LaterFiles,
        resume: Resume,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = Some(later.file_count());
        // clone: the search needs the event, and the checkpoint stays as it was given.
        let first_checkpoint = FirstCheckpoint::of(Start::Resume(resume.clone()));
        let phase = Phase::SearchesTheFiles {
            files: later.to_be_searched(),
            aim: Box::new(Aim::Checkpoint(resume)),
        };
        Self {
            first_checkpoint,
            ..Self::begins_with(
                phase,
                file_count,
                later,
                partition,
                max_map_entries,
                times,
                access,
            )
        }
    }

    /// The read starts at or after an offset (ITEM-19). The hub is asked first, and has the answer time for that. The rest is as at
    /// [`Self::new`].
    pub(crate) fn at_an_offset(
        later: LaterFiles,
        start: OffsetStart,
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = Some(later.file_count());
        let files = later.read_from(start.start());
        let mut hub = LiveRead::at_an_offset(
            partition.clone(),
            start,
            max_map_entries,
            times.answer,
            access.clone(),
        );
        // It is that of this read, which gives the items out.
        let first_checkpoint = hub.take_first_checkpoint();
        let phase = Phase::LooksForTheOffset {
            files,
            hub: Box::new(hub),
        };
        Self {
            first_checkpoint,
            ..Self::begins_with(
                phase,
                file_count,
                later,
                partition,
                max_map_entries,
                times,
                access,
            )
        }
    }

    /// At the earliest event, unless whoever calls this says otherwise.
    fn begins_with(
        phase: Phase<P>,
        file_count: Option<usize>,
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
            last_known: None,
            rest: None,
            disagrees: None,
            named_as_it_disagreed: None,
            later,
            rules: BehindTheFiles::new(times.waits, Ahead::No),
            heard: Heard::default(),
            last_of_the_files: None,
            last_sequence_number: None,
            has_given_live: false,
            left_with: None,
            #[cfg(test)]
            last_way_back: None,
            first_checkpoint: FirstCheckpoint::of(Start::Earliest),
            ready: VecDeque::new(),
            #[cfg(test)]
            has_no_memory_for_the_last_event: false,
        }
    }

    /// The next item. An error is the last thing that comes, and `None` follows.
    ///
    /// If the future is dropped, nothing is lost, and the next call goes on where it was.
    pub(crate) async fn next(&mut self) -> Option<Result<JoinedItem, JoinedReadError>> {
        if let Err(error) = self.hears_where_it_begins().await {
            return Some(Err(error));
        }
        let next = self.comes_to_the_next().await;
        if let Some(Ok(item)) = &next
            && self.first_checkpoint.sees(item.events()).is_err()
        {
            let ready = self.ready.drain(..).find_map(Result::err);
            // It can have been made ready with this event, which the program never gets.
            let error = first_of(self.lacks_memory(), ready).after(None);
            self.last_sequence_number = None;
            self.rest = None;
            self.fails(error);
            return self.ready.pop_front();
        }
        next
    }

    /// There is no memory for something that the read needs, so it is over. What goes before that comes in its place (decision 0200).
    fn lacks_memory(&mut self) -> JoinedReadError {
        let phase = std::mem::replace(&mut self.phase, Phase::Over);
        let other = if let Phase::InTheFiles(mut files) = phase {
            let (source, list) = self.later.listed();
            files.take_what_has_ended_it(source, list).map(Into::into)
        } else if let Phase::ReadsNewFiles { files, .. } = phase {
            files.into_what_has_ended_it(&self.later).map(Into::into)
        } else if let Phase::InTheHub(mut hub) = phase {
            hub.take_failed_question().map(Into::into)
        } else {
            None
        };
        first_of(FilesError::from(ReadError::OutOfMemory).into(), other)
    }

    /// The step in front of the first item: the checkpoint that stands there (ITEM-19, decision 0197). At a start at the newest event, this asks the hub for that event. At
    /// every other one, it waits for nothing. Without this step, the first request for an item asks the same.
    ///
    /// If the future is dropped, nothing is lost: the question goes on with the next call, or with the next one of [`Self::next`].
    ///
    /// # Errors
    ///
    /// The hub hasn't named the event. The read is over, and its next item is `None`.
    pub(crate) async fn finds_the_first_checkpoint(
        &mut self,
    ) -> Result<Option<&Start>, JoinedReadError> {
        self.hears_where_it_begins().await?;
        Ok(self.first_checkpoint())
    }

    /// The same as it is now. Once the first event has come out, it is the one right in front of that. `None` if there is none, or none yet.
    pub(crate) fn first_checkpoint(&self) -> Option<&Start> {
        self.first_checkpoint.start()
    }

    /// As if there were none for the copy of an offset that the first checkpoint needs.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for_the_first_checkpoint(&mut self) {
        self.first_checkpoint.lacks_memory = true;
    }

    /// At a start at the newest event, the hub says which one that is. From then on, the checkpoint is kept here.
    async fn hears_where_it_begins(&mut self) -> Result<(), JoinedReadError> {
        if !self.first_checkpoint.is_unknown() {
            return Ok(());
        }
        let Phase::InTheHub(hub) = &mut self.phase else {
            return Ok(());
        };
        match hub.finds_the_first_checkpoint().await.map(drop) {
            Ok(()) => {
                self.first_checkpoint = hub.take_first_checkpoint();
                Ok(())
            }
            // Nobody knows the place then, and the read is over.
            Err(error) => {
                self.fails(error);
                self.ready
                    .pop_front()
                    .map_or(Ok(()), |error| error.map(drop))
            }
        }
    }

    async fn comes_to_the_next(&mut self) -> Option<Result<JoinedItem, JoinedReadError>> {
        loop {
            if let Some(ready) = self.ready.pop_front() {
                return Some(ready);
            }
            if let Some(rest) = self.rest.take() {
                self.gives(Origin::Files, Item::Events(rest));
                continue;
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
                    self.hears(&heard);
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
                    self.hears(&heard);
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
                        self.hears(&heard);
                    }
                    true
                }
                Phase::InTheHub(_) => {
                    self.goes_on_live().await;
                    continue;
                }
                Phase::NotBegun(files)
                | Phase::InTheFiles(files)
                | Phase::SearchesTheFiles { files, .. } => {
                    files.are_there().await;
                    true
                }
                Phase::LooksForItsPlace(look) => {
                    look.goes_on(&mut self.later, self.times.answer).await
                }
                Phase::Over => false,
            };
            self.goes_on(has_answered);
        }
    }

    /// The next item of the hub's read comes out, or the read looks for its place first. If the future is dropped, nothing is lost.
    async fn goes_on_live(&mut self) {
        if let Phase::InTheHub(read) = &mut self.phase {
            read.comes_to_its_next_item().await;
        }
        self.may_have_lost_its_place();
        let Phase::InTheHub(read) = &mut self.phase else {
            return;
        };
        match read.next().await {
            Some(Ok(item)) => self.gives(Origin::Live, item),
            Some(Err(error)) => self.fails(error),
            None => self.phase = Phase::Over,
        }
    }

    /// Takes over all that the hub has said by now, whatever it was asked for. An event that it has named exists, so the files may not go past it without a word
    /// (decision 0187, point 6). While it disagrees, nothing of it is remembered, and once the read is live, an event of another history isn't missing.
    fn hears(&mut self, heard: &Heard) {
        if self.disagrees.is_some() {
            self.named_as_it_disagreed = self.named_as_it_disagreed.max(heard.greatest_newest());
            return;
        }
        self.heard = *heard;
        if heard.has_begun() {
            self.remembers_the_names();
        }
    }

    /// Before the stream's first event is known, nobody can say which names count, so this waits until then.
    fn remembers_the_names(&mut self) {
        for named in self.heard.still_to_come().events() {
            self.known.is_named(named);
        }
    }

    /// The next step. `has_answered` says whether the hub has given what the phase waits for, or its time is over.
    fn goes_on(&mut self, has_answered: bool) {
        match std::mem::replace(&mut self.phase, Phase::Over) {
            Phase::NotBegun(files) => self.begins(files),
            Phase::SearchesTheFiles { files, aim } => self.goes_on_searching(files, *aim),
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
            Phase::LooksForItsPlace(look) => self.goes_on_looking(has_answered, *look),
            // Neither comes here.
            hub @ Phase::InTheHub(_) => self.phase = hub,
            Phase::Over => {}
        }
    }

    /// How many files the list had. Without any, the read is one of the hub alone, and nothing in the stream says so. `None` if nobody has listed them: at a start at the
    /// newest event, they can't hold the first event.
    pub(crate) fn file_count(&self) -> Option<usize> {
        self.file_count
    }

    fn asks(&self, start: LiveStart) -> LiveRead<P> {
        let partition = self.partition.clone();
        let access = self.access.clone();
        let mut read = LiveRead::inside_another(
            partition,
            start,
            self.max_map_entries,
            self.times.answer,
            access,
        );
        read.remembers_all(self.known);
        read.has_heard(&self.heard);
        if let Some(left) = self.left_with {
            read.may_come_back_from(left);
        }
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

    fn begins(&mut self, mut files: Box<StoredFiles>) {
        let (source, list) = self.later.listed();
        match files.next(source, list) {
            FilesNext::AfterAPart => self.phase = Phase::NotBegun(files),
            FilesNext::Give(Item::Events(first)) => {
                let hub = self.asks_for_the_first_event(LiveStart::Earliest);
                let first = Box::new(first);
                self.phase = Phase::LooksAtTheHub { files, first, hub };
            }
            FilesNext::Give(Item::Gap(gap)) => {
                self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                self.phase = Phase::NotBegun(files);
            }
            FilesNext::Fail(why) => self.fails(why),
            // No file has an event, so there is nothing to compare with.
            FilesNext::End => {
                self.phase = Phase::InTheHub(Box::new(self.asks(LiveStart::Earliest)))
            }
        }
    }

    /// The hub's first event is there, or its read has ended.
    fn has_looked(&mut self, files: Box<StoredFiles>, first: EventBatch, mut hub: LiveRead<P>) {
        let Some(files_first) = first.events().next() else {
            // A block without an event is never given.
            self.phase = Phase::NotBegun(files);
            return;
        };
        let in_the_files = place_of(&files_first);
        if let Some(failed) = hub.take_failed_start() {
            if are_of_two_histories(in_the_files, &failed.at) {
                self.ready.push_back(Ok(JoinedItem::Gap(ANOTHER_HISTORY)));
            }
            return self.fails(failed.error);
        }
        let Some(hubs_first) = hub.take_first() else {
            // Nothing but an error comes without an event here.
            let error = match hub.take_ready() {
                Some(Err(error)) => error,
                Some(Ok(_)) | None => return self.fails(self.no_answer(hub.trouble())),
            };
            match known_of(&error) {
                // The sound copies of the files are enough then (decision 0191, point 5).
                Some(known)
                    if known.is(in_the_files) || known.number() > in_the_files.sequence_number =>
                {
                    drop(hub);
                    self.begins_in_these(files, first, known);
                }
                Some(KnownEvent::Event(hub))
                    if hub.sequence_number == in_the_files.sequence_number =>
                {
                    self.are_two_first_events(&files_first, |files| {
                        JoinedReadError::TwoEventsOneWithoutOffset { files, hub }
                    });
                }
                Some(_) | None => self.fails(error),
            }
            return;
        };
        let in_the_hub = hubs_first.position;
        match beginning(in_the_files, in_the_hub) {
            Beginning::InTheFiles => {
                // The receiver closes before the first event comes out.
                drop(hub);
                self.begins_in_these(files, first, KnownEvent::Event(in_the_hub));
            }
            Beginning::InTheHub => {
                // No event behind the hub's first one has been looked at yet.
                hub.remembers(KnownEvent::Event(in_the_files));
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Beginning::TwoEvents => {
                self.are_two_first_events(&files_first, |files| JoinedReadError::TwoEvents {
                    files,
                    hub: hubs_first,
                })
            }
            Beginning::TwoHistories => {
                self.are_two_first_events(&files_first, |files| JoinedReadError::TwoHistories {
                    files,
                    hub: hubs_first,
                });
            }
        }
    }

    /// The hub's first event and the files' one are of two histories.
    fn are_two_first_events(
        &mut self,
        of_the_files: &EventHubsEvent<'_>,
        error: impl FnOnce(Reference) -> JoinedReadError,
    ) {
        self.ready.push_back(Ok(JoinedItem::Gap(ANOTHER_HISTORY)));
        match written_down(of_the_files, String::new()) {
            Ok(files) => self.fails(error(files)),
            Err(error) => self.fails(error),
        }
    }

    /// The files' first event is that of the read. The hub has shown its own first one.
    fn begins_in_these(&mut self, files: Box<StoredFiles>, first: EventBatch, hubs: KnownEvent) {
        self.known.is_from_the_start(hubs);
        self.phase = Phase::InTheFiles(files);
        self.gives(Origin::Files, Item::Events(first));
    }

    fn goes_on_in(&mut self, mut files: Box<StoredFiles>) {
        let (source, list) = self.later.listed();
        match files.next(source, list) {
            FilesNext::AfterAPart => self.phase = Phase::InTheFiles(files),
            FilesNext::Give(item) => {
                self.phase = Phase::InTheFiles(files);
                self.gives(Origin::Files, item);
            }
            FilesNext::Fail(why) => self.fails(why),
            FilesNext::End => {
                let Some(last) = self.last_of_the_files.take() else {
                    // The files have given an event, or the read would not be in them.
                    self.phase = Phase::InTheHub(Box::new(self.asks(LiveStart::Earliest)));
                    return;
                };
                self.comes_to_the_end(last, files.last_event_in(), self.times.waits);
            }
        }
    }

    /// Hands an item on.
    fn gives(&mut self, origin: Origin, item: Item) {
        match (origin, item) {
            (_, Item::Gap(mut gap)) => {
                // Between two files, one item stands for both matters, and the known event gives the reason (ITEM-18, `files-continuity-unproven`).
                if gap.reason == GapReason::FilesContinuityUnproven
                    && let Some(next) = gap.next_found
                    && self.known.has_one_before(next.sequence_number)
                {
                    self.known.passes(next);
                    gap.reason = GapReason::KnownEventMissing;
                }
                self.ready.push_back(Ok(JoinedItem::Gap(gap)));
            }
            // The read of the hub has said what is missing in front of them.
            (Origin::Live, Item::Events(events)) => {
                if let Some(last) = events.events().last() {
                    self.last_sequence_number = Some(last.sequence_number());
                    self.has_given_live = true;
                }
                self.ready
                    .push_back(Ok(JoinedItem::Events { origin, events }));
            }
            (Origin::Files, Item::Events(events)) => self.gives_a_block(events),
        }
    }

    /// Up to where the files go past an event that the read knows of. The gap item for that follows, and what is behind it waits.
    fn gives_a_block(&mut self, mut events: EventBatch) {
        let (last, missing) = self.goes_through(&events);
        let noted = last.map_or(Ok(()), |event| {
            self.last_sequence_number = Some(event.sequence_number());
            self.has_given_live = false;
            #[cfg(test)]
            if self.has_no_memory_for_the_last_event {
                return Err(ReadError::OutOfMemory.into());
            }
            note(&mut self.last_of_the_files, &event)
        });
        let origin = Origin::Files;
        let Some((place, next)) = missing else {
            self.ready
                .push_back(Ok(JoinedItem::Events { origin, events }));
            if noted.is_err() {
                self.lacks_memory_behind_these();
            }
            return;
        };
        let rest = if place == 0 {
            Ok(events)
        } else {
            // clone: the program can keep the events in front of the item, so those behind it need the values of the block once more.
            let rest = events.split_off(place);
            self.ready
                .push_back(Ok(JoinedItem::Events { origin, events }));
            rest
        };
        self.ready.push_back(Ok(JoinedItem::Gap(Gap {
            reason: GapReason::KnownEventMissing,
            last_known: self.last_known,
            next_found: Some(next),
        })));
        // The item still comes out (decision 0130, point 16). So do the events in front of it, which are whole.
        match (noted, rest) {
            (Ok(()), Ok(rest)) => self.rest = Some(rest),
            (Err(_), _) | (_, Err(_)) => self.lacks_memory_behind_these(),
        }
    }

    /// The same as [`Self::lacks_memory`], while events of a block are ready to come out. The files don't know of that, and would name an event from before them.
    fn lacks_memory_behind_these(&mut self) {
        let error = self.lacks_memory().after(self.last_sequence_number);
        self.fails(error);
    }

    /// The last event up to where the files go past one that the read knows of, and the place and the event behind that.
    fn goes_through<'e>(
        &mut self,
        events: &'e EventBatch,
    ) -> (Option<EventHubsEvent<'e>>, Option<(usize, EventPosition)>) {
        let mut last = None;
        for (place, event) in events.events().enumerate() {
            let position = place_of(&event);
            let passed = self.known.passes(position);
            if passed.another || passed.lower {
                return (last, Some((place, position)));
            }
            self.last_known = Some(position);
            last = Some(event);
        }
        (last, None)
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
                }
                | LiveReadError::AnotherEpoch {
                    last_sequence_number,
                    ..
                } => *last_sequence_number = self.last_sequence_number,
                LiveReadError::StrategyPanicked(_)
                | LiveReadError::Message(_)
                | LiveReadError::NotStarted { .. }
                | LiveReadError::OffsetNotFound(_)
                | LiveReadError::NotReached { .. }
                | LiveReadError::PositionMismatch(_)
                | LiveReadError::MismatchWithoutOffset(_)
                | LiveReadError::HasGoneBack(_)
                | LiveReadError::PlaceRefused { .. }
                | LiveReadError::NotTheSame { .. } => {}
            }
        }
        self.ready.push_back(Err(error));
    }
}

fn at_the_first_event<P: HubPartition>(files: Box<StoredFiles>, start: SoughtHubStart) -> Phase<P> {
    let aim = Box::new(Aim::FirstEvent {
        start,
        is_before_them: false,
    });
    Phase::SearchesTheFiles { files, aim }
}

/// The hub's first event, if its time or its offset can't be used. `None` if it is another error, or if its number isn't known.
fn known_of(error: &LiveReadError) -> Option<KnownEvent> {
    let LiveReadError::Message(LiveError::Event {
        sequence_number: Some(sequence_number),
        enqueued_time,
        ..
    }) = *error
    else {
        return None;
    };
    Some(
        enqueued_time.map_or(KnownEvent::Number(sequence_number), |enqueued_time| {
            KnownEvent::Event(EventPosition {
                sequence_number,
                enqueued_time,
            })
        }),
    )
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
