//! What every receiver of a hub promises. The stand-in is the first that has to keep it.
//!
//! No runtime is needed: a test polls each future itself, and sees whether it was woken.

use std::collections::{HashSet, VecDeque};
use std::num::NonZeroUsize;
use std::pin::{Pin, pin};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::task::{Context, Poll, Wake, Waker};

use super::stand_in::{HandsOver, StandIn, StandInReceiver};
use crate::live::hub::{
    Condition, ConnectionNumber, Ending, EndingKind, HubPartition, HubReceiver,
    MOST_BYTES_OF_A_MESSAGE, Message, Place, Room, Step,
};

const BOTH_WAYS: [HandsOver; 2] = [HandsOver::One, HandsOver::All];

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

fn opened(hub: &StandIn) -> StandInReceiver {
    now(hub.open(Place::Beginning)).unwrap()
}

/// The hub gets the events with these numbers. Each message is its number, as one byte.
fn gets(hub: &StandIn, numbers: impl IntoIterator<Item = u8>) {
    for number in numbers {
        hub.gets(number.into(), vec![number]);
    }
}

fn numbers_of(messages: &VecDeque<Message>) -> Vec<u8> {
    messages.iter().map(|message| message.bytes()[0]).collect()
}

/// One call. `None` if it waits, and then it is dropped.
fn call(receiver: &mut StandInReceiver) -> Option<Result<Vec<u8>, Ending>> {
    let mut messages = VecDeque::new();
    let outcome = Arc::new(Woken::default()).polls(pin!(receiver.receive(&mut messages)));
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
fn all(receiver: &mut StandInReceiver) -> (Vec<u8>, Option<Ending>) {
    let mut numbers = Vec::new();
    loop {
        match call(receiver) {
            Some(Ok(more)) => numbers.extend(more),
            Some(Err(ending)) => return (numbers, Some(ending)),
            None => return (numbers, None),
        }
    }
}

fn breaks(hub: &StandIn) {
    hub.ends(EndingKind::ConnectionFailed, None);
}

/// The ending of the first connection, if it broke.
const BROKEN: Ending = Ending {
    kind: EndingKind::ConnectionFailed,
    step: Step::Receiving,
    condition: None,
    connection: Some(ConnectionNumber(1)),
};

#[test]
fn an_open_receiver_that_nobody_asks_brings_nothing() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    gets(&hub, 0..3);
    let mut receiver = opened(&hub);
    gets(&hub, 3..5);
    assert_eq!(hub.sent(), 0);
    assert_eq!(all(&mut receiver), (vec![0, 1, 2, 3, 4], None));
}

#[test]
fn messages_come_in_order_and_once() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 2);
        gets(&hub, [0, 1, 4]);
        let mut receiver = opened(&hub);
        let first = match hands_over {
            HandsOver::One => vec![0],
            HandsOver::All => vec![0, 1],
        };
        let rest = [0, 1, 4][first.len()..].to_vec();
        assert_eq!(call(&mut receiver), Some(Ok(first)));
        assert_eq!(all(&mut receiver), (rest, None));
        gets(&hub, [5, 9]);
        assert_eq!(all(&mut receiver), (vec![5, 9], None));
    }
}

#[test]
fn messages_go_behind_those_that_are_there() {
    // What is there already takes no room.
    let hub = StandIn::new(HandsOver::All, 2);
    gets(&hub, [1, 2]);
    let mut messages = VecDeque::from([Message::of(vec![0]).unwrap()]);
    now(opened(&hub).receive(&mut messages)).unwrap();
    assert_eq!(numbers_of(&messages), [0, 1, 2]);
}

#[test]
fn a_call_waits_while_nothing_comes() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&hub);
    let mut messages = VecDeque::new();
    let woken = Arc::new(Woken::default());
    {
        let mut call = pin!(receiver.receive(&mut messages));
        assert!(woken.polls(call.as_mut()).is_pending());
        assert!(!woken.was());
        gets(&hub, [0]);
        assert!(woken.was());
        assert_eq!(woken.polls(call), Poll::Ready(Ok(())));
    }
    assert_eq!(numbers_of(&messages), [0]);
}

#[test]
fn a_dropped_wait_loses_nothing() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, ENOUGH);
        let mut receiver = opened(&hub);
        assert_eq!(call(&mut receiver), None);
        gets(&hub, [0, 1]);
        assert_eq!(all(&mut receiver), (vec![0, 1], None));
    }
}

#[test]
fn a_message_at_the_moment_of_the_drop_comes_once() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, ENOUGH);
        let mut receiver = opened(&hub);
        let mut messages = VecDeque::from([Message::of(vec![9]).unwrap()]);
        let woken = Arc::new(Woken::default());
        {
            let mut call = pin!(receiver.receive(&mut messages));
            assert!(woken.polls(call.as_mut()).is_pending());
            gets(&hub, [0, 1]);
            // The message is there and its reader has been woken, but the reader never looks.
            assert!(woken.was());
        }
        assert_eq!(numbers_of(&messages), [9]);
        assert_eq!(all(&mut receiver), (vec![0, 1], None));
    }
}

#[test]
fn messages_go_before_the_ending() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, ENOUGH);
        let mut receiver = opened(&hub);
        assert_eq!(call(&mut receiver), None);
        gets(&hub, 0..3);
        breaks(&hub);
        assert_eq!(all(&mut receiver), (vec![0, 1, 2], Some(BROKEN)));
    }
}

#[test]
fn an_ending_reaches_the_caller() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    let mut waiting = opened(&hub);
    let mut messages = VecDeque::new();
    let woken = Arc::new(Woken::default());
    let mut open_call = pin!(waiting.receive(&mut messages));
    assert!(woken.polls(open_call.as_mut()).is_pending());
    let mut idle = opened(&hub);
    hub.ends(EndingKind::TakenOver, Some(Condition::LinkStolen));
    assert!(woken.was());
    let ending = |connection| Ending {
        kind: EndingKind::TakenOver,
        step: Step::Receiving,
        condition: Some(Condition::LinkStolen),
        connection: Some(ConnectionNumber(connection)),
    };
    assert_eq!(woken.polls(open_call), Poll::Ready(Err(ending(1))));
    assert_eq!(call(&mut idle), Some(Err(ending(2))));
}

#[test]
fn the_ending_stays() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&hub);
    breaks(&hub);
    assert_eq!(call(&mut receiver), Some(Err(BROKEN)));
    gets(&hub, [0]);
    hub.ends(EndingKind::Other, Some(Condition::Unknown));
    assert_eq!(call(&mut receiver), Some(Err(BROKEN)));
}

#[test]
fn a_silence_loses_nothing() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, ENOUGH);
        let mut receiver = opened(&hub);
        gets(&hub, [0]);
        assert_eq!(all(&mut receiver), (vec![0], None));
        hub.falls_silent();
        gets(&hub, [1, 2]);
        assert_eq!(call(&mut receiver), None);
        let woken = Arc::new(Woken::default());
        let mut messages = VecDeque::new();
        {
            let mut call = pin!(receiver.receive(&mut messages));
            assert!(woken.polls(call.as_mut()).is_pending());
            hub.goes_on();
            assert!(woken.was());
            assert_eq!(woken.polls(call), Poll::Ready(Ok(())));
        }
        gets(&hub, [3]);
        let mut numbers = numbers_of(&messages);
        assert_eq!(numbers[0], 1);
        numbers.extend(all(&mut receiver).0);
        assert_eq!(numbers, [1, 2, 3]);
    }
}

#[test]
fn nothing_comes_from_behind_a_hole() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&hub);
    assert_eq!(call(&mut receiver), None);
    gets(&hub, [0]);
    hub.falls_silent();
    gets(&hub, [1]);
    breaks(&hub);
    hub.goes_on();
    gets(&hub, [2]);
    assert_eq!(all(&mut receiver), (vec![0], Some(BROKEN)));
}

#[test]
fn a_caller_that_does_not_take_holds_the_hub_back() {
    for hands_over in BOTH_WAYS {
        for room in 1..5 {
            let hub = StandIn::new(hands_over, room);
            gets(&hub, 0..10);
            let mut receiver = opened(&hub);
            let mut taken = 0;
            while let Some(delivery) = call(&mut receiver) {
                taken += delivery.unwrap().len();
                let waiting = hub.sent() - taken;
                assert!(waiting <= room, "{waiting} wait");
            }
            assert_eq!(taken, 10);
            // The last call has let the hub send as many as there is room for, and no more.
            gets(&hub, 10..20);
            assert_eq!(hub.sent() - taken, room);
        }
    }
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

#[test]
fn a_refused_place_is_an_ending() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    gets(&hub, 0..3);
    let refused = now(hub.open(Place::AtNumber(3))).unwrap_err();
    let expected = Ending {
        kind: EndingKind::PlaceRefused,
        step: Step::OpeningTheReceiver,
        condition: Some(Condition::ArgumentError),
        connection: Some(ConnectionNumber(1)),
    };
    assert_eq!(refused, expected);
    assert_eq!(hub.still_open(), 0);
}

#[test]
fn a_receiver_begins_at_its_place() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    gets(&hub, [0, 1, 2, 3, 6, 7]);
    hub.removes_up_to(1);
    for (place, first) in [
        (Place::Beginning, 2),
        (Place::AtNumber(0), 2),
        (Place::AtNumber(3), 3),
        (Place::AtNumber(7), 7),
    ] {
        let mut receiver = now(hub.open(place)).unwrap();
        assert_eq!(all(&mut receiver).0[0], first, "{place:?}");
    }
    hub.removes_up_to(7);
    // The hub knows the numbers of events that it no longer holds.
    hub.has_given(8);
    for place in [Place::Beginning, Place::AtNumber(3), Place::AtNumber(8)] {
        let mut receiver = now(hub.open(place)).unwrap();
        assert_eq!(call(&mut receiver), None);
    }
    let mut receiver = now(hub.open(Place::AtNumber(8))).unwrap();
    gets(&hub, [9]);
    assert_eq!(all(&mut receiver), (vec![9], None));
}

#[test]
fn what_is_dropped_leaves_nothing_open() {
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    hub.answers_no_opening();
    let woken = Arc::new(Woken::default());
    {
        let mut opening = Box::pin(hub.open(Place::Beginning));
        assert!(woken.polls(opening.as_mut()).is_pending());
        assert_eq!(hub.still_open(), 1);
    }
    assert_eq!(hub.still_open(), 0);

    let mut opening = Box::pin(hub.open(Place::Beginning));
    assert!(woken.polls(opening.as_mut()).is_pending());
    hub.answers_openings();
    assert!(woken.was());
    let Poll::Ready(Ok(mut receiver)) = woken.polls(opening.as_mut()) else {
        panic!("it was let in");
    };
    drop(opening);
    assert_eq!(call(&mut receiver), None);
    assert_eq!(hub.still_open(), 1);
    drop(receiver);
    assert_eq!(hub.still_open(), 0);
    // Nobody is there who could take it.
    gets(&hub, [0]);
    assert_eq!((hub.sent(), hub.openings()), (0, 2));
}

#[test]
fn no_message_beyond_the_limit_comes_out() {
    let largest = vec![7; MOST_BYTES_OF_A_MESSAGE];
    let too_large = vec![7; MOST_BYTES_OF_A_MESSAGE + 1];
    let hub = StandIn::new(HandsOver::All, ENOUGH);
    let mut receiver = opened(&hub);
    assert_eq!(call(&mut receiver), None);
    hub.gets(0, largest);
    hub.gets(1, too_large);
    gets(&hub, [2]);
    let ending = Ending {
        kind: EndingKind::MessageTooLarge,
        ..BROKEN
    };
    assert_eq!(all(&mut receiver), (vec![7], Some(ending)));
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

    gets(&inner, [0]);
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
        K::NotFound,
        K::TooManyReaders,
        K::TooBusy,
        K::ConnectionFailed,
        K::OutOfMemory,
        K::ClosedWithoutReason,
        K::BrokenAnswer,
        K::MessageTooLarge,
        K::Other,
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
