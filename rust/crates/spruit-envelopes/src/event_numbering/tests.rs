//! The object and its batches, called as a program calls them.

use std::panic::{self, AssertUnwindSafe};
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use super::EventNumbering;
use crate::{
    Added, ClosingEvent, Envelope, EnvelopeDetails, NumberedBatch, Property, RunName, SendOutcome,
    WrittenEnvelope, read,
};

mod errors_tests;
mod left_early_tests;
mod lists_tests;
mod no_name_tests;
mod numbers_tests;
mod properties_tests;

const TYPE: &str = "com.example.reading";
const SOURCE: &str = "/plant-7/line-2";

fn details(source: &str) -> EnvelopeDetails<'_> {
    EnvelopeDetails {
        event_type: TYPE,
        source,
        ..EnvelopeDetails::default()
    }
}

/// An event as it went out. The crate's own reader has found it good.
#[derive(Debug, Clone, PartialEq, Eq)]
struct Event {
    run: RunName,
    number: i64,
    confirmed: i64,
    ended: Option<String>,
    is_closing: bool,
    event_type: String,
    source: String,
    id: String,
    key: Option<String>,
}

impl Event {
    fn new(content_type: Option<&str>, written: &WrittenEnvelope<'_>) -> Self {
        let find = |name: &str| {
            let mut found = written.iter().filter(|(key, _)| *key == name);
            let text = found.next().map(|(_, text)| text);
            assert!(found.next().is_none(), "{name} comes twice");
            text
        };
        let envelope = read(content_type, |name| {
            find(name).map_or(Property::Absent, Property::Text)
        });
        let Envelope::Numbered(numbered) = envelope else {
            panic!("{envelope:?}");
        };
        let confirmed = find("cloudEvents:spruitconfirmed").unwrap();
        let confirmed = confirmed.parse().unwrap();
        assert!(confirmed < numbered.number());
        Self {
            run: numbered.run(),
            number: numbered.number(),
            confirmed,
            ended: find("cloudEvents:spruitended").map(str::to_owned),
            is_closing: numbered.is_closing(),
            event_type: numbered.fields().event_type().to_owned(),
            source: numbered.fields().source().to_owned(),
            id: numbered.fields().id().to_owned(),
            key: numbered.partition_key().map(str::to_owned),
        }
    }

    fn closing(event: &ClosingEvent<'_>) -> Self {
        assert_eq!(event.body, b"{}");
        assert_eq!(event.content_type, "application/json");
        Self::new(Some(event.content_type), &event.envelope)
    }

    fn place(&self) -> (i64, i64) {
        (self.number, self.confirmed)
    }

    /// The run, the number, the confirmed number and what it says about earlier runs.
    fn in_the_run(&self) -> (RunName, i64, i64, Option<&str>) {
        (self.run, self.number, self.confirmed, self.ended.as_deref())
    }
}

/// Adds an event that fits.
fn add_from(batch: &mut NumberedBatch<'_>, source: &str) -> Event {
    let mut event = None;
    let added = batch.add(&details(source), [], |written| {
        event = Some(Event::new(None, written));
        true
    });
    assert_eq!(added, Ok(Added::InBatch));
    event.unwrap()
}

fn add(batch: &mut NumberedBatch<'_>) -> Event {
    add_from(batch, SOURCE)
}

/// The result of a future that never waits.
fn now<F: Future>(future: F) -> F::Output {
    let Poll::Ready(output) = poll_once(pin!(future)) else {
        panic!("it waits");
    };
    output
}

fn poll_once<F: Future>(future: std::pin::Pin<&mut F>) -> Poll<F::Output> {
    future.poll(&mut Context::from_waker(Waker::noop()))
}

/// Whether a call panics. The panics here are raised without a message, so they leave no text in the tests' output.
fn panics<T>(call: impl FnOnce() -> T) -> bool {
    panic::catch_unwind(AssertUnwindSafe(call)).is_err()
}

/// What a panic of the test's own carries, so that no other one is taken for it.
struct Raised;

fn raise() -> ! {
    panic::resume_unwind(Box::new(Raised))
}

/// What a call gives, or `None` if the test's own panic went through it. Every other panic goes on.
fn unless_raised<T>(call: impl FnOnce() -> T) -> Option<T> {
    match panic::catch_unwind(AssertUnwindSafe(call)) {
        Ok(value) => Some(value),
        Err(panic) if panic.is::<Raised>() => None,
        Err(panic) => panic::resume_unwind(panic),
    }
}

/// A batch with one event, whose send ends as given. It returns the event.
fn send_one(numbering: &mut EventNumbering, end: Result<(), &'static str>) -> Event {
    let mut batch = numbering.begin_batch().unwrap();
    let event = add(&mut batch);
    match (now(batch.send(async || end)), end) {
        (Ok(SendOutcome::Confirmed), Ok(())) | (Err(_), Err(_)) => event,
        (other, _) => panic!("{other:?}"),
    }
}

/// Ends the run, and returns the closing event if there was one.
fn close(numbering: &mut EventNumbering, end: Result<(), &'static str>) -> Option<Event> {
    let mut event = None;
    let result = now(numbering.end_run(async |closing| {
        event = Some(Event::closing(&closing));
        end
    }));
    match (result, end, event.is_some()) {
        (Ok(SendOutcome::NothingSent), _, false)
        | (Ok(SendOutcome::Confirmed), Ok(()), true)
        | (Err(_), Err(_), true) => event,
        (other, _, _) => panic!("{other:?}"),
    }
}
