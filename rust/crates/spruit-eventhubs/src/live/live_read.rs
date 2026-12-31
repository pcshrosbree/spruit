//! Reads one partition from its hub, from a start to the first failure that another try can't mend.
//!
//! One receiver is open at most. After a break, the hub is opened again at the last event that came out (decision 0110). What it gives there is
//! compared with what the read knows, and nothing new comes out before the place is settled. `hub_tries.rs` says when the next try goes out, and when it
//! is enough.
//!
//! The read asks the hub for messages only when the program asks for the next item and nothing that has come is left. At a jump in the numbers, it
//! asks the hub how far the partition goes before it goes on.

use std::collections::VecDeque;
use std::fmt;
use std::pin::Pin;
use std::time::Duration;

use tokio::task;
use tokio::time::Instant;

use super::hub::{Ending, EndingKind, HubPartition, HubReceiver, Message, Place};
use super::hub_question::{HubQuestion, NoRange};
use super::hub_tries::{HubAccess, HubTries, NextTry, words_of};
use super::jump_check::JumpCheck;
use super::reader::{
    LiveError, LiveEventReader, LiveFault, LiveReading, UnreadableEvent, copied, event_of,
    number_of,
};
use super::steps::{Arrival, Jump, LiveStart, LiveSteps, Then};
use super::try_failure::{failure_of, notes_what_worked};
use crate::event::batch::{EventBatch, ReadState};
use crate::event::position::EventPosition;
use crate::partition::Item;
use crate::partition::resume::{Reference, Side};
use crate::retry::RetryFailure;
use crate::retry::clock::passes;
use crate::retry::run::SharedPanic;
use crate::retry::steps::RequestEnd;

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
    /// At a jump in the numbers. The event behind it has not come out.
    #[error("the read ended{}, since the hub could not be asked whether events are missing there: {why}", behind(*.last_sequence_number))]
    NotAsked {
        why: NoRange,
        /// Of the last event that came out.
        last_sequence_number: Option<i64>,
    },
    /// A message says of itself what the read can't go on with, or there is no memory for it.
    #[error(transparent)]
    Message(#[from] LiveError),
    /// The hub holds another event under the number of one that the read knows (ITEM-18, "A mismatch").
    #[error(transparent)]
    PositionMismatch(#[from] Box<HubMismatch>),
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

/// Two different events under one number. The words leave the offsets out: the hub's can be any text.
#[derive(Debug, thiserror::Error)]
#[error(
    "the hub holds another event under the sequence number {} than before: it was enqueued at {}, and the one before at {}",
    .found.position.sequence_number, .found.position.enqueued_time, .expected.position.enqueued_time
)]
pub(crate) struct HubMismatch {
    /// The checkpoint's, or the one that the hub gave before a break.
    pub(crate) expected: Reference,
    /// The one in the hub.
    pub(crate) found: Reference,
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
    /// Nor will it, for all tries together.
    TimeIsUp,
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
    jumps: JumpCheck,
    steps: LiveSteps,
    reader: LiveEventReader,
    state: ReadState,
    /// The hub's first event in a read from the earliest one, until it is taken.
    first: Option<Reference>,
    /// What follows from the last message and has not been given: two items, or one and an error, at most.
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
        let mut state = ReadState::default();
        let mut kept = Kept::default();
        if let LiveStart::Event { event, side } = &start {
            kept.named = Some(event.clone());
            if let Side::After {
                merge_time: Some(time),
            } = side
            {
                state.start_at_merge_time(*time);
            }
        }
        Self {
            partition,
            place: start.place(),
            steps: LiveSteps::new(start),
            link: Link::Closed,
            tries: HubTries::new(access),
            trouble: None,
            kept,
            answer_time,
            messages: VecDeque::new(),
            held: None,
            jumps: JumpCheck::new(answer_time),
            reader: LiveEventReader::new(max_map_entries),
            state,
            first: None,
            ready: VecDeque::new(),
        }
    }

    /// Whoever takes the items ends the stream if it would go past this event without it. So the hub isn't asked about a jump over it. To be
    /// called before the event behind such a jump is looked at.
    pub(crate) fn remembers(&mut self, event: EventPosition) {
        self.steps.remembers(event);
    }

    /// The next item. It waits for as long as the hub has none. An error is the last thing that comes, and `None` follows.
    ///
    /// If the future is dropped, nothing is lost, and the next call goes on where it was.
    pub(crate) async fn next(&mut self) -> Option<Result<Item, LiveReadError>> {
        while self.ready.is_empty() && !self.is_over() {
            self.goes_on().await;
        }
        self.ready.pop_front()
    }

    /// Comes back once it is known what follows from the hub's first event, or the read has ended.
    pub(crate) async fn meets_the_first_event(&mut self) {
        while !self.steps.has_met_an_event() && !self.is_over() {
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

    /// Takes the first event of a read from the earliest one, whether it can be read or not. `None` if none has come, or the read has ended.
    pub(crate) fn take_first(&mut self) -> Option<Reference> {
        self.first.take()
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
        if let Some(message) = self.messages.pop_front() {
            if let Err(error) = self.look_at(message) {
                self.fails(error);
            }
            return;
        }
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
            Link::Open(open) => {
                let looks = self.steps.looks_for_its_place();
                let wait = if looks {
                    Some(self.answer_time)
                } else {
                    open.owes_repair.then_some(REPAIRED_AFTER)
                };
                self.jumps.forgets_the_answer();
                let came = tokio::select! {
                    biased;
                    came = open.receiver.receive(&mut self.messages) => Came::Messages(came),
                    () = ends(self.tries.end()) => Came::TimeIsUp,
                    () = ends(wait.map(|wait| (open.since, wait))) => Came::Nothing,
                };
                // The program may have been away as the repair fell due. Then that comes first, and what has come after it.
                let is_repaired = !looks && open.since.elapsed() >= REPAIRED_AFTER;
                let told = if is_repaired {
                    self.has_answered()
                } else {
                    Ok(())
                };
                match told {
                    Ok(()) => self.hears(&came, looks),
                    Err(error) => self.fails(error),
                }
            }
            Link::Over => {}
        }
    }

    /// Does what follows from a wait for an open receiver.
    fn hears(&mut self, came: &Came, looks_for_its_place: bool) {
        match came {
            Came::Messages(Ok(())) => {}
            Came::Messages(Err(ending)) => self.has_ended(*ending),
            Came::Nothing if looks_for_its_place => {
                self.has_failed(RetryFailure::NoAnswer, Trouble::NothingCame);
            }
            // It is repaired, and the strategy has heard so.
            Came::Nothing => {}
            Came::TimeIsUp => {
                self.trouble = Some(Trouble::NothingCame);
                self.runs_out_of_time();
            }
        }
    }

    /// Does the next thing to have a receiver: waits, or begins to open one.
    async fn tries_again(&mut self) {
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
        let place = (last.as_ref().or(unreadable.as_ref())).map_or(self.place, |event| {
            Place::AtNumber(event.position.sequence_number)
        });
        if last.is_some() || unreadable.is_some() {
            self.steps.is_opened_again(last, unreadable);
        }
        Ok(place)
    }

    fn is_open(&mut self, receiver: P::Receiver) {
        self.tries.memory().token_came();
        self.tries.memory().name_was_found();
        self.trouble = None;
        self.link = Link::Open(Open {
            receiver,
            since: Instant::now(),
            owes_repair: true,
        });
        if !self.steps.looks_for_its_place() {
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
        self.trouble = Some(trouble);
        self.tries.has_failed(why);
    }

    /// The time for all tries is over in the middle of one.
    fn runs_out_of_time(&mut self) {
        self.link = Link::Closed;
        self.tries.time_is_up();
    }

    /// An event has come that the program has not had or that ends the read, or the receiver has been open for long enough. The strategy hears of it before
    /// anything comes out for that. If it panics, nothing does.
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
                let gap = held.jump.gap(known);
                self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
                self.ready.push_back(Ok(held.item));
            }
            // Neither the item nor the event comes out before it.
            Err(NoRange::StrategyPanicked(panic)) => {
                self.fails(LiveReadError::StrategyPanicked(panic));
            }
            Err(why) => self.fails(LiveReadError::NotAsked {
                why,
                last_sequence_number: held.last_sequence_number,
            }),
        }
    }

    /// Whether it still holds a message of the program's data.
    #[cfg(test)]
    pub(crate) fn holds_messages(&self) -> bool {
        self.kept.last.is_some() || self.kept.unreadable.is_some() || !self.messages.is_empty()
    }

    /// As if there were none for the event with this number.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for(&mut self, sequence_number: i64) {
        self.state.no_memory_for = Some(sequence_number);
    }

    /// The read ends behind what is ready. The receiver closes now, and not only once the program has heard of it.
    fn fails(&mut self, error: LiveReadError) {
        self.link = Link::Over;
        let error = if matches!(error, LiveReadError::Message(LiveError::Memory(_))) {
            self.tries.is_given_up();
            error
        } else {
            // An answer of the hub's ends the try too. What the strategy panics with as it hears of that goes first.
            (self.tries.has_answered()).map_or_else(LiveReadError::StrategyPanicked, |()| error)
        };
        self.kept = Kept::default();
        // The program can keep a read that is over, and it needs none of this memory then.
        self.messages = VecDeque::new();
        self.reader = LiveEventReader::new(0);
        self.steps = LiveSteps::new(LiveStart::Earliest);
        self.state = ReadState::default();
        self.first = None;
        self.ready.push_back(Err(error));
    }

    /// A message can't be placed, or there is no memory for it. The gap item before that, if one is due, comes first.
    fn cannot_use(&mut self, error: LiveError) -> Result<(), LiveReadError> {
        if let LiveError::Event {
            sequence_number,
            enqueued_time,
            ..
        } = error
        {
            self.has_answered()?;
            let gap = self.steps.cannot_be_placed(sequence_number, enqueued_time);
            self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
        }
        Err(error.into())
    }

    /// Works out what follows from a message.
    fn look_at(&mut self, message: Message) -> Result<(), LiveReadError> {
        // Each event has memory of its own, since the program can keep it.
        let mut batch = EventBatch::new();
        let compares = self.steps.compares();
        let looks_for_its_place = self.steps.looks_for_its_place();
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
            Err(error) => return self.cannot_use(error),
        };
        let arrival = arrival_of(&reading, &batch)?;
        if !compares && !self.steps.has_met_an_event() {
            self.first = Some(Reference {
                position: arrival.position,
                offset: copied(arrival.offset)?,
            });
        } else {
            self.first = None;
        }
        let outcome = self.steps.comes(arrival);
        if outcome.then != Then::PassOver {
            self.has_answered()?;
        }
        self.ready.extend(outcome.gap.map(|gap| Ok(Item::Gap(gap))));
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
                if !looks_for_its_place {
                    self.kept.last = Some(message);
                    self.kept.named = None;
                } else if !self.steps.looks_for_its_place() {
                    self.tries.stands_still();
                }
                return Ok(());
            }
            Then::NotRising | Then::Mismatch(_) | Then::NotTheSame(_) => {
                return Err(why_it_ends(outcome.then, arrival));
            }
        };
        self.gives(item, outcome.jump, last_sequence_number);
        Ok(())
    }

    /// Behind a jump, the item has to wait.
    fn gives(&mut self, item: Item, jump: Option<Jump>, last_sequence_number: Option<i64>) {
        if let Some(jump) = jump {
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

fn copy_of(event: &Reference) -> Result<Reference, LiveError> {
    Ok(Reference {
        position: event.position,
        offset: copied(&event.offset)?,
    })
}

/// The error of an event that ends the read.
fn why_it_ends(then: Then, arrival: Arrival<'_>) -> LiveReadError {
    match then {
        Then::Mismatch(expected) => match copied(arrival.offset) {
            Ok(offset) => {
                let position = arrival.position;
                let found = Reference { position, offset };
                Box::new(HubMismatch { expected, found }).into()
            }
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
