//! What every receiver of a hub promises. Both the stand-in and the real one have to keep it.
//!
//! A test polls each future itself, and sees whether it was woken.

#[cfg(feature = "storage")]
use crate::live::hub_receiver::RealPartition;
use std::collections::{HashSet, VecDeque};
use std::num::NonZeroUsize;
use std::pin::{Pin, pin};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::task::{Context, Poll, Wake, Waker};

#[cfg(feature = "storage")]
use super::speaking_hub::{SpeakingHub, good_tokens, settles};
use super::stand_in::{HandsOver, StandIn, StandInReceiver};
use crate::live::hub::NotAsAsked;
use crate::live::hub::{
    Condition, ConnectionNumber, Ending, EndingKind, HubPartition, HubReceiver,
    MOST_BYTES_OF_A_MESSAGE, Message, Place, Room, Step,
};

/// Room for so many messages, where a test isn't about the room.
const ENOUGH: usize = 100;

/// Whether whoever waits was woken since the last look.
#[derive(Debug, Default)]
struct Woken(AtomicBool);

impl Wake for Woken {
    fn wake(self: Arc<Self>) {
        self.0.store(true, Ordering::Relaxed);
    }
}

impl Woken {
    fn was(&self) -> bool {
        self.0.swap(false, Ordering::Relaxed)
    }

    fn polls<F: Future>(self: &Arc<Self>, future: Pin<&mut F>) -> Poll<F::Output> {
        let waker = Waker::from(Arc::clone(self));
        future.poll(&mut Context::from_waker(&waker))
    }
}

/// The outcome of a future that has nothing to wait for.
fn now<F: Future>(future: F) -> F::Output {
    match Arc::new(Woken::default()).polls(pin!(future)) {
        Poll::Ready(outcome) => outcome,
        Poll::Pending => panic!("it waits"),
    }
}

/// A hub, and one kind of receiver on it.
trait Stage: Sized {
    type Partition: HubPartition;

    const WAYS: &[HandsOver];

    /// There is room for so many messages in each receiver.
    fn new(hands_over: HandsOver, room: usize) -> Self;

    fn stand_in(&self) -> &StandIn;

    fn partition(&self) -> &Self::Partition;

    /// Lets everything happen that can happen without a clock.
    fn comes_to_rest(&self);

    fn is_inside<T>(&self, call: impl FnOnce() -> T) -> T;

    /// Does something to the hub, or asks it something. All that was under way has happened before, and what follows has happened as this comes back.
    fn hub<T>(&self, call: impl FnOnce(&StandIn) -> T) -> T {
        self.comes_to_rest();
        let outcome = call(self.stand_in());
        self.comes_to_rest();
        outcome
    }

    fn opens(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<Receiver<Self>, Ending>> + Send + 'static {
        self.partition().open(place)
    }

    /// Whether it still waits once everything has happened.
    fn polls<F: Future>(&self, woken: &Arc<Woken>, mut future: Pin<&mut F>) -> Poll<F::Output> {
        loop {
            let polled = self.is_inside(|| woken.polls(future.as_mut()));
            if polled.is_ready() {
                return polled;
            }
            self.comes_to_rest();
            if !woken.was() {
                return Poll::Pending;
            }
        }
    }

    fn now<F: Future>(&self, future: F) -> F::Output {
        match self.polls(&Arc::default(), pin!(future)) {
            Poll::Ready(outcome) => outcome,
            Poll::Pending => panic!("it waits"),
        }
    }
}

type Receiver<S> = <<S as Stage>::Partition as HubPartition>::Receiver;

impl Stage for StandIn {
    type Partition = Self;

    const WAYS: &[HandsOver] = &[HandsOver::One, HandsOver::All];

    fn new(hands_over: HandsOver, room: usize) -> Self {
        Self::new(hands_over, room)
    }

    fn stand_in(&self) -> &StandIn {
        self
    }

    fn partition(&self) -> &Self {
        self
    }

    fn comes_to_rest(&self) {}

    fn is_inside<T>(&self, call: impl FnOnce() -> T) -> T {
        call()
    }
}

/// The real receiver, and a hub that speaks AMQP over bytes in memory. What the test drops, it drops outside the runtime.
#[cfg(feature = "storage")]
struct Speaking {
    hub: SpeakingHub,
    partition: RealPartition<SpeakingHub>,
    runtime: tokio::runtime::Runtime,
}

#[cfg(feature = "storage")]
impl Stage for Speaking {
    type Partition = RealPartition<SpeakingHub>;

    const WAYS: &[HandsOver] = &[HandsOver::All];

    fn new(_: HandsOver, room: usize) -> Self {
        // The hub sends one after the other, as far as it may.
        let hub = SpeakingHub::new(StandIn::new(HandsOver::One, 1));
        let room = Room {
            messages: NonZeroUsize::new(room).unwrap(),
            bytes: usize::MAX,
        };
        Self {
            partition: hub.partition(good_tokens(), room),
            hub,
            runtime: tokio::runtime::Builder::new_current_thread()
                .enable_time()
                .start_paused(true)
                .build()
                .unwrap(),
        }
    }

    fn stand_in(&self) -> &StandIn {
        &self.hub.stand_in
    }

    fn partition(&self) -> &Self::Partition {
        &self.partition
    }

    fn comes_to_rest(&self) {
        self.runtime.block_on(settles());
    }

    fn is_inside<T>(&self, call: impl FnOnce() -> T) -> T {
        let _guard = self.runtime.enter();
        call()
    }
}

macro_rules! promises {
    ($($name:ident,)*) => {
        mod the_stand_in {
            $(#[test] fn $name() { super::$name::<super::StandIn>(); })*
        }

        #[cfg(feature = "storage")]
        mod the_real_receiver {
            $(#[test] fn $name() { super::$name::<super::Speaking>(); })*
        }
    };
}

promises! {
    an_open_receiver_that_nobody_asks_brings_nothing,
    messages_come_in_order_and_once,
    messages_go_behind_those_that_are_there,
    a_call_waits_while_nothing_comes,
    a_dropped_wait_loses_nothing,
    a_message_at_the_moment_of_the_drop_comes_once,
    messages_go_before_the_ending,
    an_ending_reaches_the_caller,
    the_ending_stays,
    a_silence_loses_nothing,
    nothing_comes_from_behind_a_hole,
    a_caller_that_does_not_take_holds_the_hub_back,
    a_refused_place_is_an_ending,
    a_receiver_begins_at_its_place,
    what_is_dropped_leaves_nothing_open,
    no_message_beyond_the_limit_comes_out,
}

fn opened<S: Stage>(stage: &S) -> Receiver<S> {
    stage.now(stage.opens(Place::Beginning)).unwrap()
}

/// The hub gets the events with these numbers. Each message is its number, as one byte.
fn gets(stage: &impl Stage, numbers: impl IntoIterator<Item = u8>) {
    for number in numbers {
        stage.hub(|hub| hub.gets(number.into(), vec![number]));
    }
}

fn numbers_of(messages: &VecDeque<Message>) -> Vec<u8> {
    messages.iter().map(|message| message.bytes()[0]).collect()
}

/// One call. `None` if it waits, and then it is dropped.
fn call<S: Stage>(stage: &S, receiver: &mut Receiver<S>) -> Option<Result<Vec<u8>, Ending>> {
    let mut messages = VecDeque::new();
    let outcome = stage.polls(&Arc::default(), pin!(receiver.receive(&mut messages)));
    let numbers = numbers_of(&messages);
    match outcome {
        Poll::Ready(Ok(())) => {
            assert!(!numbers.is_empty(), "a delivery has at least one message");
            Some(Ok(numbers))
        }
        Poll::Ready(Err(ending)) => {
            assert!(numbers.is_empty(), "messages came with an ending");
            Some(Err(ending))
        }
        Poll::Pending => {
            assert!(numbers.is_empty(), "messages came, and the call waits");
            None
        }
    }
}

/// All that comes until a call waits, or until the ending.
fn all<S: Stage>(stage: &S, receiver: &mut Receiver<S>) -> (Vec<u8>, Option<Ending>) {
    let mut numbers = Vec::new();
    loop {
        match call(stage, receiver) {
            Some(Ok(more)) => numbers.extend(more),
            Some(Err(ending)) => return (numbers, Some(ending)),
            None => return (numbers, None),
        }
    }
}

fn breaks(stage: &impl Stage) {
    stage.hub(|hub| hub.ends(EndingKind::ConnectionFailed, None));
}

/// The ending of the first connection, if it broke.
const BROKEN: Ending = Ending {
    kind: EndingKind::ConnectionFailed,
    step: Step::Receiving,
    condition: None,
    connection: Some(ConnectionNumber(1)),
};

fn an_open_receiver_that_nobody_asks_brings_nothing<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    gets(&stage, 0..3);
    let mut receiver = opened(&stage);
    gets(&stage, 3..5);
    assert_eq!(stage.hub(|hub| hub.sent()), 0);
    assert_eq!(all(&stage, &mut receiver), (vec![0, 1, 2, 3, 4], None));
}

fn messages_come_in_order_and_once<S: Stage>() {
    for &hands_over in S::WAYS {
        let stage = S::new(hands_over, 2);
        gets(&stage, [0, 1, 4]);
        let mut receiver = opened(&stage);
        let first = match hands_over {
            HandsOver::One => vec![0],
            HandsOver::All => vec![0, 1],
        };
        let rest = [0, 1, 4][first.len()..].to_vec();
        assert_eq!(call(&stage, &mut receiver), Some(Ok(first)));
        assert_eq!(all(&stage, &mut receiver), (rest, None));
        gets(&stage, [5, 9]);
        assert_eq!(all(&stage, &mut receiver), (vec![5, 9], None));
    }
}

fn messages_go_behind_those_that_are_there<S: Stage>() {
    // What is there already takes no room.
    let stage = S::new(HandsOver::All, 2);
    gets(&stage, [1, 2]);
    let mut messages = VecDeque::from([Message::of(vec![0]).unwrap()]);
    stage.now(opened(&stage).receive(&mut messages)).unwrap();
    assert_eq!(numbers_of(&messages), [0, 1, 2]);
}

fn a_call_waits_while_nothing_comes<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&stage);
    let mut messages = VecDeque::new();
    let woken = Arc::new(Woken::default());
    {
        let mut call = pin!(receiver.receive(&mut messages));
        assert!(stage.polls(&woken, call.as_mut()).is_pending());
        assert!(!woken.was());
        gets(&stage, [0]);
        assert!(woken.was());
        assert_eq!(stage.polls(&woken, call), Poll::Ready(Ok(())));
    }
    assert_eq!(numbers_of(&messages), [0]);
}

fn a_dropped_wait_loses_nothing<S: Stage>() {
    for &hands_over in S::WAYS {
        let stage = S::new(hands_over, ENOUGH);
        let mut receiver = opened(&stage);
        assert_eq!(call(&stage, &mut receiver), None);
        gets(&stage, [0, 1]);
        assert_eq!(all(&stage, &mut receiver), (vec![0, 1], None));
    }
}

fn a_message_at_the_moment_of_the_drop_comes_once<S: Stage>() {
    for &hands_over in S::WAYS {
        let stage = S::new(hands_over, ENOUGH);
        let mut receiver = opened(&stage);
        let mut messages = VecDeque::from([Message::of(vec![9]).unwrap()]);
        let woken = Arc::new(Woken::default());
        {
            let mut call = pin!(receiver.receive(&mut messages));
            assert!(stage.polls(&woken, call.as_mut()).is_pending());
            gets(&stage, [0, 1]);
            // The message is there and its reader has been woken, but the reader never looks.
            assert!(woken.was());
        }
        assert_eq!(numbers_of(&messages), [9]);
        assert_eq!(all(&stage, &mut receiver), (vec![0, 1], None));
    }
}

fn messages_go_before_the_ending<S: Stage>() {
    for &hands_over in S::WAYS {
        let stage = S::new(hands_over, ENOUGH);
        let mut receiver = opened(&stage);
        assert_eq!(call(&stage, &mut receiver), None);
        gets(&stage, 0..3);
        breaks(&stage);
        assert_eq!(all(&stage, &mut receiver), (vec![0, 1, 2], Some(BROKEN)));
    }
}

fn an_ending_reaches_the_caller<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    let mut waiting = opened(&stage);
    let mut messages = VecDeque::new();
    let woken = Arc::new(Woken::default());
    let mut open_call = pin!(waiting.receive(&mut messages));
    assert!(stage.polls(&woken, open_call.as_mut()).is_pending());
    let mut idle = opened(&stage);
    stage.hub(|hub| hub.ends(EndingKind::TakenOver, Some(Condition::LinkStolen)));
    assert!(woken.was());
    let ending = |connection| Ending {
        kind: EndingKind::TakenOver,
        step: Step::Receiving,
        condition: Some(Condition::LinkStolen),
        connection: Some(ConnectionNumber(connection)),
    };
    assert_eq!(stage.polls(&woken, open_call), Poll::Ready(Err(ending(1))));
    assert_eq!(call(&stage, &mut idle), Some(Err(ending(2))));
}

fn the_ending_stays<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&stage);
    breaks(&stage);
    assert_eq!(call(&stage, &mut receiver), Some(Err(BROKEN)));
    gets(&stage, [0]);
    stage.hub(|hub| hub.ends(EndingKind::Other, Some(Condition::Unknown)));
    assert_eq!(call(&stage, &mut receiver), Some(Err(BROKEN)));
}

fn a_silence_loses_nothing<S: Stage>() {
    for &hands_over in S::WAYS {
        let stage = S::new(hands_over, ENOUGH);
        let mut receiver = opened(&stage);
        gets(&stage, [0]);
        assert_eq!(all(&stage, &mut receiver), (vec![0], None));
        stage.hub(|hub| hub.falls_silent());
        gets(&stage, [1, 2]);
        assert_eq!(call(&stage, &mut receiver), None);
        let woken = Arc::new(Woken::default());
        let mut messages = VecDeque::new();
        {
            let mut call = pin!(receiver.receive(&mut messages));
            assert!(stage.polls(&woken, call.as_mut()).is_pending());
            stage.hub(|hub| hub.goes_on());
            assert!(woken.was());
            assert_eq!(stage.polls(&woken, call), Poll::Ready(Ok(())));
        }
        gets(&stage, [3]);
        let mut numbers = numbers_of(&messages);
        assert_eq!(numbers[0], 1);
        numbers.extend(all(&stage, &mut receiver).0);
        assert_eq!(numbers, [1, 2, 3]);
    }
}

fn nothing_comes_from_behind_a_hole<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&stage);
    assert_eq!(call(&stage, &mut receiver), None);
    gets(&stage, [0]);
    stage.hub(|hub| hub.falls_silent());
    gets(&stage, [1]);
    breaks(&stage);
    stage.hub(|hub| hub.goes_on());
    gets(&stage, [2]);
    assert_eq!(all(&stage, &mut receiver), (vec![0], Some(BROKEN)));
}

fn a_caller_that_does_not_take_holds_the_hub_back<S: Stage>() {
    for &hands_over in S::WAYS {
        for room in 1..5 {
            let stage = S::new(hands_over, room);
            gets(&stage, 0..10);
            let mut receiver = opened(&stage);
            let mut taken = 0;
            while let Some(delivery) = call(&stage, &mut receiver) {
                taken += delivery.unwrap().len();
                let waiting = stage.hub(|hub| hub.sent()) - taken;
                assert!(waiting <= room, "{waiting} wait");
            }
            assert_eq!(taken, 10);
            // The last call has let the hub send as many as there is room for, and no more.
            gets(&stage, 10..20);
            assert_eq!(stage.hub(|hub| hub.sent()) - taken, room);
        }
    }
}

fn a_refused_place_is_an_ending<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    gets(&stage, 0..3);
    let refused = stage.now(stage.opens(Place::AtNumber(3))).err().unwrap();
    let expected = Ending {
        kind: EndingKind::PlaceRefused,
        step: Step::OpeningTheReceiver,
        condition: Some(Condition::ArgumentError),
        connection: Some(ConnectionNumber(1)),
    };
    assert_eq!(refused, expected);
    assert_eq!(stage.hub(|hub| hub.still_open()), 0);
}

fn a_receiver_begins_at_its_place<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    gets(&stage, [0, 1, 2, 3, 6, 7]);
    stage.hub(|hub| hub.removes_up_to(1));
    for (place, first) in [
        (Place::Beginning, 2),
        (Place::AtNumber(0), 2),
        (Place::AtNumber(3), 3),
        (Place::AtNumber(7), 7),
    ] {
        let mut receiver = stage.now(stage.opens(place.clone())).unwrap();
        assert_eq!(all(&stage, &mut receiver).0[0], first, "{place:?}");
    }
    stage.hub(|hub| hub.removes_up_to(7));
    // The hub knows the numbers of events that it no longer holds.
    stage.hub(|hub| hub.has_given(8));
    for place in [Place::Beginning, Place::AtNumber(3), Place::AtNumber(8)] {
        let mut receiver = stage.now(stage.opens(place)).unwrap();
        assert_eq!(call(&stage, &mut receiver), None);
    }
    let mut receiver = stage.now(stage.opens(Place::AtNumber(8))).unwrap();
    gets(&stage, [9]);
    assert_eq!(all(&stage, &mut receiver), (vec![9], None));
}

fn what_is_dropped_leaves_nothing_open<S: Stage>() {
    let stage = S::new(HandsOver::All, ENOUGH);
    stage.hub(|hub| hub.answers_no_opening());
    let woken = Arc::new(Woken::default());
    {
        let mut opening = Box::pin(stage.opens(Place::Beginning));
        assert!(stage.polls(&woken, opening.as_mut()).is_pending());
        assert_eq!(stage.hub(|hub| hub.still_open()), 1);
    }
    assert_eq!(stage.hub(|hub| hub.still_open()), 0);

    let mut opening = Box::pin(stage.opens(Place::Beginning));
    assert!(stage.polls(&woken, opening.as_mut()).is_pending());
    stage.hub(|hub| hub.answers_openings());
    assert!(woken.was());
    let Poll::Ready(Ok(mut receiver)) = stage.polls(&woken, opening.as_mut()) else {
        panic!("it was let in");
    };
    drop(opening);
    assert_eq!(call(&stage, &mut receiver), None);
    assert_eq!(stage.hub(|hub| hub.still_open()), 1);
    drop(receiver);
    assert_eq!(stage.hub(|hub| hub.still_open()), 0);
    // Nobody is there who could take it.
    gets(&stage, [0]);
    assert_eq!(
        (stage.hub(|hub| hub.sent()), stage.hub(|hub| hub.openings())),
        (0, 2)
    );
}

fn no_message_beyond_the_limit_comes_out<S: Stage>() {
    let largest = vec![7; MOST_BYTES_OF_A_MESSAGE];
    let too_large = vec![7; MOST_BYTES_OF_A_MESSAGE + 1];
    let stage = S::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&stage);
    assert_eq!(call(&stage, &mut receiver), None);
    stage.hub(|hub| hub.gets(0, largest));
    stage.hub(|hub| hub.gets(1, too_large));
    gets(&stage, [2]);
    let ending = Ending {
        kind: EndingKind::MessageTooLarge,
        ..BROKEN
    };
    assert_eq!(all(&stage, &mut receiver), (vec![7], Some(ending)));
}

#[test]
fn a_message_counts_as_the_largest_one() {
    let most = |messages, bytes| {
        let messages = NonZeroUsize::new(messages).unwrap();
        Room { messages, bytes }.most_messages()
    };
    assert_eq!(most(3, usize::MAX), 3);
    assert_eq!(most(100, 5 * MOST_BYTES_OF_A_MESSAGE), 5);
    assert_eq!(most(100, 5 * MOST_BYTES_OF_A_MESSAGE - 1), 4);
    assert_eq!(most(100, 1), 1);
}

/// What a layer for faults may do on the way to a hub (decision 0118, point 2).
#[derive(Debug, Clone, Copy)]
enum Fault {
    None,
    Wait,
    Refuse,
    LoseTheReply,
    /// Nothing more comes from a receiver that has opened.
    CutOff,
}

#[derive(Debug)]
struct Layer {
    inner: StandIn,
    fault: Fault,
}

const REFUSED: Ending = Ending {
    kind: EndingKind::TooBusy,
    step: Step::OpeningTheReceiver,
    condition: Some(Condition::ServerBusy),
    connection: None,
};

#[derive(Debug)]
struct LayerReceiver {
    inner: StandInReceiver,
    fault: Fault,
}

const CUT_OFF: Ending = Ending {
    connection: None,
    ..BROKEN
};

impl HubReceiver for LayerReceiver {
    async fn receive(&mut self, into: &mut VecDeque<Message>) -> Result<(), Ending> {
        match self.fault {
            Fault::CutOff => Err(CUT_OFF),
            Fault::None | Fault::Wait | Fault::Refuse | Fault::LoseTheReply => {
                self.inner.receive(into).await
            }
        }
    }
}

impl HubPartition for Layer {
    type Receiver = LayerReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<Self::Receiver, Ending>> + Send + 'static {
        let (inner, fault) = (self.inner.clone(), self.fault);
        async move {
            match fault {
                Fault::Wait => std::future::pending().await,
                Fault::Refuse => Err(REFUSED),
                Fault::LoseTheReply => {
                    drop(inner.open(place).await?);
                    Err(REFUSED)
                }
                Fault::None | Fault::CutOff => {
                    let inner = inner.open(place).await?;
                    Ok(LayerReceiver { inner, fault })
                }
            }
        }
    }
}

/// The place for faults on the way to a hub (decision 0118, point 1). Nothing of the product has to know about the layer.
#[test]
fn a_layer_can_stand_around_a_partition() {
    let inner = StandIn::new(HandsOver::All, ENOUGH);
    let with = |fault| Layer {
        inner: inner.clone(),
        fault,
    };
    let woken = Arc::new(Woken::default());
    assert!(
        woken
            .polls(pin!(with(Fault::Wait).open(Place::Beginning)))
            .is_pending()
    );
    let refused = now(with(Fault::Refuse).open(Place::Beginning));
    assert_eq!(refused.unwrap_err(), REFUSED);
    // Neither got as far as the hub.
    assert_eq!(inner.openings(), 0);

    let lost = now(with(Fault::LoseTheReply).open(Place::Beginning));
    assert_eq!(lost.unwrap_err(), REFUSED);
    assert_eq!((inner.openings(), inner.still_open()), (1, 0));

    inner.gets(0, vec![0]);
    let mut messages = VecDeque::new();
    let mut receiver = now(with(Fault::CutOff).open(Place::Beginning)).unwrap();
    assert_eq!(now(receiver.receive(&mut messages)), Err(CUT_OFF));
    // The hub has sent nothing that could be lost.
    assert_eq!((messages.len(), inner.sent()), (0, 0));

    let mut receiver = now(with(Fault::None).open(Place::Beginning)).unwrap();
    assert_eq!(now(receiver.receive(&mut messages)), Ok(()));
    assert_eq!(numbers_of(&messages), [0]);
}

#[test]
fn an_ending_says_what_happened() {
    let ending = Ending {
        kind: EndingKind::NotFound,
        step: Step::OpeningTheReceiver,
        condition: Some(Condition::NotFound),
        connection: Some(ConnectionNumber(1)),
    };
    assert_eq!(
        ending.to_string(),
        "there is nothing under this name, while Spruit opened the receiver (amqp:not-found)"
    );
    assert_eq!(
        BROKEN.to_string(),
        "the connection to the hub failed, while the receiver was open"
    );
}

#[test]
fn no_two_kinds_steps_or_conditions_have_the_same_words() {
    use Condition as C;
    use EndingKind as K;
    let kinds = [
        K::TakenOver,
        K::RightRefused,
        K::TokenRefused,
        K::NoToken,
        K::TokenRanOut,
        K::PlaceRefused,
        K::OffsetTooLong,
        K::NotFound,
        K::TooManyReaders,
        K::TooBusy,
        K::ConnectionFailed,
        K::OutOfMemory,
        K::ClosedWithoutReason,
        K::BrokenAnswer,
        K::AnotherLink(NotAsAsked::Place),
        K::AnotherLink(NotAsAsked::Filters),
        K::AnotherLink(NotAsAsked::Partition),
        K::AnotherLink(NotAsAsked::Count),
        K::MessageTooLarge,
        K::Other,
        K::OpeningTookTooLong,
        K::NoRuntime,
        K::SpruitIsAtFault,
    ]
    .map(|kind| kind.to_string());
    let steps = [
        Step::FindingTheName,
        Step::Connecting,
        Step::SecuringTheConnection,
        Step::SigningIn,
        Step::OpeningTheReceiver,
        Step::Receiving,
    ]
    .map(|step| step.to_string());
    let conditions = [
        C::LinkStolen,
        C::UnauthorizedAccess,
        C::NotFound,
        C::ResourceLimitExceeded,
        C::ConnectionForced,
        C::DetachForced,
        C::MessageSizeExceeded,
        C::InternalError,
        C::ServerBusy,
        C::Timeout,
        C::ArgumentError,
        C::InvalidOffset,
        C::EntityUpdated,
        C::Unknown,
    ]
    .map(|condition| condition.to_string());
    let words = [&kinds[..], &steps, &conditions].concat();
    assert_eq!(words.iter().collect::<HashSet<_>>().len(), words.len());
}

#[test]
fn a_message_does_not_show_its_bytes() {
    let message = Message::of(b"secret".to_vec()).unwrap();
    assert_eq!(format!("{message:?}"), "Message(6 bytes)");
}
