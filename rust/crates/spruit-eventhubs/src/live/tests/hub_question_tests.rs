//! What the interface for a question promises, and that faults can enter there.

use std::collections::BTreeSet;
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use super::live_read_tests::gets;
use super::stand_in::questions::{Answer, range};
use super::stand_in::{HandsOver, StandIn};
use crate::live::hub_question::{AfterNoRange, HubQuestion, NoRange};
use crate::question::PartitionRange;

/// Each failure with what follows from it.
pub(super) const FAILURES: [(NoRange, AfterNoRange); 12] = [
    (NoRange::NoToken, AfterNoRange::GiveUp),
    (NoRange::NoConnection, AfterNoRange::AskAgain),
    (NoRange::BrokenOff, AfterNoRange::AskAgain),
    (NoRange::RequestUnknown, AfterNoRange::GiveUp),
    (NoRange::NotFound, AfterNoRange::GiveUp),
    (NoRange::RightRefused, AfterNoRange::GiveUp),
    (NoRange::TooBusy, AfterNoRange::AskAgain),
    (NoRange::FaultOfTheHub, AfterNoRange::AskAgain),
    (NoRange::NotValid, AfterNoRange::AskAgain),
    (NoRange::OutOfMemory, AfterNoRange::EndTheRead),
    (NoRange::StrategyFailed, AfterNoRange::EndTheRead),
    (NoRange::Other, AfterNoRange::GiveUp),
];

#[test]
fn each_failure_has_its_consequence_and_its_own_words() {
    let mut words = BTreeSet::new();
    for (why, then) in FAILURES {
        assert_eq!(why.then(), then, "{why:?}");
        assert!(words.insert(why.to_string()), "{why}");
    }
}

fn now<F: Future>(future: F) -> Poll<F::Output> {
    pin!(future).poll(&mut Context::from_waker(Waker::noop()))
}

/// The stand-in keeps the promises of the interface, or the tests with it would show nothing.
#[test]
fn a_question_goes_on_while_nobody_looks_and_ends_when_it_is_dropped() {
    let hub = StandIn::new(HandsOver::All, 1);
    assert_eq!(
        now(hub.asks()),
        Poll::Ready(Ok(PartitionRange::NeverHadAnEvent))
    );
    hub.answers_no_question();
    let question = hub.asks();
    assert_eq!((hub.questions(), hub.questions_under_way()), (2, 1));
    gets(&hub, 3..6);
    hub.answers_questions();
    // The answer has come, and what happens behind it doesn't change it.
    hub.removes_up_to(4);
    assert_eq!(now(question), Poll::Ready(range(3, 5)));
    assert_eq!(now(hub.asks()), Poll::Ready(range(5, 5)));
    hub.removes_up_to(5);
    assert_eq!(now(hub.asks()), Poll::Ready(range(5, 5)));

    hub.answers_no_question();
    drop(hub.asks());
    assert_eq!(hub.questions_under_way(), 0);
}

/// What a layer for faults may do on the way to a hub (decision 0118, point 2).
#[derive(Debug, Clone, Copy)]
enum Fault {
    None,
    Wait,
    Refuse,
    LoseTheAnswer,
}

#[derive(Debug)]
struct Layer {
    inner: StandIn,
    fault: Fault,
}

impl HubQuestion for Layer {
    fn asks(&self) -> impl Future<Output = Answer> + Send + 'static {
        // The question begins with the call, so it is held back here and not in the future.
        let question = match self.fault {
            Fault::None | Fault::LoseTheAnswer => Some(self.inner.asks()),
            Fault::Wait | Fault::Refuse => None,
        };
        let fault = self.fault;
        async move {
            match (question, fault) {
                (Some(question), Fault::None) => question.await,
                (Some(question), _) => {
                    question.await?;
                    Err(NoRange::BrokenOff)
                }
                (None, Fault::Wait) => std::future::pending().await,
                (None, _) => Err(NoRange::TooBusy),
            }
        }
    }
}

/// The place for faults on the way of a question (decision 0118, point 1). Nothing of the product has to know about the layer.
#[test]
fn a_layer_can_stand_around_a_question() {
    let inner = StandIn::new(HandsOver::All, 1);
    gets(&inner, 3..6);
    for (fault, answer, asked) in [
        (Fault::None, Poll::Ready(range(3, 5)), 1),
        (Fault::Wait, Poll::Pending, 1),
        (Fault::Refuse, Poll::Ready(Err(NoRange::TooBusy)), 1),
        (
            Fault::LoseTheAnswer,
            Poll::Ready(Err(NoRange::BrokenOff)),
            2,
        ),
    ] {
        let layer = Layer {
            inner: inner.clone(),
            fault,
        };
        assert_eq!(now(layer.asks()), answer, "{fault:?}");
        assert_eq!(inner.questions(), asked, "{fault:?}");
        assert_eq!(inner.questions_under_way(), 0);
    }
}
