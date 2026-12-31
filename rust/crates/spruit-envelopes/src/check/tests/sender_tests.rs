//! An honest sender, whose events the crate itself numbers, and a hub and a reader that lose, repeat and delay them.

use std::collections::{BTreeMap, BTreeSet};
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use proptest::prelude::*;

use super::{Event, Finding, Reader};
use crate::{
    Added, Envelope, EnvelopeDetails, EventNumbering, NumberedBatch, NumberedEvent, WrittenEnvelope,
};

/// How a send ends.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum End {
    /// The hub has the events, and the sender knows it.
    Confirmed,
    /// The hub has the events, and the sender doesn't know it.
    StoredInSilence,
    /// The hub doesn't have the events, and the sender doesn't know it.
    NotStored,
}

/// One call of the sender: a batch of so many events, or a closing event if there are none.
type Call = (usize, End);

/// What becomes of one event on its way to the check.
#[derive(Debug, Clone, Copy)]
enum Way {
    Arrives,
    IsLost,
    /// A second copy comes so many events later.
    ComesTwice(usize),
    /// It comes so many events later.
    IsLate(usize),
}

fn event_of(written: &WrittenEnvelope<'_>) -> Event {
    let mut event = Event::default();
    for (name, text) in written.iter() {
        event.set_property(name, super::Kept::Text(text.to_owned()));
    }
    event
}

fn now<F: Future>(future: F) -> F::Output {
    let waker = Waker::noop();
    let Poll::Ready(output) = pin!(future).poll(&mut Context::from_waker(waker)) else {
        panic!("it waits");
    };
    output
}

fn add(batch: &mut NumberedBatch<'_>, sent: &mut Vec<Event>) {
    let details = EnvelopeDetails {
        event_type: "com.example.reading",
        source: "/plant-7/line-2",
        ..EnvelopeDetails::default()
    };
    let take = |written: &WrittenEnvelope<'_>| {
        sent.push(event_of(written));
        true
    };
    assert_eq!(batch.add(&details, [], take), Ok(Added::InBatch));
}

/// Each event that went out, in order, and how its send ended.
fn send(calls: &[Call]) -> Vec<(Event, End)> {
    let mut numbering = EventNumbering::new("3");
    let mut all = Vec::new();
    for (count, end) in calls {
        let mut sent = Vec::new();
        let answer = if *end == End::Confirmed {
            Ok(())
        } else {
            Err("no answer")
        };
        let is_confirmed = if *count == 0 {
            now(numbering.end_run(async |closing| {
                sent.push(event_of(&closing.envelope));
                answer
            }))
            .is_ok()
        } else {
            let mut batch = numbering.begin_batch().unwrap();
            for _ in 0..*count {
                add(&mut batch, &mut sent);
            }
            now(batch.send(async || answer)).is_ok()
        };
        assert!(sent.is_empty() || is_confirmed == (*end == End::Confirmed));
        all.extend(sent.into_iter().map(|event| (event, *end)));
    }
    all
}

/// What the check is given, in order.
fn deliver<'e>(sent: &'e [(Event, End)], ways: &[Way]) -> Vec<&'e Event> {
    let stored = sent.iter().filter(|(_, end)| *end != End::NotStored);
    let mut arriving = Vec::new();
    for (place, ((event, _), way)) in stored.zip(ways.iter().cycle()).enumerate() {
        match way {
            Way::Arrives => arriving.push((place, event)),
            Way::IsLost => {}
            Way::ComesTwice(later) => {
                arriving.extend([(place, event), (place + later, event)]);
            }
            Way::IsLate(later) => arriving.push((place + later, event)),
        }
    }
    // Events with the same place keep the order in which they stand here.
    arriving.sort_by_key(|(place, _)| *place);
    arriving.into_iter().map(|(_, event)| event).collect()
}

fn numbered(event: &Event) -> NumberedEvent<'_> {
    let envelope = event.envelope();
    let Envelope::Numbered(numbered) = envelope else {
        panic!("{envelope:?}");
    };
    numbered
}

type Place = (String, i64);

fn place(event: &NumberedEvent<'_>) -> Place {
    (event.run().to_string(), event.number())
}

/// Up to which number the events of each run are covered by what has arrived.
#[derive(Default)]
struct Covered(BTreeMap<String, i64>);

impl Covered {
    fn add(&mut self, event: &NumberedEvent<'_>) {
        let mut raise = |run: String, last: i64| {
            let covered = self.0.entry(run).or_default();
            *covered = last.max(*covered);
        };
        raise(event.run().to_string(), event.confirmed);
        for ended in event.ended.iter().flat_map(|says| says.runs()) {
            raise(ended.run.to_string(), ended.last);
        }
    }

    fn has(&self, (run, number): &Place) -> bool {
        self.0.get(run).is_some_and(|covered| number <= covered)
    }
}

/// The events in a finding, and whether it says that the hub had them, or that the sender didn't know.
fn places(finding: &Finding) -> (Vec<Place>, Option<bool>) {
    let (run, numbers, was_confirmed) = match finding {
        Finding::Missing { run, numbers, .. } => (run, numbers, Some(true)),
        Finding::GivenUp { run, numbers } => (run, numbers, Some(false)),
        Finding::NotChecked { run, numbers } => (run, numbers, None),
        Finding::MoreRuns { .. } => return (Vec::new(), None),
        Finding::NumberUsedTwice { .. } => panic!("the first step finds none"),
        Finding::CannotTell(reason) => panic!("{reason:?}"),
    };
    let places = (numbers.first..=numbers.last).map(|number| (run.to_string(), number));
    (places.collect(), was_confirmed)
}

fn play(calls: &[Call], ways: &[Way]) {
    let sent = send(calls);
    let ends: BTreeMap<_, _> = sent
        .iter()
        .map(|(event, end)| (place(&numbered(event)), *end))
        .collect();
    let mut reader = Reader::new();
    let mut arrived = BTreeSet::new();
    let mut reported = BTreeSet::new();
    let mut covered = Covered::default();
    for event in deliver(&sent, ways) {
        reader.read(event);
        let event = numbered(event);
        covered.add(&event);
        for finding in &reader.findings {
            let (places, was_confirmed) = places(finding);
            for place in places {
                assert!(!arrived.contains(&place), "it has arrived: {finding:?}");
                let is_confirmed = ends[&place] == End::Confirmed;
                assert!(
                    was_confirmed.is_none_or(|was| was == is_confirmed),
                    "{finding:?}"
                );
                // What isn't covered can only be *not checked*.
                assert!(
                    was_confirmed.is_none() || covered.has(&place),
                    "{finding:?}"
                );
                assert!(reported.insert(place), "twice: {finding:?}");
            }
        }
        arrived.insert(place(&event));
        // Whatever is covered now has arrived or was reported.
        for place in ends.keys().filter(|place| covered.has(place)) {
            assert!(
                arrived.contains(place) || reported.contains(place),
                "{place:?}"
            );
        }
    }
}

fn call() -> impl Strategy<Value = Call> {
    let end = prop_oneof![
        6 => Just(End::Confirmed),
        1 => Just(End::StoredInSilence),
        1 => Just(End::NotStored),
    ];
    let count = prop_oneof![1 => Just(0_usize), 8 => 1..4_usize];
    (count, end)
}

fn way() -> impl Strategy<Value = Way> {
    prop_oneof![
        6 => Just(Way::Arrives),
        2 => Just(Way::IsLost),
        1 => (1..8_usize).prop_map(Way::ComesTwice),
        1 => (1..8_usize).prop_map(Way::IsLate),
    ]
}

proptest! {
    /// Each loss that a later event covers is reported once, and nothing that has arrived is.
    ///
    /// **What this proves:** what the crate writes into events is what its check needs. *Missing* is said only of events that the sender knew
    /// to be confirmed, and *given up* only of those that it didn't.
    ///
    /// **Why random inputs matter:** a loss, a late event and a run that ended as *not known* can meet in any order, also when the event
    /// that would name the ended run is itself lost.
    ///
    /// **Parameters:** `calls`: up to 25 batches of 1 to 3 events, or closing events, each confirmed or not.
    /// So there are fewer than 100 runs, and none is forgotten. `ways`: what becomes of each stored event.
    #[test]
    fn each_covered_loss_of_an_honest_sender_is_reported_once(
        calls in prop::collection::vec(call(), 1..25),
        ways in prop::collection::vec(way(), 40),
    ) {
        play(&calls, &ways);
    }
}
