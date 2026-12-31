//! Reads one partition as one stream: first its files, and then its hub.
//!
//! The rules on where events are stand in `join.rs`, and those for the hub's events in `live/steps.rs`. This drives the two readers. One
//! receiver is open at most. Whatever does not fit ends the read with an error: it looks for no new files, and never goes back to them. If the files have run out
//! and nothing has come to the hub behind them, the read stays where it is, and opens the hub again later.
//!
//! What is different at a start at a sequence number stands in `joined_read/at_a_number.rs`, and at a checkpoint in
//! `joined_read/from_a_checkpoint.rs`.

mod at_a_number;
mod from_a_checkpoint;

use std::collections::VecDeque;
use std::fmt;
use std::time::Duration;

use tokio::time::Instant;

use super::files_error::{FilesError, copied};
use super::join::{Beginning, Known, Remembered, beginning};
use super::memory_read::MemoryRead;
use super::resume::{Reference, Resume, Side};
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
use crate::live::live_read::{HubMismatch, LiveRead, LiveReadError, Trouble};
use crate::live::number_start::{NumberStart, SoughtStart};
use crate::live::steps::LiveStart;
use crate::retry::clock::passes;
use at_a_number::{FirstOfTheFiles, FirstOfTheHub, FoundInTheFiles, HowFar, Purpose};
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

/// The stream goes on in the other source (ITEM-9 to ITEM-12). So far, that is always from the files to the hub, with the reason `caught-up`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct ModeChange {
    /// The number of the event by which the two sources were joined.
    pub(crate) reference: i64,
}

/// Why the read gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum JoinedReadError {
    #[error(transparent)]
    Files(#[from] FilesError),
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
    #[error(
        "the hub no longer holds the last event of the files, with the sequence number {}{}",
        .last.sequence_number, .next.map(|next| format!("; its first later one has the number {}", next.sequence_number)).unwrap_or_default()
    )]
    HubLacksTheLast {
        last: EventPosition,
        next: Option<EventPosition>,
    },
    /// So far, only a read of files alone can do that (decision 0076).
    #[error("a read of files and hub can't go past files that can't be read; this isn't built yet")]
    PastUnreadable,
    #[error(
        "an event is missing: at the beginning, one of the two sources held one with the sequence number {}, enqueued at {}{}",
        .missing.sequence_number, .missing.enqueued_time, .last_sequence_number.map(|last| format!("; the last one that came out has the number {last}")).unwrap_or_default()
    )]
    WouldMiss {
        missing: EventPosition,
        last_sequence_number: Option<i64>,
    },
}

/// How long the read waits. The specification calls these two of its set times (decision 0067).
#[derive(Debug, Clone, Copy)]
pub(crate) struct JoinedTimes {
    /// So long the hub has to give what is asked for.
    pub(crate) answer: Duration,
    /// So long after a check of the hub that brought nothing comes the next one.
    pub(crate) check_interval: Duration,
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
    /// It has given nothing, and is asked whether it has had an event behind this one.
    AsksWhatCameBehind {
        question: Box<AskedForTheNewest>,
        last: Box<Last>,
    },
    /// It hasn't. The read stays behind this event, and opens the hub again later.
    StaysBehind {
        last: Box<Last>,
        /// The last check ended then.
        since: Instant,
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
    remembered: Remembered,
    /// Why the remembered event can't be used, if its time can't be. That ends the read if the stream would go past it.
    its_fault: Option<JoinedReadError>,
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
        partition: P,
        max_map_entries: u64,
        times: JoinedTimes,
        access: HubAccess,
    ) -> Self {
        let file_count = files.file_count();
        let phase = Phase::NotBegun(Box::new(FilesPart::FromTheEarliest(files)));
        Self::begins_with(phase, file_count, partition, max_map_entries, times, access)
    }

    /// The read starts at a sequence number (ITEM-19). `files` begins at the same one. A start at the newest event is none for this: it begins in the hub, whatever
    /// the files hold. The rest is as at [`Self::new`], and the hub has as long to answer
    /// each question about the start.
    pub(crate) fn at_a_number(
        files: FilesRead<'f>,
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
        Self::begins_with(phase, file_count, partition, max_map_entries, times, access)
    }

    /// The read goes on from a checkpoint that names an event (ITEM-19, decision 0177). The hub has the answer time to give it, if the files don't hold it.
    pub(crate) fn from_a_checkpoint(
        files: FilesRead<'f>,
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
        Self::begins_with(phase, file_count, partition, max_map_entries, times, access)
    }

    fn begins_with(
        phase: Phase<'f, P>,
        file_count: usize,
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
            remembered: Remembered::default(),
            its_fault: None,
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
                | Phase::LooksForTheCheckpoint { hub, .. } => hub.answers(self.times.answer).await,
                Phase::AsksForTheNewest { question, .. }
                | Phase::AsksWhatCameBehind { question, .. } => {
                    question.is_told(&self.partition, self.times.answer).await;
                    true
                }
                Phase::AsksHowFar { question, .. } | Phase::AsksWhatHasGone { question, .. } => {
                    question.is_told(&self.partition, self.times.answer).await;
                    true
                }
                Phase::StaysBehind { since, .. } => {
                    passes(*since, self.times.check_interval).await;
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
            Phase::InTheFiles(files) => self.goes_on_in(files),
            Phase::LooksAtTheHub { hub, .. } if !has_answered => {
                self.fails(self.no_answer(hub.read.trouble()));
            }
            Phase::LooksAtTheHub { files, first, hub } => self.has_looked(files, *first, hub.read),
            Phase::Switches { last, hub } if !has_answered => {
                self.has_checked_in_vain(last, hub.read)
            }
            Phase::Switches { last, hub } => self.joins(last.event.position, hub.read),
            Phase::AsksWhatCameBehind { question, last } => {
                self.is_told_what_came_behind(*question, last);
            }
            Phase::StaysBehind { last, .. } => self.asks_for_the_last(last),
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
        if let Some(event) = self.remembered.event() {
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
                self.remembered = Remembered::new(in_the_hub);
                self.phase = Phase::InTheFiles(files);
                self.gives(Origin::Files, Item::Events(first));
            }
            Beginning::InTheHub => {
                self.remembered = Remembered::new(in_the_files);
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
                self.asks_for_the_last(Box::new(last));
            }
        }
    }

    /// The files have run out. If the hub has this last event of theirs, it goes on behind it (ITEM-18, "A switch by choice").
    fn asks_for_the_last(&mut self, last: Box<Last>) {
        let event = match copy_of(&last.event) {
            Ok(event) => event,
            Err(error) => return self.fails(error),
        };
        let side = Side::After {
            merge_time: last.merge_time,
        };
        let hub = self.asks_for_the_first_event(LiveStart::Event { event, side });
        self.phase = Phase::Switches { last, hub };
    }

    /// The hub has given nothing in the answer time, neither this event nor a later one. It can have had later ones and have removed them.
    fn has_checked_in_vain(&mut self, last: Box<Last>, hub: LiveRead<P>) {
        let trouble = hub.trouble();
        // The receiver closes.
        drop(hub);
        // If the hub is out of reach, nobody would hear of it otherwise.
        if trouble.is_some() || self.remembered.is_ahead() {
            return self.fails(self.no_answer(trouble));
        }
        self.phase = Phase::AsksWhatCameBehind {
            question: Box::new(AskedForTheNewest::begins(
                &self.partition,
                last.event.position,
                self.heard,
            )),
            last,
        };
    }

    /// If the event is the hub's newest one, nothing has come behind it. Nothing in the stream says so, and the read opens the hub again later.
    ///
    /// The read doesn't look for new files yet. So it must not wait in any other case: the files may have later events by now, and only a new read, with a new list, gets
    /// them. Once it looks for new files, a question that fails is no reason to end (decision 0110, point 10).
    fn is_told_what_came_behind(&mut self, question: AskedForTheNewest, last: Box<Last>) {
        let newest = match question.says() {
            Ok((newest, heard)) => {
                self.heard = heard;
                newest.map(|newest| newest.position)
            }
            Err(error) => return self.fails(error),
        };
        let own = last.event.position;
        match newest {
            Some(newest) if newest == own => {
                self.phase = Phase::StaysBehind {
                    last,
                    since: Instant::now(),
                };
            }
            Some(newest) if newest.sequence_number > own.sequence_number => {
                self.fails(JoinedReadError::HubLacksTheLast {
                    last: own,
                    next: None,
                });
            }
            Some(_) | None => self.fails(self.no_answer(None)),
        }
    }

    /// The hub's answer to the question about the files' last event is there.
    fn joins(&mut self, last: EventPosition, mut hub: LiveRead<P>) {
        let gap = match hub.ready() {
            None => None,
            Some(Ok(Item::Gap(gap))) => Some(*gap),
            Some(Ok(Item::Events(_)) | Err(_)) => {
                if let Some(Err(error)) = hub.take_ready() {
                    self.fails(error);
                } else {
                    self.fails(JoinedReadError::HubLacksTheLast { last, next: None });
                }
                return;
            }
        };
        match gap.map(|gap| (gap.reason, gap)) {
            // The gap item for another offset is the first thing that the read of the hub gives, behind the mode change.
            None | Some((GapReason::PositionUnproven, _)) => {
                // Before the first event, the stream has not gone anywhere yet (ITEM-13).
                if self.last_sequence_number.is_some() {
                    self.ready.push_back(Ok(JoinedItem::ModeChange(ModeChange {
                        reference: last.sequence_number,
                    })));
                }
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Some((GapReason::PositionMismatch, gap)) => {
                self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                hub.take_ready();
                match hub.take_ready() {
                    Some(Err(LiveReadError::PositionMismatch(events))) => {
                        let HubMismatch { expected, found } = *events;
                        self.fails(JoinedReadError::TwoEvents {
                            files: expected,
                            hub: found,
                        });
                    }
                    Some(Err(error)) => self.fails(error),
                    Some(Ok(_)) | None => {
                        self.fails(JoinedReadError::HubLacksTheLast { last, next: None });
                    }
                }
            }
            Some((_, gap)) => self.fails(JoinedReadError::HubLacksTheLast {
                last,
                next: gap.next_found,
            }),
        }
    }

    /// Hands an item on, up to where the stream would go past the remembered event without it.
    fn gives(&mut self, origin: Origin, item: Item) {
        let mut events = match item {
            Item::Events(events) => events,
            Item::Gap(gap) => {
                if let GapReason::EventUnreadable { event } = gap.reason
                    && let Err(missing) = self.remembered.meets(event)
                {
                    self.misses(missing);
                } else {
                    // An event of the files is still there, and the read doesn't look for it yet (ITEM-18, "A lost place"). So an item that names the next event
                    // doesn't cover it.
                    let is_of_the_files = matches!(self.its_fault, Some(JoinedReadError::Files(_)));
                    if gap.reason == GapReason::LivePositionMissing
                        && (gap.next_found.is_none() || !is_of_the_files)
                    {
                        self.remembered.is_covered();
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
            if let Err(remembered) = self.remembered.meets(place_of(&event)) {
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
        if let Some(missing) = missing {
            self.misses(missing);
        }
    }

    /// The stream would go past an event that the read knows of. If a question to the hub had failed before in a way that ends the read, it ends with that.
    fn misses(&mut self, missing: Known) {
        if let Phase::InTheHub(hub) = &mut self.phase
            && let Some(failure) = hub.take_failure()
        {
            self.fails(failure);
            return;
        }
        let last_sequence_number = self.last_sequence_number;
        match (missing, self.its_fault.take()) {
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
