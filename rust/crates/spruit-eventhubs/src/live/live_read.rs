//! Reads one partition from its hub, from a start to the first failure that another try can't mend.
//!
//! One receiver is open at most. After a break, the hub is opened again at the last event that came out (decision 0110). What it gives there is
//! compared with what the read knows, and nothing new comes out before the place is settled. `hub_tries.rs` says when the next try goes out, and when it
//! is enough.
//!
//! The read asks the hub for messages only when the program asks for the next item and nothing that has come is left. At a jump in the numbers, it
//! asks the hub how far the partition goes before it goes on.
//!
//! It also asks if a receiver brings nothing: after the silence time, and after a break once the answer time is over (decision 0166). If the hub names an
//! event that the read hasn't got, a new receiver shows whether the link has stalled or the event has gone. `silence.rs` has the rules.
//!
//! What is different at a start at a sequence number, at the newest event or at a time stands in `live_read/at_a_number.rs`, and what is at an offset, in
//! `live_read/at_an_offset.rs`. While the read decides a switch after a stall of Capture, `live_read/at_a_forced_switch.rs` holds.

mod at_a_checkpoint;
mod at_a_forced_switch;
mod at_a_lost_place;
mod at_a_number;
mod at_an_offset;
mod at_the_return;

use std::collections::VecDeque;
use std::fmt;
use std::pin::Pin;
use std::time::Duration;

use tokio::task;
use tokio::time::Instant;

use self::at_a_forced_switch::ForcedSwitch;
use super::hub::{Ending, EndingKind, HubPartition, HubReceiver, Message, Place};
use super::hub_question::{HubQuestion, NoRange};
use super::hub_start::{HubStart, SoughtHubStart};
use super::hub_tries::{HubAccess, HubTries, NextTry, words_of};
use super::jump_check::{Heard, JumpCheck, NotUseful, RepeatedQuestion, Useful};
use super::number_start::Wanted;
use super::reader::{
    LiveError, LiveEventReader, LiveFault, LiveReading, UnreadableEvent, copied, event_of,
    number_of, position_of,
};
use super::silence::{EmptyLook, LastEvent, Newest, Silence, newest_of};
use super::steps::{Arrival, Jump, LiveStart, LiveSteps, Then};
use super::try_failure::{failure_of, notes_what_worked};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::position::EventPosition;
use crate::partition::first_checkpoint::FirstCheckpoint;
use crate::partition::known_events::{KnownEvent, KnownEvents};
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::which_error::{Rank, Ranked, first_of};
use crate::partition::{Item, Start};
use crate::retry::RetryFailure;
use crate::retry::clock::passes;
use crate::retry::run::SharedPanic;
use crate::retry::steps::RequestEnd;
pub(crate) use at_a_checkpoint::{FailedAt, FailedStart, HubAtTheCheckpoint, NextOfTheHub};
pub(crate) use at_a_lost_place::LostPlace;
use at_a_number::{FirstEvent, hears};
use at_an_offset::not_reached;
pub(crate) use at_an_offset::{FirstAtTheOffset, HubsWord, OffsetStart, OtherEvent};
pub(crate) use at_the_return::WithEpoch;

/// After so long with an open receiver at the right place, the connection counts as repaired, also if nothing new has come (decision 0110, point 3).
const REPAIRED_AFTER: Duration = Duration::from_secs(30);

/// Why a read of the hub gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum LiveReadError {
    /// Another try would not help.
    #[error("no receiver opened{}: {ending}", behind(*.last_sequence_number))]
    NotOpened {
        ending: Ending,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
    /// There is no other try.
    #[error(
        "the hub could not be opened{}: {}, after {} tries in {:.1} seconds{}", behind(*.last_sequence_number), words_of(.end), .end.tries, .end.elapsed.as_secs_f64(),
        .trouble.map(|trouble| format!("; the last trouble: {trouble}")).unwrap_or_default()
    )]
    GaveUp {
        end: RequestEnd,
        /// What failed last.
        trouble: Option<Trouble>,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
    /// Where it decides about the tries to open the hub.
    #[error("the program's own retry strategy panicked")]
    StrategyPanicked(SharedPanic),
    /// The receiver was open, and another try would not help.
    #[error("the read ended{}: {ending}", behind(*.last_sequence_number))]
    Ended {
        ending: Ending,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
    /// A question how far the partition goes has failed in a way that ends the read. If an event waited for the answer, it has not come out.
    #[error("the read ended{}, since the hub could not be asked whether events are missing there: {why}", behind(*.last_sequence_number))]
    NotAsked {
        why: NoRange,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
    /// At a sequence number, at the newest event or at a time. No event has come out.
    #[error("the read could not start at {requested}{}: {why}", unasked(*.first_found))]
    NotStarted {
        requested: Wanted,
        /// Of the first event from there on, if one had come. The hub had to be asked whether events are missing before it.
        first_found: Option<i64>,
        why: NotUseful,
    },
    /// The hub hasn't the event at whose offset the read was to start (ITEM-19). Nothing has come out. The words leave the offset out: it can be any text.
    #[error("the offset at which the read is to start was not found: {0}")]
    OffsetNotFound(HubsWord),
    /// Nobody could ask the hub for the offset at the end of the answer time.
    #[error("{}", not_reached(*.time, *.trouble))]
    NotReached { time: Duration, trouble: Trouble },
    /// A message says of itself what the read can't go on with, or there is no memory for it.
    #[error(transparent)]
    Message(#[from] LiveError),
    /// The hub holds another event under the number of one that the read knows (ITEM-18, "A mismatch").
    #[error(transparent)]
    PositionMismatch(#[from] Box<HubMismatch>),
    /// The same at a start, but the offset of the event that it holds can't be used. So the error has none (decision 0182, point 3).
    #[error(transparent)]
    MismatchWithoutOffset(#[from] Box<HubMismatchWithoutOffset>),
    /// The hub has gone back behind an event that it had named (decision 0166, point 8).
    #[error(transparent)]
    HasGoneBack(#[from] Box<HubHasGoneBack>),
    /// After a break. The hub holds neither this event nor a later one.
    #[error("after a break, the hub refused to go on at the event with the sequence number {}, enqueued at {}", .place.sequence_number, .place.enqueued_time)]
    PlaceRefused {
        place: EventPosition,
        ending: Ending,
    },
    /// After a break. Where the numbers and the times are the same, the offsets differ, or what couldn't be read can be read now.
    #[error(
        "after a break, the hub did not give again the event with the sequence number {}, enqueued at {}: the one with the number {}, enqueued at {}, \
         came in its place", .awaited.sequence_number, .awaited.enqueued_time, .found.sequence_number, .found.enqueued_time
    )]
    NotTheSame {
        awaited: EventPosition,
        found: EventPosition,
    },
    /// The read had gone to the files, and the hub's first event as it came back has another epoch, or none. So the hub may have lost events meanwhile and given others their numbers.
    /// It stands here until a notice in the stream takes its place.
    #[error(
        "the hub may have another history now than before the read went to the files: it left the hub with {left}, and has found {found}"
    )]
    AnotherEpoch {
        left: WithEpoch,
        found: WithEpoch,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
}

impl Ranked for LiveReadError {
    fn rank(&self) -> Rank {
        match self {
            Self::NotOpened { ending, .. } | Self::Ended { ending, .. }
                if ending.kind == EndingKind::PlaceRefused =>
            {
                Rank::Sign
            }
            Self::NotOpened { ending, .. } | Self::Ended { ending, .. }
                if ending.kind == EndingKind::OutOfMemory =>
            {
                Rank::Memory
            }
            Self::PlaceRefused { .. }
            // A new read has no epoch to compare with, so it would never meet this again.
            | Self::AnotherEpoch { .. }
            | Self::Message(LiveError::Event {
                fault: LiveFault::SequenceNumberNotRising,
                ..
            }) => Rank::Sign,
            Self::StrategyPanicked(_) => Rank::Strategy,
            Self::NotAsked { why, .. }
            | Self::NotStarted {
                why: NotUseful::Failed(why),
                ..
            } if matches!(why, NoRange::StrategyPanicked(_)) => Rank::Strategy,
            Self::NotAsked { why, .. }
            | Self::NotStarted {
                why: NotUseful::Failed(why),
                ..
            } if matches!(why, NoRange::OutOfMemory) => Rank::Memory,
            Self::Message(LiveError::Memory(_)) => Rank::Memory,
            Self::NotOpened { .. }
            | Self::Ended { .. }
            | Self::NotAsked { .. }
            | Self::NotStarted { .. }
            | Self::Message(LiveError::Event { .. })
            | Self::NotTheSame { .. }
            | Self::GaveUp { .. }
            | Self::OffsetNotFound(_)
            | Self::NotReached { .. }
            | Self::PositionMismatch(_)
            | Self::MismatchWithoutOffset(_)
            | Self::HasGoneBack(_) => Rank::Other,
        }
    }
}

/// Why a try to have a receiver has failed. It has no text of the hub's, nor of a library's.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum Trouble {
    #[error(transparent)]
    Ended(Ending),
    #[error("a receiver was open, but the last event did not come again")]
    NothingCame,
    #[error("no receiver was open yet")]
    NotOpenYet,
}

fn behind(number: Option<i64>) -> String {
    number.map_or_else(String::new, |number| {
        format!(" behind the event with the sequence number {number}")
    })
}

fn unasked(first_found: Option<i64>) -> String {
    first_found.map_or_else(
        || ", since the hub did not say how far the partition goes".to_owned(),
        |number| {
            format!(", since the hub did not say whether events are missing before the first one, which has the number {number}")
        },
    )
}

/// The hub hasn't come to the event that was its newest one. The words leave the offsets out: the hub's can be any text.
#[derive(Debug, thiserror::Error)]
#[error(
    "the hub has another history than before: its newest event was the one with the sequence number {}, enqueued at {}, and {}",
    .before.position.sequence_number, .before.position.enqueued_time,
    .now.as_ref().map_or_else(|| "now it has never had one".to_owned(), |now| {
        format!("now it is the one with the number {}, enqueued at {}", now.position.sequence_number, now.position.enqueued_time)
    })
)]
pub(crate) struct HubHasGoneBack {
    pub(crate) before: Reference,
    /// `None` if it says that the partition never had one.
    pub(crate) now: Option<Reference>,
}

fn words_of_a_mismatch(expected: EventPosition, found: EventPosition) -> String {
    let (number, time) = (found.sequence_number, found.enqueued_time);
    if number == expected.sequence_number {
        return format!(
            "the hub holds another event under the sequence number {number} than before: it was enqueued at {time}, and the one before at {}",
            expected.enqueued_time
        );
    }
    format!(
        "the hub has another history than before: it had the event with the sequence number {}, enqueued at {}, and now gives the one with the number {number}, \
         enqueued at {time}",
        expected.sequence_number, expected.enqueued_time
    )
}

/// Two events that can't be of one history: two different ones under one number, or one that would have had to come before the other. The words leave the offsets
/// out: the hub's can be any text.
#[derive(Debug, thiserror::Error)]
#[error("{}", words_of_a_mismatch(.expected.position, .found.position))]
pub(crate) struct HubMismatch {
    /// The checkpoint's, or one that the hub had named or given before.
    pub(crate) expected: Reference,
    /// The one in the hub.
    pub(crate) found: Reference,
}

/// Another event under the number of one that the hub had named or given before. Its offset can't be used.
#[derive(Debug, thiserror::Error)]
#[error(
    "the hub holds another event under the sequence number {} than before, and its offset can't be used: it was enqueued at {}, and the one before at {}",
    .found.sequence_number, .found.enqueued_time, .expected.position.enqueued_time
)]
pub(crate) struct HubMismatchWithoutOffset {
    /// The one from before.
    pub(crate) expected: Reference,
    /// The one in the hub.
    pub(crate) found: EventPosition,
}

type Opening<R> = Pin<Box<dyn Future<Output = Result<R, Ending>> + Send>>;

/// The way to the hub.
enum Link<R> {
    /// There is none. The next try can have to wait.
    Closed,
    /// It is kept while the program waits for nothing, and its time runs on. So a program that gives up each wait after a few seconds gets in
    /// all the same, or hears that the opening took too long. An answer that has come counts, also if the program looks only later.
    Opening(Opening<R>),
    Open(Open<R>),
    /// The read has ended.
    Over,
}

struct Open<R> {
    receiver: R,
    since: Instant,
    /// The strategy has yet to hear that it works.
    owes_repair: bool,
}

/// The events that have to come back after a break.
///
/// This holds at most one message for each partition, and the offsets of two other events. None is longer than the longest message that the hub may send.
/// Nothing is copied for an event that comes out: its message is the reader's own, and is kept until the next one has come out. All are the
/// program's data, so there is no `Debug`, and no words of an error show them.
#[derive(Default)]
struct Kept {
    /// Of the last event that came out, or of the one behind which the read began.
    last: Option<Message>,
    /// The one that the checkpoint names, until an event has come out or the hub has given this one. It stays what the read goes by, also if it has gone.
    named: Option<Reference>,
    /// The newest event behind that one that couldn't be read, and was reported.
    unreadable: Option<Reference>,
}

impl Kept {
    /// The program hears that this event can't be read.
    fn reports(&mut self, event: Reference) -> Result<(), LiveError> {
        // The hub's own form of the checkpoint's event is what has to come back.
        if let Some(named) = &mut self.named
            && named.position == event.position
        {
            *named = copy_of(&event)?;
        }
        self.unreadable = Some(event);
        Ok(())
    }
}

/// What has come of a wait for an open receiver.
enum Came {
    Messages(Result<(), Ending>),
    /// Nothing, for as long as the read has waited for it.
    Nothing,
    /// Nothing, and the receiver has been open for long enough to count as repaired.
    Repaired,
    /// Nor will it, for all tries together.
    TimeIsUp,
    /// Nothing, but the hub has said how far the partition goes, or gives no useful answer.
    Answer(Result<Result<Useful, NotUseful>, NoRange>),
}

impl Came {
    fn is_a_refusal(&self) -> bool {
        matches!(self, Self::Messages(Err(ending)) if ending.kind == EndingKind::PlaceRefused)
    }
}

/// What the hub has named, and what that means.
type Said = (Newest, Option<EventPosition>);

/// Counts how long the read waits, also if the wait is dropped.
struct Waiting<'s> {
    silence: &'s mut Silence,
    since: Instant,
}

impl Drop for Waiting<'_> {
    fn drop(&mut self) {
        self.silence.has_waited(self.since.elapsed());
    }
}

/// What follows from an event behind a jump. It waits until it is known what the jump means.
struct Held {
    jump: Jump,
    item: Item,
    /// Of the last event that came out before this one.
    last_sequence_number: Option<i64>,
}

/// See the module. After an error it is at its end.
pub(crate) struct LiveRead<P: HubPartition> {
    partition: P,
    /// Where the read begins, until an event has come. The hub is opened there again if it breaks before that.
    place: Place,
    link: Link<P::Receiver>,
    tries: HubTries,
    /// What has failed last, since a receiver was open.
    trouble: Option<Trouble>,
    kept: Kept,
    /// An event gets its receiver this long to come back after a break. At a jump, the hub has as long for an answer.
    answer_time: Duration,
    /// What has come and has not been looked at.
    messages: VecDeque<Message>,
    /// No other message is worked off before this has come out.
    held: Option<Held>,
    /// A start at a number, at the newest event or at a time, until the hub has said how far the partition goes. The hub isn't opened before that.
    sought_start: Option<SoughtHubStart>,
    /// A start at an offset, until the hub has given its first event.
    sought_offset: Option<OffsetStart>,
    /// What it has given there. It stays when the read is over, for whoever looks in the files next.
    first_at_the_offset: Option<FirstAtTheOffset>,
    /// What there is only at a start at a number, at the newest event or at a time, from then on until its first event has come out.
    number: Option<HubStart>,
    /// What follows from that event. It waits like the one behind a jump.
    first_event: Option<FirstEvent>,
    jumps: JumpCheck,
    silence: Silence,
    /// It counts once the program takes items. Whoever only looks whether the hub has a place has a time of their own for that (decision 0067, point 2).
    silence_counts: bool,
    /// While the read decides a switch after a stall of Capture.
    forced: Option<ForcedSwitch>,
    /// Why the hub is silent, or where the start is. It is never under way together with the one at a jump.
    question: Option<RepeatedQuestion>,
    /// It failed in a way that ends the read, but something came from the receiver at the same moment. That comes out first.
    failed_question: Option<NoRange>,
    /// The event at which the read has ended. While an event is looked at, this is that one. At a start, one from before it doesn't count.
    ends_at: Option<FailedAt>,
    /// Where the start was when the read ended at it.
    ended_start: Option<HubStart>,
    /// A failure of the strategy or a lack of memory that has given way to a sign of another history. Whoever goes on in spite of that sign asks for it.
    gave_way: Option<LiveReadError>,
    /// What the hub had named when a silence was over. The new receiver shows what that means.
    sought: Option<Said>,
    /// Whether there has been a receiver.
    has_been_open: bool,
    steps: LiveSteps,
    reader: LiveEventReader,
    state: ReadState,
    /// The hub's first event in a read from the earliest one or from a number, until it is taken.
    first: Option<Reference>,
    first_checkpoint: FirstCheckpoint,
    /// Until the gap item for it is out.
    lost: Option<Result<LostPlace, LiveError>>,
    /// The event with which the program's read left the hub, until the hub's first event is compared with it.
    left_with: Option<WithEpoch>,
    another_epoch: Option<LiveReadError>,
    /// What follows from the last message and has not been given: three items, or two and an error, at most.
    ready: VecDeque<Result<Item, LiveReadError>>,
}

impl<P: HubPartition> fmt::Debug for LiveRead<P> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LiveRead")
            .field("place", &self.place)
            .finish_non_exhaustive()
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// `max_map_entries` is the limit for one map of an event, as for files (decision 0123, point 1). At a jump in the numbers, the hub has
    /// `answer_time` for a useful answer, and after a break for the event at which the read goes on.
    pub(crate) fn new(
        partition: P,
        start: LiveStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let (own, lack) = match copy_of_start(&start) {
            Ok(own) => (own, None),
            Err(error) => (LiveStart::Earliest, Some(error)),
        };
        let limit = max_map_entries;
        let mut read = Self::inside_another(partition, own, limit, answer_time, access);
        // It stays the program's place, also if there is no memory to read from there.
        read.first_checkpoint = FirstCheckpoint::of(start_for_files_too(start));
        if let Some(error) = lack {
            read.fails(error.into());
        }
        read
    }

    /// The same for whoever has this read opened, gives its items out, and keeps the first checkpoint.
    pub(crate) fn inside_another(
        partition: P,
        start: LiveStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let mut state = ReadState::default();
        let mut kept = Kept::default();
        let mut lack = None;
        let mut jumps = JumpCheck::new(answer_time);
        if let LiveStart::Event { event, side } = &start {
            // What is up to it isn't to come, and takes no place of what is.
            let behind = event.position.sequence_number;
            jumps.heard().goes_on_behind(behind);
            match copy_of(event) {
                Ok(event) => kept.named = Some(event),
                Err(error) => lack = Some(error),
            }
            if let Side::After {
                merge_time: Some(time),
            } = side
            {
                state.start_at_merge_time(*time);
            }
        }
        let mut read = Self {
            partition,
            place: start.place(),
            steps: LiveSteps::new(start),
            link: Link::Closed,
            silence: Silence::new(access.silence),
            silence_counts: false,
            forced: None,
            question: None,
            failed_question: None,
            ends_at: None,
            ended_start: None,
            gave_way: None,
            sought: None,
            has_been_open: false,
            tries: HubTries::new(access),
            trouble: None,
            kept,
            answer_time,
            messages: VecDeque::new(),
            held: None,
            sought_start: None,
            sought_offset: None,
            first_at_the_offset: None,
            number: None,
            first_event: None,
            jumps,
            reader: LiveEventReader::new(max_map_entries),
            state,
            first: None,
            first_checkpoint: FirstCheckpoint::kept_elsewhere(),
            lost: None,
            left_with: None,
            another_epoch: None,
            ready: VecDeque::new(),
        };
        if let Some(error) = lack {
            read.fails(error.into());
        }
        read
    }

    /// The files have this event, or the hub had it at the start. If the stream goes past it without it, a gap item says so, and the hub isn't asked about the jump. To
    /// be called before the event behind such a jump is looked at.
    pub(crate) fn remembers(&mut self, event: KnownEvent) {
        self.steps.remembers(event);
    }

    /// What the hub has said before this read of it. It can still show a loss, at any later jump.
    pub(crate) fn has_heard(&mut self, heard: &Heard) {
        *self.jumps.heard() = *heard;
    }

    /// All that the hub has said by now, to this read of it and before.
    pub(crate) fn what_the_hub_said(&mut self) -> Heard {
        *self.jumps.heard()
    }

    /// The hub has shown that it has the read's history again, with the first event of this read of it. What it had said before that was of another one (decision 0191,
    /// point 4).
    pub(crate) fn forgets_what_was_said(&mut self) {
        *self.jumps.heard() = Heard::nothing_since_the_stream_began();
    }

    /// Whoever has this read opened knows of these events.
    pub(crate) fn remembers_all(&mut self, known: KnownEvents) {
        self.steps.remembers_all(known);
    }

    /// What the hub has named up to the last event isn't to come any more. Behind a jump, this waits until that is settled.
    fn catches_up(&mut self) {
        if let Some(last) = self.steps.last_number() {
            self.jumps.heard().goes_on_behind(last);
        }
    }

    /// Waits until the next item is there, or the read is over. The item stays in [`Self::ready`].
    ///
    /// If the future is dropped, nothing is lost, and the next call goes on where it was.
    pub(crate) async fn comes_to_its_next_item(&mut self) {
        self.silence_counts = true;
        while self.ready.is_empty() && !self.is_over() {
            self.goes_on().await;
        }
    }

    /// The next item. It waits for as long as the hub has none. An error is the last thing that comes, and `None` follows.
    ///
    /// If the future is dropped, nothing is lost, and the next call goes on where it was.
    pub(crate) async fn next(&mut self) -> Option<Result<Item, LiveReadError>> {
        self.comes_to_its_next_item().await;
        self.lost = None;
        if let Some(Ok(item)) = self.ready.front()
            && let Err(error) = self.first_checkpoint.sees(item.events())
        {
            // The event doesn't come out, and no error is ready behind it.
            self.ready.clear();
            self.fails_behind(LiveError::from(error).into(), None);
        }
        self.ready.pop_front()
    }

    /// See [`Self::gave_way`].
    pub(crate) fn take_what_gave_way(&mut self) -> Option<LiveReadError> {
        self.gave_way.take()
    }

    /// As [`first_of`], and a sign hides neither of the two failures that it goes before.
    fn weighs(&mut self, error: LiveReadError, other: Option<LiveReadError>) -> LiveReadError {
        let Some(other) = other else {
            return error;
        };
        let (first, second) = if other.rank() < error.rank() {
            (other, error)
        } else {
            (error, other)
        };
        if first.rank() == Rank::Sign && matches!(second.rank(), Rank::Strategy | Rank::Memory) {
            self.gave_way = Some(match self.gave_way.take() {
                Some(before) => first_of(before, Some(second)),
                None => second,
            });
        }
        first
    }

    /// What the read would end with behind the events that it has in hand. Whoever gives its items out doesn't give those.
    pub(crate) fn take_failed_question(&mut self) -> Option<LiveReadError> {
        (self.failed_question.take()).map(|why| not_told(why, None))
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
    ) -> Result<Option<&Start>, LiveReadError> {
        while self.first_checkpoint.is_unknown() && !self.is_over() {
            self.goes_on().await;
        }
        // Then the error is all that is there, unless it has come out already.
        if self.first_checkpoint.is_unknown()
            && let Some(Err(error)) = self.ready.pop_front()
        {
            return Err(error);
        }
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

    /// For whoever has this read opened and gives its items out.
    pub(crate) fn take_first_checkpoint(&mut self) -> FirstCheckpoint {
        self.first_checkpoint.take()
    }

    /// Comes back once it is known what follows from the hub's first event, or the read has ended. At a start at a number, that event can still wait for
    /// what the hub says of those before it. Nothing is asked for that here.
    pub(crate) async fn meets_the_first_event(&mut self) {
        while !self.steps.has_met_an_event() && self.first_event.is_none() && !self.is_over() {
            self.goes_on().await;
        }
    }

    /// Why there is no open receiver. `None` if there is one.
    pub(crate) fn trouble(&self) -> Option<Trouble> {
        let is_open = matches!(self.link, Link::Open(_));
        self.trouble.or((!is_open).then_some(Trouble::NotOpenYet))
    }

    /// The next item, if it is there already.
    pub(crate) fn ready(&self) -> Option<&Result<Item, LiveReadError>> {
        self.ready.front()
    }

    /// Takes it.
    pub(crate) fn take_ready(&mut self) -> Option<Result<Item, LiveReadError>> {
        self.ready.pop_front()
    }

    /// Takes the first event of a read from the earliest one or from a number, whether it can be read or not. `None` if none has come, or the read has ended.
    pub(crate) fn take_first(&mut self) -> Option<Reference> {
        self.first.take()
    }

    /// The number of the first event at a start at a number, while it waits for what the hub says of those before it. With its place, if its time can be used.
    pub(crate) fn waiting_first(&self) -> Option<(i64, Option<EventPosition>)> {
        (self.first_event.as_ref()).map(|first| (first.number, first.next_found))
    }

    fn is_over(&self) -> bool {
        matches!(self.link, Link::Over)
    }

    /// Does the next thing that brings the read on. If the future is dropped, nothing is lost.
    async fn goes_on(&mut self) {
        if self.held.is_some() {
            self.settles_the_jump().await;
            return;
        }
        if self.first_event.is_some() {
            self.settles_the_first_event().await;
            return;
        }
        if let Some(message) = self.messages.pop_front() {
            self.works_off(message);
            return;
        }
        if let Some(why) = self.failed_question.take() {
            self.is_not_told(why, self.state.last_sequence_number());
            return;
        }
        if let Some(start) = self.sought_start {
            self.looks_for_the_start(start).await;
            return;
        }
        if self.sought_offset.is_some() {
            self.looks_for_the_offset().await;
            return;
        }
        self.goes_on_at_the_link().await;
    }

    /// Does the next thing to have a receiver, or waits for what the open one brings.
    async fn goes_on_at_the_link(&mut self) {
        match &mut self.link {
            Link::Closed => self.tries_again().await,
            Link::Opening(opening) => {
                let opened = tokio::select! {
                    // An opening that is done counts, however late the program looks.
                    biased;
                    opened = opening.as_mut() => Some(opened),
                    () = ends(self.tries.end()) => None,
                };
                match opened {
                    Some(Ok(receiver)) => self.is_open(receiver),
                    Some(Err(ending)) => self.has_ended(ending),
                    None => self.runs_out_of_time(),
                }
            }
            Link::Open(_) => self.waits_for_messages().await,
            Link::Over => {}
        }
    }

    /// Does what follows from a message. A question of a silence can have failed before the message came (decision 0183). An item that is ready by then is settled without
    /// that question, and comes first. One that still needs the hub's answer isn't ready.
    fn works_off(&mut self, message: Message) {
        // A message that ends the read can count there already.
        let last_sequence_number = self.state.last_sequence_number();
        if let Err(error) = self.look_at(message) {
            self.fails_behind(error, last_sequence_number);
            return;
        }
        self.ends_at = None;
        // The first event of a start can wait for an answer although its own error comes behind that. It can't be used, so it is no sign.
        if (self.first_event.as_ref()).is_some_and(|first| first.item.is_err())
            && let Some(why) = self.failed_question.take()
        {
            self.is_not_told(why, last_sequence_number);
        }
    }

    /// Whether the open receiver has to bring something within the answer time.
    fn is_looking(&self) -> bool {
        self.sought.is_some() || self.doubted().is_some() || self.steps.looks_for_its_place()
    }

    /// The look for an offset has a time of its own.
    fn counts_the_silence(&self) -> bool {
        match &self.forced {
            Some(forced) => forced.counts_the_silence(),
            None => self.silence_counts && self.sought_offset.is_none(),
        }
    }

    /// Whether the limit for all tries runs although a receiver is open (decision 0174). After a stall of Capture, it is only about the opening.
    fn runs_out_while_open(&self) -> bool {
        self.is_looking() && self.forced.is_none()
    }

    /// Until when the open receiver may bring nothing before the hub is asked why. `None` if it isn't asked.
    fn silent_until(&self, opened: Instant) -> Option<(Instant, Duration)> {
        if self.forced.as_ref().is_some_and(ForcedSwitch::is_new) {
            return Some((opened, self.answer_time));
        }
        (self.counts_the_silence()).then(|| (Instant::now(), self.silence.left()))
    }

    /// Waits for the receiver that is open, and does what follows.
    async fn waits_for_messages(&mut self) {
        self.catches_up();
        let looks = self.is_looking();
        let counts = self.counts_the_silence();
        let can_be_repaired = !self.runs_out_while_open();
        let Link::Open(Open { since, .. }) = self.link else {
            return;
        };
        let silent = self.silent_until(since);
        let is_silent = silent.is_some_and(|(since, length)| since.elapsed() >= length);
        if self.question.is_none() && !looks && is_silent {
            self.question = Some(RepeatedQuestion::begins(&self.partition, None));
            if let Some(forced) = &mut self.forced {
                forced.is_asked();
            }
        }
        let Link::Open(open) = &mut self.link else {
            return;
        };
        let repaired = (open.owes_repair && can_be_repaired).then_some((since, REPAIRED_AFTER));
        self.jumps.forgets_the_answer();
        let came = if let Some(question) = &mut self.question {
            // The answer time bounds this, and no longer the limit for all tries: what the hub says still counts behind that.
            tokio::select! {
                biased;
                came = open.receiver.receive(&mut self.messages) => Came::Messages(came),
                () = ends(repaired) => Came::Repaired,
                answer = question.ends(&self.partition, self.answer_time, self.jumps.heard(), hears(&mut self.number)) => Came::Answer(answer),
            }
        } else if looks {
            let end_of_tries = self.tries.end();
            // If both are over once the program looks, the one that ended first counts.
            let is_cut_short = end_of_tries.is_some_and(|(began, limit)| {
                let end = began.checked_add(limit);
                let answer_is_due = since.checked_add(self.answer_time);
                end.is_some_and(|end| answer_is_due.is_none_or(|due| end < due))
            });
            tokio::select! {
                biased;
                came = open.receiver.receive(&mut self.messages) => Came::Messages(came),
                () = ends(end_of_tries.filter(|_| is_cut_short)) => Came::TimeIsUp,
                () = passes(since, self.answer_time) => Came::Nothing,
                () = ends(repaired) => Came::Repaired,
            }
        } else {
            let _waiting = counts.then_some(Waiting {
                silence: &mut self.silence,
                since: Instant::now(),
            });
            tokio::select! {
                biased;
                came = open.receiver.receive(&mut self.messages) => Came::Messages(came),
                () = ends(repaired) => Came::Repaired,
                () = ends(silent) => Came::Nothing,
            }
        };
        self.counts_what_ran_out(since);
        // The program may have been away as the repair fell due. Then that comes first, and what has come after it.
        let is_repaired = can_be_repaired && since.elapsed() >= REPAIRED_AFTER;
        if is_repaired && let Err(error) = self.has_answered() {
            // Of what has come, only a refusal goes before that. Nobody has looked at the messages yet.
            if !came.is_a_refusal() {
                return self.fails(error);
            }
            if let LiveReadError::StrategyPanicked(panic) = error {
                self.failed_question = Some(NoRange::StrategyPanicked(panic));
            }
        }
        self.hears(came, looks);
    }

    /// Does what follows from a wait for an open receiver.
    fn hears(&mut self, came: Came, looks: bool) {
        match came {
            Came::Messages(Ok(())) => {
                self.silence.begins_anew();
                self.failed_question = self.lets_go_of_the_question();
            }
            Came::Messages(Err(ending)) => {
                let asked = self.lets_go_of_the_question();
                self.failed_question = self.failed_question.take().or(asked);
                match self
                    .failed_question
                    .take_if(|_| ending.kind != EndingKind::PlaceRefused)
                {
                    Some(why) => self.is_not_told(why, self.state.last_sequence_number()),
                    None => self.has_ended(ending),
                }
            }
            Came::Nothing if looks => match self.sought.take().or_else(|| self.doubted()) {
                Some(said) => match self.last_event() {
                    Ok(last) => self.looked_in_vain(last, Some(said)),
                    Err(error) => self.fails(error.into()),
                },
                None => self.question = Some(RepeatedQuestion::begins(&self.partition, None)),
            },
            // The strategy has heard that the connection is repaired. Or the silence is over, and the question comes next.
            Came::Repaired | Came::Nothing => {}
            Came::Answer(answer) => {
                self.question = None;
                match answer {
                    Ok(answer) => self.has_been_told(answer.ok(), looks),
                    Err(why) => self.is_not_told(why, self.state.last_sequence_number()),
                }
            }
            Came::TimeIsUp => {
                self.trouble = Some(Trouble::NothingCame);
                self.runs_out_of_time();
            }
        }
    }

    /// Something has come from the receiver, and goes first. An answer that is there by now still counts at the next jump. This is the failure that ends the
    /// read, if the question has come to one.
    fn lets_go_of_the_question(&mut self) -> Option<NoRange> {
        self.sought = None;
        (self.question.take()?)
            .gives_up(self.jumps.heard(), hears(&mut self.number))
            .err()
    }

    /// The question has failed in a way that ends the read. The number is that of the last event that came out.
    fn is_not_told(&mut self, why: NoRange, last_sequence_number: Option<i64>) {
        self.fails_behind(not_told(why, last_sequence_number), last_sequence_number);
    }

    /// The event against which the hub's newest one is held.
    fn last_event(&self) -> Result<Option<LastEvent>, LiveError> {
        if let Some(event) = &self.kept.unreadable {
            let position = event.position;
            return Ok(Some(LastEvent {
                position,
                is_due: false,
            }));
        }
        let position = match &self.kept.last {
            Some(message) => Some(position_of(message.bytes())?),
            None => self.kept.named.as_ref().map(|event| event.position),
        };
        Ok(position.map(|position| LastEvent {
            position,
            is_due: self.steps.is_due(),
        }))
    }

    /// The hub has said how far the partition goes, or gives no useful answer. `looks` says whether the receiver should have brought something by now.
    fn has_been_told(&mut self, answer: Option<Useful>, looks: bool) {
        let last = match self.last_event() {
            Ok(last) => last,
            Err(error) => return self.fails(error.into()),
        };
        let range = answer.map(|answer| answer.range);
        if let Some(events) = range
            .as_ref()
            .and_then(|range| self.finds_another_history(range))
        {
            self.is_another_history(events);
            return;
        }
        let said = (range.as_ref()).map(|range| (self.judges(last, range), newest_of(range)));
        if looks {
            self.looked_in_vain(last, said);
            return;
        }
        self.silence.begins_anew();
        if self.forced.is_some() && !matches!(said, Some((Newest::Later, _))) {
            // The hub has held a later event already, so this answer is old and shows nothing, not even that the place is right.
            return;
        }
        match said {
            None => {}
            Some((Newest::Known, _)) => self.steps.is_confirmed(),
            Some((Newest::Later | Newest::Unclear, _)) => {
                if self.silence.covers() {
                    // A silent receiver is no failed try then (ITEM-25). If the connection isn't repaired by now, the same try goes on.
                    self.link = Link::Closed;
                    self.tries.runs_on();
                } else {
                    // If the connection isn't repaired by now, the receiver has fallen silent before that. Otherwise no try is under way that could fail.
                    self.has_failed(RetryFailure::NoAnswer, Trouble::NothingCame);
                }
                self.sought = said;
                self.doubts(said, range);
            }
        }
    }

    /// The receiver has brought nothing for the answer time.
    fn looked_in_vain(&mut self, last: Option<LastEvent>, said: Option<Said>) {
        if let Some(forced) = &mut self.forced {
            // It isn't a loss yet: the files can have the events by now.
            forced.is_silent_again(said);
            return;
        }
        let has_named_a_place = last.is_some() || self.number.is_some();
        match self.silence.looked_in_vain(has_named_a_place, said) {
            EmptyLook::Failed => {
                if self.tries.has_no_time() {
                    self.trouble = Some(Trouble::NothingCame);
                    self.runs_out_of_time();
                } else {
                    self.has_failed(RetryFailure::NoAnswer, Trouble::NothingCame);
                }
                return;
            }
            EmptyLook::Gone => {
                let gap = match &mut self.number {
                    Some(number) => number.everything_has_gone(),
                    None => self.steps.everything_has_gone(),
                };
                self.ready.push_back(Ok(Item::Gap(gap)));
            }
            EmptyLook::Waits => {
                if let Some(number) = &mut self.number {
                    number.doubts_no_more();
                }
                if matches!(said, Some((Newest::Known, _))) {
                    self.steps.is_confirmed();
                }
            }
        }
        self.silence.begins_anew();
        self.tries.stands_still();
    }

    /// Does the next thing to have a receiver: waits, or begins to open one.
    async fn tries_again(&mut self) {
        self.tries.begins();
        if !self.tries.is_over() {
            // If each try fails at once and no wait is granted, nothing else here would let the program's other tasks run. It comes before the strategy is
            // asked, so that a try that it allows goes out. A panic of the strategy waits for no other turn.
            task::consume_budget().await;
        }
        match self.tries.next() {
            NextTry::Waits { since, length } => passes(since, length).await,
            NextTry::Opens => match self.goes_back_to_its_place() {
                Ok(place) => self.link = Link::Opening(Box::pin(self.partition.open(place))),
                Err(error) => self.fails(error.into()),
            },
            NextTry::Over(end) => {
                let error = match self.tries.take_panic(&end) {
                    Some(panic) => LiveReadError::StrategyPanicked(panic),
                    None => LiveReadError::GaveUp {
                        end,
                        trouble: self.trouble,
                        last_sequence_number: self.state.last_sequence_number(),
                    },
                };
                self.fails(error);
            }
        }
    }

    /// What the read goes by: the last event that came out, or else the one that the checkpoint names. `None` before any event has come: the start is made
    /// again then, and compares that one itself.
    fn reference(&self) -> Result<Option<Reference>, LiveError> {
        if let Some(message) = &self.kept.last {
            return event_of(message.bytes()).map(Some);
        }
        let named = (self.kept.named.as_ref()).filter(|_| self.steps.has_met_an_event());
        named.map(copy_of).transpose()
    }

    /// Where the next receiver begins: at what the read goes by, or else at the newest event that was reported. The steps hear what has to come back
    /// there. Before any event has come, the start is made again.
    fn goes_back_to_its_place(&mut self) -> Result<Place, LiveError> {
        let last = self.reference()?;
        // The checkpoint's own event can be the unreadable one. It has to come back once.
        let position = last.as_ref().map(|last| last.position);
        let unreadable = (self.kept.unreadable.as_ref())
            .filter(|event| Some(event.position) != position)
            .map(copy_of)
            .transpose()?;
        if let Some(number) = &mut self.number {
            number.is_opened();
            self.place = number.place();
        }
        let place = (last.as_ref().or(unreadable.as_ref())).map_or_else(
            || self.place.clone(),
            |event| Place::AtNumber(event.position.sequence_number),
        );
        if last.is_some() || unreadable.is_some() {
            self.steps.is_opened_again(last, unreadable);
        } else if self.has_been_open && self.forced.is_none() {
            self.steps.starts_again();
        }
        Ok(place)
    }

    fn is_open(&mut self, receiver: P::Receiver) {
        self.tries.memory().token_came();
        self.tries.memory().name_was_found();
        self.trouble = None;
        self.has_been_open = true;
        self.link = Link::Open(Open {
            receiver,
            since: Instant::now(),
            owes_repair: true,
        });
        if let Some(forced) = &mut self.forced {
            forced.is_opened();
        }
        if !self.runs_out_while_open() {
            self.tries.stands_still();
        }
    }

    /// A receiver has ended, or none has opened.
    fn has_ended(&mut self, ending: Ending) {
        notes_what_worked(&ending, self.tries.memory());
        if let Some(why) = failure_of(&ending) {
            self.has_failed(why, Trouble::Ended(ending));
            return;
        }
        if matches!(
            ending.kind,
            EndingKind::NoRuntime | EndingKind::SpruitIsAtFault
        ) {
            // The hub has said nothing. No other try follows, since the read is over.
            self.tries.has_failed(RetryFailure::Unknown);
        }
        if self.refuses_the_offset(ending.kind) {
            return;
        }
        if ending.kind == EndingKind::PlaceRefused && self.has_gone_back() {
            return;
        }
        let was_open = matches!(self.link, Link::Open(_));
        // Without memory for it, the ending itself still says that the place was refused.
        let last = self.reference().ok().flatten();
        let error = match last.filter(|_| ending.kind == EndingKind::PlaceRefused) {
            Some(last) => LiveReadError::PlaceRefused {
                place: last.position,
                ending,
            },
            None if was_open => LiveReadError::Ended {
                ending,
                last_sequence_number: self.state.last_sequence_number(),
            },
            None => LiveReadError::NotOpened {
                ending,
                last_sequence_number: self.state.last_sequence_number(),
            },
        };
        self.fails(error);
    }

    /// The try has failed, and there can be another one. The receiver closes, if there is one.
    fn has_failed(&mut self, why: RetryFailure, trouble: Trouble) {
        self.link = Link::Closed;
        // What the hub had named before is forgotten. If the next receiver brings nothing either, it is asked anew.
        self.sought = None;
        if let Some(forced) = &mut self.forced {
            forced.try_failed();
        }
        self.trouble = Some(trouble);
        self.tries.has_failed(why);
    }

    /// The time for all tries is over in the middle of one.
    fn runs_out_of_time(&mut self) {
        self.link = Link::Closed;
        self.tries.time_is_up();
    }

    /// An event has come that the program has not had or that ends the read, or the receiver has been open for long enough. The strategy hears of it before
    /// anything comes out for that. If it panics, the event itself stays away, and only a gap item that is settled by then comes.
    fn has_answered(&mut self) -> Result<(), LiveReadError> {
        if let Link::Open(open) = &mut self.link
            && std::mem::take(&mut open.owes_repair)
        {
            (self.tries.has_answered()).map_err(LiveReadError::StrategyPanicked)?;
        }
        Ok(())
    }

    /// Finds out what the jump before the held event means. Its gap item, if one is due, and the event become ready together.
    async fn settles_the_jump(&mut self) {
        let Some(first) = (self.held.as_ref()).map(|held| held.jump.next_found.sequence_number)
        else {
            return;
        };
        let messages = &self.messages;
        let greatest = || {
            let numbers = messages.iter().filter_map(|it| number_of(it.bytes()));
            numbers.fold(first, i64::max)
        };
        let known = self.jumps.settles(&self.partition, greatest).await;
        let Some(held) = self.held.take() else {
            return;
        };
        match known {
            Ok(known) => {
                let named = self.jumps.named();
                let gaps = [held.jump.gap(known, named), held.jump.known_missing(named)];
                let gaps = gaps.into_iter().flatten();
                self.ready.extend(gaps.map(|gap| Ok(Item::Gap(gap))));
                self.ready.push_back(Ok(held.item));
            }
            // Neither the item nor the event comes out before it.
            Err(why) => self.is_not_told(why, held.last_sequence_number),
        }
    }

    /// Whether it still holds a message of the program's data.
    #[cfg(test)]
    pub(crate) fn holds_messages(&self) -> bool {
        self.kept.last.is_some()
            || self.kept.unreadable.is_some()
            || self.first_event.is_some()
            || !self.messages.is_empty()
    }

    /// As if there were none for the event with this number.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for(&mut self, sequence_number: i64) {
        self.state.no_memory_for = Some(sequence_number);
    }

    fn fails(&mut self, error: LiveReadError) {
        self.fails_behind(error, self.state.last_sequence_number());
    }

    /// The read ends behind what is ready, with this error or with another one that it has in hand and that goes before it. The receiver closes now, and not only once the
    /// program has heard of it. The number is that of the last event that came out.
    fn fails_behind(&mut self, error: LiveReadError, last_sequence_number: Option<i64>) {
        self.link = Link::Over;
        let error = if matches!(
            error,
            LiveReadError::Message(LiveError::Memory(_))
                | LiveReadError::NotAsked { .. }
                | LiveReadError::StrategyPanicked(_)
        ) {
            self.tries.is_given_up();
            error
        } else {
            // An answer of the hub's ends the try too, and the strategy can panic as it hears of that.
            let told = self.tries.has_answered().err();
            self.weighs(error, told.map(LiveReadError::StrategyPanicked))
        };
        let error = match self.failed_question.take() {
            Some(why) => self.weighs(not_told(why, last_sequence_number), Some(error)),
            None => error,
        };
        let error = self.another_epoch_in_hand().unwrap_or(error);
        if matches!(error.rank(), Rank::Strategy | Rank::Memory) && self.ready.is_empty() {
            self.ready
                .extend(self.known_to_be_missing().map(|gap| Ok(Item::Gap(gap))));
        }
        self.kept = Kept::default();
        self.sought_offset = None;
        self.ended_start = self.number.take();
        self.first_event = None;
        self.question = None;
        self.sought = None;
        if let Some(forced) = &mut self.forced {
            forced.read_is_over();
        }
        // The program can keep a read that is over, and it needs none of this memory then.
        self.messages = VecDeque::new();
        self.reader = LiveEventReader::new(0);
        self.steps = LiveSteps::new(LiveStart::Earliest);
        self.state = ReadState::default();
        self.first = None;
        self.ready.push_back(Err(error));
    }

    /// A message can't be placed, or there is no memory for it. The gap item before that, if one is due, comes first.
    fn cannot_use(&mut self, error: LiveError, message: &[u8]) -> Result<(), LiveReadError> {
        if let LiveError::Event {
            sequence_number,
            enqueued_time,
            ..
        } = error
        {
            self.ends_at = Some(FailedAt {
                number: sequence_number,
                position: sequence_number.zip(enqueued_time).map(
                    |(sequence_number, enqueued_time)| EventPosition {
                        sequence_number,
                        enqueued_time,
                    },
                ),
                is_whole: false,
            });
            if self.number.is_some() {
                return self.cannot_use_at_the_start(error);
            }
            // A gap item that is due comes out also if the strategy panics.
            let told = self.has_answered();
            let known = self.steps.known();
            let gap = self.steps.cannot_be_placed(sequence_number, enqueued_time);
            self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
            self.puts_its_place_aside(gap.as_ref(), known, message);
            return Err(first_of(error.into(), told.err()));
        }
        Err(error.into())
    }

    /// Works out what follows from a message.
    fn look_at(&mut self, message: Message) -> Result<(), LiveReadError> {
        self.catches_up();
        self.compares_the_epoch(message.bytes())?;
        self.finds_the_offset(message.bytes())?;
        // Each event has memory of its own, since the program can keep it.
        let mut batch = EventBatch::new();
        let is_compared = self.steps.compares();
        let compares = is_compared || self.number.is_some();
        let has_been_opened_again = self.steps.has_been_opened_again();
        let last_sequence_number = self.state.last_sequence_number();
        // An event that may not come out must not count for the merge time.
        let mut apart = ReadState::default();
        let state = if compares {
            &mut apart
        } else {
            &mut self.state
        };
        let reading = match self.reader.read(message.bytes(), state, &mut batch) {
            Ok(reading) => reading,
            Err(error) => return self.cannot_use(error, message.bytes()),
        };
        let arrival = arrival_of(&reading, &batch)?;
        let position = arrival.position;
        let can_be_the_first = (self.number.as_ref()).is_none_or(|it| it.can_begin_with(position));
        self.ends_at = can_be_the_first.then(|| FailedAt::whole(position));
        if self.number.is_some() && !self.comes_to_the_start(arrival)? {
            return Ok(());
        }
        let is_the_first = !is_compared && !self.steps.has_met_an_event();
        self.first = is_the_first.then(|| whole(arrival)).transpose()?;
        let outcome = self.steps.comes(arrival, self.jumps.named());
        let mut told = None;
        if outcome.then != Then::PassOver {
            told = self.has_answered().err();
            self.silence.an_event_came();
        }
        self.ready.extend(outcome.gap.map(|gap| Ok(Item::Gap(gap))));
        self.may_put_its_place_aside(outcome.gap.as_ref(), message.bytes());
        if matches!(outcome.then, Then::Give | Then::GiveInstead(_))
            && let Some(panic) = told.take()
        {
            // The event itself comes after a restart.
            let missing = outcome.known_missing;
            self.ready.extend(missing.map(|gap| Ok(Item::Gap(gap))));
            return Err(panic);
        }
        let item = match outcome.then {
            Then::Give => {
                if compares {
                    self.reader
                        .read(message.bytes(), &mut self.state, &mut batch)?;
                }
                self.kept = Kept {
                    last: Some(message),
                    ..Kept::default()
                };
                Item::Events(batch)
            }
            Then::GiveInstead(gap) => {
                if let LiveReading::Unreadable(UnreadableEvent {
                    position, offset, ..
                }) = reading
                {
                    self.kept.reports(Reference { position, offset })?;
                }
                Item::Gap(gap)
            }
            Then::PassOver => {
                self.has_passed_over(message, has_been_opened_again);
                return Ok(());
            }
            Then::NotRising | Then::Mismatch(_) | Then::NotTheSame(_) => {
                let error = why_it_ends(outcome.then, arrival);
                return Err(self.weighs(error, told));
            }
        };
        self.ready
            .extend(outcome.known_missing.map(|gap| Ok(Item::Gap(gap))));
        self.gives(item, position, outcome.jump, last_sequence_number);
        Ok(())
    }

    fn has_passed_over(&mut self, message: Message, has_been_opened_again: bool) {
        if !has_been_opened_again {
            self.kept.last = Some(message);
            self.kept.named = None;
        }
        if !self.steps.looks_for_its_place() {
            self.tries.stands_still();
        }
    }

    /// At a start, or behind a jump, the item has to wait.
    fn gives(
        &mut self,
        item: Item,
        position: EventPosition,
        jump: Option<Jump>,
        last_sequence_number: Option<i64>,
    ) {
        if self.number.is_some() {
            self.first_event = Some(FirstEvent {
                number: position.sequence_number,
                next_found: Some(position),
                item: Ok(item),
            });
        } else if let Some(jump) = jump {
            self.held = Some(Held {
                jump,
                item,
                last_sequence_number,
            });
        } else {
            self.ready.push_back(Ok(item));
        }
    }
}

fn not_told(why: NoRange, last_sequence_number: Option<i64>) -> LiveReadError {
    if let NoRange::StrategyPanicked(panic) = why {
        LiveReadError::StrategyPanicked(panic)
    } else {
        LiveReadError::NotAsked {
            why,
            last_sequence_number,
        }
    }
}

fn copy_of(event: &Reference) -> Result<Reference, LiveError> {
    Ok(Reference {
        position: event.position,
        offset: copied(&event.offset)?,
    })
}

fn copy_of_start(start: &LiveStart) -> Result<LiveStart, LiveError> {
    Ok(match start {
        LiveStart::Earliest => LiveStart::Earliest,
        LiveStart::Event { event, side } => LiveStart::Event {
            event: copy_of(event)?,
            side: *side,
        },
    })
}

/// The same start, as one that a read of files has too.
fn start_for_files_too(start: LiveStart) -> Start {
    match start {
        LiveStart::Earliest => Start::Earliest,
        LiveStart::Event { event, side } => Start::Resume(Resume {
            event,
            side,
            past_unreadable: false,
        }),
    }
}

/// The event that has come, with its own copy of the offset.
fn whole(arrival: Arrival<'_>) -> Result<Reference, LiveError> {
    Ok(Reference {
        position: arrival.position,
        offset: copied(arrival.offset)?,
    })
}

/// The error of an event that ends the read.
fn why_it_ends(then: Then, arrival: Arrival<'_>) -> LiveReadError {
    match then {
        Then::Mismatch(expected) => match whole(arrival) {
            Ok(found) => Box::new(HubMismatch { expected, found }).into(),
            Err(error) => error.into(),
        },
        Then::NotTheSame(awaited) => LiveReadError::NotTheSame {
            awaited,
            found: arrival.position,
        },
        Then::NotRising | Then::Give | Then::GiveInstead(_) | Then::PassOver => {
            not_placed(LiveFault::SequenceNumberNotRising, Some(arrival.position))
        }
    }
}

/// Comes back once so much time has passed since then, and never if there is no such time.
async fn ends(end: Option<(Instant, Duration)>) {
    match end {
        Some((since, length)) => passes(since, length).await,
        None => std::future::pending().await,
    }
}

/// What the rules are told of the event of a message.
fn arrival_of<'r>(
    reading: &'r LiveReading,
    batch: &'r EventBatch,
) -> Result<Arrival<'r>, LiveReadError> {
    match reading {
        LiveReading::Event => {
            let Some(event) = batch.events().next() else {
                // The reader has just said that there is one. No event may vanish without a sign in any case.
                return Err(not_placed(LiveFault::SequenceNumberUnusable, None));
            };
            Ok(Arrival {
                position: EventPosition {
                    sequence_number: event.sequence_number(),
                    enqueued_time: event.enqueued_time(),
                },
                offset: event.offset(),
                is_readable: true,
            })
        }
        LiveReading::Unreadable(event) => Ok(Arrival {
            position: event.position,
            offset: &event.offset,
            is_readable: false,
        }),
    }
}

fn not_placed(fault: LiveFault, position: Option<EventPosition>) -> LiveReadError {
    LiveReadError::Message(LiveError::Event {
        fault,
        sequence_number: position.map(|position| position.sequence_number),
        enqueued_time: position.map(|position| position.enqueued_time),
    })
}
