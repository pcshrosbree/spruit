//! A hub in memory with one partition. It does what the table in `testdata/live/README.md` says, and the test tells it what happens.
//!
//! It needs no runtime and no clock. Whatever can happen has happened when a call of the test's comes back.

#[cfg(feature = "storage")]
pub(crate) mod questions;

use std::collections::{BTreeMap, VecDeque};
use std::future::poll_fn;
use std::num::NonZeroUsize;
use std::pin::pin;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::task::{Poll, Waker};

use tokio::task::consume_budget;

use crate::live::hub::{
    Condition, ConnectionNumber, Ending, EndingKind, HubPartition, HubReceiver, Message, Place,
    Room, Step,
};
use crate::live::reader::{LiveError, event_of, position_of};

/// How many messages a call gets, if several are there.
#[derive(Debug, Clone, Copy)]
pub(crate) enum HandsOver {
    One,
    All,
}

/// The hub. A clone is the same hub.
#[derive(Debug, Clone)]
pub(crate) struct StandIn(Arc<Mutex<World>>);

#[derive(Debug)]
struct World {
    hands_over: HandsOver,
    room: Room,
    held: BTreeMap<i64, Vec<u8>>,
    /// The last number that the hub has given to an event. -1 if there never was one.
    last_given: i64,
    /// No receiver gets an event above this number, although the hub holds it. `None` if all get everything.
    brings: Option<i64>,
    /// A receiver for a time begins so many numbers too early.
    early: i64,
    /// Or with this one.
    early_with: Option<i64>,
    /// The offset of each event that the hub has had, as far as the test has named it.
    offsets: Vec<(i64, String)>,
    answers_openings: bool,
    /// Of all who wait for an answer to an opening.
    openings_wait: Vec<Waker>,
    /// So many openings have begun.
    openings: u64,
    /// Where each of them was to begin.
    places: Vec<Place>,
    /// How the next openings fail, one each.
    fails: VecDeque<(EndingKind, Step, Option<Condition>)>,
    openings_under_way: usize,
    /// So many messages have gone out to all receivers together.
    sent: usize,
    /// So often a receiver has given messages.
    deliveries: usize,
    /// The open receivers, by the numbers of their connections.
    links: BTreeMap<u64, Link>,
    #[cfg(feature = "storage")]
    questions: questions::Questions,
}

/// The way from the hub to one receiver.
#[derive(Debug)]
struct Link {
    /// The hub goes on with the first event that has this number or a greater one.
    next: i64,
    /// So many messages the hub may still send.
    allowed: usize,
    waiting: VecDeque<Message>,
    is_silent: bool,
    ending: Option<Ending>,
    receiver_waits: Option<Waker>,
}

/// A receiver of the stand-in's.
#[derive(Debug)]
pub(crate) struct StandInReceiver {
    hub: StandIn,
    connection: u64,
}

/// Counts an opening for as long as it is under way.
struct UnderWay(StandIn);

/// For the tests of a read.
#[cfg(feature = "storage")]
impl StandIn {
    /// The next openings fail so, one each.
    pub(crate) fn fails_openings(
        &self,
        fails: impl IntoIterator<Item = (EndingKind, Step, Option<Condition>)>,
    ) {
        self.world().fails.extend(fails);
    }

    /// In place of the event with this number, the hub holds this message from now on. No sound hub does that.
    pub(crate) fn holds_another(&self, number: i64, message: Vec<u8>) {
        self.world().held.insert(number, message).unwrap();
    }

    /// The hub gives this message after all, also to receivers that are past its number. That is a late answer, or another history.
    pub(crate) fn finds_again(&self, number: i64, message: Vec<u8>) {
        let mut world = self.world();
        world.held.insert(number, message);
        for link in world.links.values_mut() {
            link.next = link.next.min(number);
        }
        world.sends();
    }

    /// It loses this event alone, and keeps older ones. An answer would still name it if it were the newest one.
    pub(crate) fn loses(&self, number: i64) {
        let mut world = self.world();
        assert!(
            number < world.last_given,
            "the newest event can't be lost alone"
        );
        world.held.remove(&number).unwrap();
    }

    /// From now on, receivers get only the events up to this number, or all of them.
    pub(crate) fn brings(&self, up_to: Option<i64>) {
        self.world().brings = up_to;
    }

    /// From now on, a receiver for a time begins so many numbers in front of the first event behind that time.
    pub(crate) fn begins_early(&self, by: i64) {
        self.world().early = by;
    }

    /// The same, by the number of the event that comes first. Once the clock has gone back, it can be greater than that of the first event behind that time. `None`: it goes by [`Self::begins_early`].
    pub(crate) fn begins_early_with(&self, number: Option<i64>) {
        self.world().early_with = number;
    }

    /// It was made again under its name, and never had an event.
    pub(crate) fn begins_anew(&self) {
        let mut world = self.world();
        world.held.clear();
        world.last_given = -1;
    }

    /// The hub has had this event, and holds it no longer.
    pub(crate) fn has_had(&self, number: i64, message: &[u8]) {
        self.world().has_given(number, message);
    }

    /// This event had this offset, also if the hub no longer holds it.
    pub(crate) fn had_offset(&self, number: i64, offset: &str) {
        self.world().offsets.push((number, offset.to_owned()));
    }

    /// The last number that the hub has given to an event, as its answers have it.
    pub(crate) fn last_given(&self) -> i64 {
        self.world().last_given
    }

    /// Where each receiver was to begin.
    pub(crate) fn places(&self) -> Vec<Place> {
        self.world().places.clone()
    }
}

impl StandIn {
    /// A hub that never had an event. There is room for so many messages, whatever their size.
    pub(crate) fn new(hands_over: HandsOver, messages: usize) -> Self {
        Self(Arc::new(Mutex::new(World {
            hands_over,
            room: Room {
                messages: NonZeroUsize::new(messages).unwrap(),
                bytes: usize::MAX,
            },
            held: BTreeMap::new(),
            last_given: -1,
            brings: None,
            early: 0,
            early_with: None,
            offsets: Vec::new(),
            answers_openings: true,
            openings_wait: Vec::new(),
            openings: 0,
            places: Vec::new(),
            fails: VecDeque::new(),
            openings_under_way: 0,
            sent: 0,
            deliveries: 0,
            links: BTreeMap::new(),
            #[cfg(feature = "storage")]
            questions: questions::Questions::default(),
        })))
    }

    /// The hub gets an event with this number and this message.
    pub(crate) fn gets(&self, number: i64, message: Vec<u8>) {
        let mut world = self.world();
        assert!(number > world.last_given, "the hub gives rising numbers");
        world.has_given(number, &message);
        world.held.insert(number, message);
        world.sends();
    }

    /// The hub has given this number to an event, and holds it no longer.
    pub(crate) fn has_given(&self, number: i64) {
        let mut world = self.world();
        world.last_given = world.last_given.max(number);
    }

    /// The hub removes its events up to this number.
    pub(crate) fn removes_up_to(&self, number: i64) {
        self.world().held.retain(|&held, _| held > number);
    }

    /// Nothing gets through any more on the connections that are open now.
    pub(crate) fn falls_silent(&self) {
        for link in self.world().links.values_mut() {
            link.is_silent = true;
        }
    }

    /// What the silence has held up comes through.
    pub(crate) fn goes_on(&self) {
        let mut world = self.world();
        for link in world.links.values_mut() {
            link.is_silent = false;
        }
        world.sends();
    }

    /// Every open receiver ends with this. What a silence has held up is lost.
    pub(crate) fn ends(&self, kind: EndingKind, condition: Option<Condition>) {
        for (&connection, link) in &mut self.world().links {
            link.ends(Ending {
                kind,
                step: Step::Receiving,
                condition,
                connection: Some(ConnectionNumber(connection)),
            });
        }
    }

    /// From now on, no opening gets an answer.
    pub(crate) fn answers_no_opening(&self) {
        self.world().answers_openings = false;
    }

    /// From now on, every opening gets its answer, also one that waits.
    pub(crate) fn answers_openings(&self) {
        let mut world = self.world();
        world.answers_openings = true;
        for waker in std::mem::take(&mut world.openings_wait) {
            waker.wake();
        }
    }

    pub(crate) fn openings(&self) -> u64 {
        self.world().openings
    }

    /// So many receivers are open, or about to be.
    pub(crate) fn still_open(&self) -> usize {
        let world = self.world();
        world.links.len() + world.openings_under_way
    }

    pub(crate) fn sent(&self) -> usize {
        self.world().sent
    }

    #[cfg(feature = "storage")]
    pub(crate) fn deliveries(&self) -> usize {
        self.world().deliveries
    }

    fn world(&self) -> MutexGuard<'_, World> {
        // A test that fails while it is held still drops its receivers, and its own message has to be the one that is seen.
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

impl World {
    fn has_given(&mut self, number: i64, message: &[u8]) {
        self.last_given = number;
        if let Ok(event) = event_of(message) {
            self.offsets.push((number, event.offset));
        }
        #[cfg(feature = "storage")]
        self.questions.newest_is(message);
        #[cfg(not(feature = "storage"))]
        let _ = message;
    }

    /// Sends all that may go out.
    fn sends(&mut self) {
        for (&connection, link) in &mut self.links {
            while link.allowed > 0 && !link.is_silent && link.ending.is_none() {
                let Some((&number, bytes)) = self.held.range(link.next..).next() else {
                    break;
                };
                if self.brings.is_some_and(|most| number > most) {
                    break;
                }
                link.next = number + 1;
                link.allowed -= 1;
                self.sent += 1;
                match Message::of(bytes.clone()) {
                    Ok(message) => {
                        link.waiting.push_back(message);
                        link.wakes();
                    }
                    Err(kind) => link.ends(Ending {
                        kind,
                        step: Step::Receiving,
                        condition: None,
                        connection: Some(ConnectionNumber(connection)),
                    }),
                }
            }
        }
    }

    /// The first number that a receiver at this place gets, by the table in `testdata/live/README.md`.
    fn begins_at(&self, place: &Place) -> Option<i64> {
        match *place {
            Place::Beginning => Some(0),
            Place::AtNumber(number) => {
                assert!(number >= 0, "the table does not have this place");
                (number <= self.last_given).then_some(number)
            }
            Place::AtOffset(ref offset) => {
                let had = || self.offsets.iter().filter(|(_, had)| had == offset.text());
                // The first one that it still holds goes before one that it has removed.
                let held = had().find(|(number, _)| self.held.contains_key(number));
                let its = held.or_else(|| had().next());
                Some(its.expect("the table does not have this place").0)
            }
            Place::BehindTime(time) => {
                let time_of = |message: &[u8]| match position_of(message) {
                    Ok(position) => Some(position.enqueued_time),
                    Err(LiveError::Event { enqueued_time, .. }) => enqueued_time,
                    Err(LiveError::Memory(_)) => None,
                };
                // Nobody but the hub knows it if the message can't say it. Then the reader has to see that message.
                let is_later = |message: &[u8]| time_of(message).is_none_or(|its| its > time);
                let mut held = self.held.iter();
                let first = held.find_map(|(&number, message)| is_later(message).then_some(number));
                let first = first.unwrap_or(self.last_given.saturating_add(1));
                let early = first.saturating_sub(self.early);
                Some(self.early_with.unwrap_or(early))
            }
        }
    }
}

impl Link {
    fn ends(&mut self, ending: Ending) {
        self.ending.get_or_insert(ending);
        self.wakes();
    }

    fn wakes(&mut self) {
        if let Some(waker) = self.receiver_waits.take() {
            waker.wake();
        }
    }
}

impl HubPartition for StandIn {
    type Receiver = StandInReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<Self::Receiver, Ending>> + Send + 'static {
        let hub = self.clone();
        async move {
            let connection = {
                let mut world = hub.world();
                world.openings += 1;
                world.openings_under_way += 1;
                world.places.push(place.clone());
                world.openings
            };
            let _under_way = UnderWay(hub.clone());
            poll_fn(|context| {
                let mut world = hub.world();
                if !world.answers_openings {
                    world.openings_wait.push(context.waker().clone());
                    return Poll::Pending;
                }
                if let Some((kind, step, condition)) = world.fails.pop_front() {
                    let has_connected = matches!(step, Step::OpeningTheReceiver);
                    return Poll::Ready(Err(Ending {
                        kind,
                        step,
                        condition,
                        connection: has_connected.then_some(ConnectionNumber(connection)),
                    }));
                }
                let Some(next) = world.begins_at(&place) else {
                    return Poll::Ready(Err(Ending {
                        kind: EndingKind::PlaceRefused,
                        step: Step::OpeningTheReceiver,
                        condition: Some(Condition::ArgumentError),
                        connection: Some(ConnectionNumber(connection)),
                    }));
                };
                let link = Link {
                    next,
                    allowed: 0,
                    waiting: VecDeque::new(),
                    is_silent: false,
                    ending: None,
                    receiver_waits: None,
                };
                world.links.insert(connection, link);
                Poll::Ready(Ok(StandInReceiver {
                    hub: hub.clone(),
                    connection,
                }))
            })
            .await
        }
    }
}

impl HubReceiver for StandInReceiver {
    async fn receive(&mut self, into: &mut VecDeque<Message>) -> Result<(), Ending> {
        poll_fn(|context| {
            let mut world = self.hub.world();
            let most = world.room.most_messages();
            let hands_over = world.hands_over;
            let link = world.links.get_mut(&self.connection).unwrap();
            link.allowed = most - link.waiting.len();
            world.sends();
            let link = world.links.get_mut(&self.connection).unwrap();
            let count = match hands_over {
                HandsOver::One => link.waiting.len().min(1),
                HandsOver::All => link.waiting.len(),
            };
            if count > 0 {
                into.extend(link.waiting.drain(..count));
                world.deliveries += 1;
                // Whatever is polled can use up a step of the task's turn. This is the worst moment for it.
                let _has_a_step_left = pin!(consume_budget()).poll(context).is_ready();
                return Poll::Ready(Ok(()));
            }
            if let Some(ending) = link.ending {
                return Poll::Ready(Err(ending));
            }
            link.receiver_waits = Some(context.waker().clone());
            Poll::Pending
        })
        .await
    }
}

impl Drop for StandInReceiver {
    fn drop(&mut self) {
        self.hub.world().links.remove(&self.connection);
    }
}

impl Drop for UnderWay {
    fn drop(&mut self) {
        self.0.world().openings_under_way -= 1;
    }
}
