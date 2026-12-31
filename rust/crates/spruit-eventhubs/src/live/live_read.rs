//! Reads one partition from its hub, from a start to the first failure.
//!
//! It opens one receiver and never a second one: whatever ends that ends the read. It asks the hub for messages only when the program asks
//! for the next item and nothing that has come is left. At a jump in the numbers, it asks the hub how far the partition goes before it goes on.

use std::collections::VecDeque;
use std::fmt;
use std::pin::Pin;
use std::time::Duration;

use tokio::time::error::Elapsed;
use tokio::time::timeout;

use super::hub::{Ending, HubPartition, HubReceiver, Message, Place};
use super::hub_question::{HubQuestion, NoRange};
use super::hub_receiver::{LONGEST_FETCH, LONGEST_TRY};
use super::jump_check::JumpCheck;
use super::reader::{LiveError, LiveEventReader, LiveFault, LiveReading, number_of};
use super::steps::{Arrival, Jump, LiveStart, LiveSteps, Then};
use crate::capture::batch::BatchError;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::position::EventPosition;
use crate::partition::Item;
use crate::partition::resume::{Reference, Side};

/// So long one opening may take: the fetch of a token, and then the try (decision 0110, points 2, 4 and 18). The receiver keeps both limits itself. This is
/// for one that doesn't.
const LONGEST_OPENING: Duration = LONGEST_FETCH.saturating_add(LONGEST_TRY);

/// Why a read of the hub gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum LiveReadError {
    /// Not even an ending came in the time for it.
    #[error("no receiver opened in the time for it")]
    OpeningTookTooLong,
    /// Also if its try took too long. Then the ending says how far it had got.
    #[error("no receiver opened: {0}")]
    NotOpened(Ending),
    /// The receiver was open.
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
    /// The hub holds another event under the number of the checkpoint's event (ITEM-18, "A mismatch").
    #[error(transparent)]
    PositionMismatch(#[from] Box<HubMismatch>),
}

fn behind(number: Option<i64>) -> String {
    number.map_or_else(String::new, |number| {
        format!(" behind the event with the sequence number {number}")
    })
}

/// Two different events under one number. The words leave the offsets out: the hub's can be any text.
#[derive(Debug, thiserror::Error)]
#[error(
    "the hub holds another event under the sequence number {} than the checkpoint: it was enqueued at {}, and the checkpoint's at {}",
    .found.position.sequence_number, .found.position.enqueued_time, .expected.position.enqueued_time
)]
pub(crate) struct HubMismatch {
    /// The checkpoint's.
    pub(crate) expected: Reference,
    /// The one in the hub.
    pub(crate) found: Reference,
}

type Opening<R> = Pin<Box<dyn Future<Output = Result<Result<R, Ending>, Elapsed>> + Send>>;

/// The way to the hub.
enum Link<R> {
    NotOpened,
    /// It is kept while the program waits for nothing, and its time runs on. So a program that gives up each wait after a few seconds gets in
    /// all the same, or hears that the opening took too long. An answer that has come counts, also if the program looks only later.
    Opening(Opening<R>),
    Open(R),
    /// The read has ended.
    Over,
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
    place: Place,
    link: Link<P::Receiver>,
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
    /// `answer_time` for a useful answer.
    pub(crate) fn new(
        partition: P,
        start: LiveStart,
        max_map_entries: u64,
        answer_time: Duration,
    ) -> Self {
        let mut state = ReadState::default();
        if let LiveStart::Event {
            side: Side::After {
                merge_time: Some(time),
            },
            ..
        } = &start
        {
            state.start_at_merge_time(*time);
        }
        Self {
            partition,
            place: start.place(),
            steps: LiveSteps::new(start),
            link: Link::NotOpened,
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

    /// Comes back once the receiver is open, or the read has ended.
    pub(crate) async fn opens(&mut self) {
        while matches!(self.link, Link::NotOpened | Link::Opening(_)) {
            self.goes_on().await;
        }
    }

    /// Comes back once it is known what follows from the hub's first event, or the read has ended.
    pub(crate) async fn meets_the_first_event(&mut self) {
        while !self.steps.has_met_an_event() && !self.is_over() {
            self.goes_on().await;
        }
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
            if let Err(error) = self.look_at(&message) {
                self.fails(error);
            }
            return;
        }
        match &mut self.link {
            Link::NotOpened => {
                let opening = self.partition.open(self.place);
                self.link = Link::Opening(Box::pin(timeout(LONGEST_OPENING, opening)));
            }
            Link::Opening(opening) => match opening.as_mut().await {
                Ok(Ok(receiver)) => self.link = Link::Open(receiver),
                Ok(Err(ending)) => self.fails(LiveReadError::NotOpened(ending)),
                Err(_) => self.fails(LiveReadError::OpeningTookTooLong),
            },
            Link::Open(receiver) => {
                self.jumps.forgets_the_answer();
                if let Err(ending) = receiver.receive(&mut self.messages).await {
                    let last_sequence_number = self.state.last_sequence_number();
                    self.fails(LiveReadError::Ended {
                        ending,
                        last_sequence_number,
                    });
                }
            }
            Link::Over => {}
        }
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
            Err(why) => self.fails(LiveReadError::NotAsked {
                why,
                last_sequence_number: held.last_sequence_number,
            }),
        }
    }

    /// As if there were none for the event with this number.
    #[cfg(test)]
    pub(crate) fn has_no_memory_for(&mut self, sequence_number: i64) {
        self.state.no_memory_for = Some(sequence_number);
    }

    /// The read ends behind what is ready. The receiver closes now, and not only once the program has heard of it.
    fn fails(&mut self, error: LiveReadError) {
        self.link = Link::Over;
        // The program can keep a read that is over, and it needs none of this memory then.
        self.messages = VecDeque::new();
        self.reader = LiveEventReader::new(0);
        self.steps = LiveSteps::new(LiveStart::Earliest);
        self.state = ReadState::default();
        self.first = None;
        self.ready.push_back(Err(error));
    }

    /// Works out what follows from a message.
    fn look_at(&mut self, message: &Message) -> Result<(), LiveReadError> {
        // Each event has memory of its own, since the program can keep it.
        let mut batch = EventBatch::new();
        let compares = self.steps.compares();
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
            Err(error) => {
                if let LiveError::Event {
                    sequence_number,
                    enqueued_time,
                    ..
                } = error
                {
                    let gap = self.steps.cannot_be_placed(sequence_number, enqueued_time);
                    self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
                }
                return Err(error.into());
            }
        };
        let arrival = arrival_of(&reading, &batch)?;
        if !compares && !self.steps.has_met_an_event() {
            self.first = Some(Reference {
                position: arrival.position,
                offset: copied(arrival.offset)?,
            });
        }
        let outcome = self.steps.comes(arrival);
        self.ready.extend(outcome.gap.map(|gap| Ok(Item::Gap(gap))));
        let item = match outcome.then {
            Then::Give => {
                if compares {
                    self.reader
                        .read(message.bytes(), &mut self.state, &mut batch)?;
                }
                Item::Events(batch)
            }
            Then::GiveInstead(gap) => Item::Gap(gap),
            Then::PassOver => return Ok(()),
            Then::NotRising => {
                return Err(not_placed(
                    LiveFault::SequenceNumberNotRising,
                    Some(arrival.position),
                ));
            }
            Then::Mismatch(expected) => {
                let found = Reference {
                    position: arrival.position,
                    offset: copied(arrival.offset)?,
                };
                return Err(Box::new(HubMismatch { expected, found }).into());
            }
        };
        if let Some(jump) = outcome.jump {
            self.held = Some(Held {
                jump,
                item,
                last_sequence_number,
            });
        } else {
            self.ready.push_back(Ok(item));
        }
        Ok(())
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

/// A copy of an offset, which can be nearly as long as a message.
fn copied(offset: &str) -> Result<String, LiveError> {
    let mut copy = String::new();
    copy.try_reserve_exact(offset.len())
        .map_err(|_| BatchError::Allocation(offset.len()))?;
    copy.push_str(offset);
    Ok(copy)
}
