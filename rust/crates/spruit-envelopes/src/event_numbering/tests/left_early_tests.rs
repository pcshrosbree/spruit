//! What the object remembers if a call is left early: its future is dropped, or a panic goes through.

use std::future::{self, Ready, pending};
use std::mem;
use std::pin::{Pin, pin};
use std::task::{Context, Poll};

use super::{EventNumbering, SOURCE, add, close, details, now, panics, poll_once, raise, send_one};
use crate::{ClosingEvent, EnvelopeDetails, Property};

/// An object with a run that is confirmed up to 1, and that run's name as text.
fn with_an_open_run() -> (EventNumbering, String) {
    let mut numbering = EventNumbering::new("3");
    let first = send_one(&mut numbering, Ok(()));
    (numbering, first.run.to_string())
}

/// The next batch goes on with the open run, as if nothing had been tried.
fn check_unchanged(numbering: &mut EventNumbering, run: &str) {
    let mut batch = numbering.begin_batch().unwrap();
    let next = add(&mut batch);
    assert_eq!((next.run.to_string().as_str(), next.place()), (run, (2, 1)));
    drop(batch);
    assert_eq!(close(numbering, Ok(())).unwrap().place(), (2, 1));
}

/// The run has ended, and number 2 is *not known*.
fn check_not_known(numbering: &mut EventNumbering, run: &str) {
    let next = send_one(numbering, Ok(()));
    assert_eq!(next.place(), (1, 0));
    assert_eq!(next.ended.unwrap(), format!("all;{run},1,2,2-2"));
}

#[test]
fn a_send_that_is_dropped_before_the_call_changes_nothing() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    drop(batch.send(async || -> Result<(), String> { raise() }));
    check_unchanged(&mut numbering, &run);
}

#[test]
fn a_send_that_is_dropped_while_it_is_pending_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    {
        let sending = pin!(batch.send(async || pending::<Result<(), String>>().await));
        assert!(poll_once(sending).is_pending());
    }
    check_not_known(&mut numbering, &run);
}

/// No destructor runs here, and the borrow ends all the same.
#[test]
fn a_send_that_is_forgotten_while_it_is_pending_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    let mut sending = Box::pin(batch.send(async || pending::<Result<(), String>>().await));
    assert!(poll_once(sending.as_mut()).is_pending());
    mem::forget(sending);
    check_not_known(&mut numbering, &run);
}

#[test]
fn a_closing_event_that_is_dropped_before_the_call_changes_nothing() {
    let (mut numbering, run) = with_an_open_run();
    drop(numbering.end_run(async |_| -> Result<(), String> { raise() }));
    check_unchanged(&mut numbering, &run);
}

#[test]
fn a_closing_event_that_is_dropped_while_it_is_pending_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    {
        let ending = pin!(numbering.end_run(async |_| pending::<Result<(), String>>().await));
        assert!(poll_once(ending).is_pending());
    }
    assert_eq!(close(&mut numbering, Ok(())), None);
    check_not_known(&mut numbering, &run);
}

#[test]
fn a_panic_in_the_function_that_sends_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    let sending = batch.send(async || -> Result<(), String> { raise() });
    assert!(panics(|| now(sending)));
    check_not_known(&mut numbering, &run);
}

/// The function was called, although it never gave a future.
#[test]
fn a_panic_before_there_is_a_future_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    let sending = batch.send(|| -> Ready<Result<(), String>> { raise() });
    assert!(panics(|| now(sending)));
    check_not_known(&mut numbering, &run);
}

#[test]
fn a_panic_in_the_function_that_sends_the_closing_event_is_not_known() {
    let (mut numbering, run) = with_an_open_run();
    let ending = numbering.end_run(async |_| -> Result<(), String> { raise() });
    assert!(panics(|| now(ending)));
    assert_eq!(close(&mut numbering, Ok(())), None);
    check_not_known(&mut numbering, &run);
}

/// A future that ends well, and whose destructor panics.
struct EndsWell;

impl Future for EndsWell {
    type Output = Result<(), String>;

    fn poll(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<Self::Output> {
        Poll::Ready(Ok(()))
    }
}

impl Drop for EndsWell {
    fn drop(&mut self) {
        raise();
    }
}

/// By COUNT-6, the batch is confirmed when the future has yielded `Ok`. What its destructor does then doesn't count.
#[test]
fn a_panic_after_the_future_ended_well_leaves_the_batch_confirmed() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    let sending = batch.send(|| EndsWell);
    assert!(panics(|| now(sending)));
    let next = send_one(&mut numbering, Ok(()));
    assert_eq!((next.run.to_string(), next.place()), (run, (3, 2)));
}

#[test]
fn a_panic_after_the_closing_event_was_sent_well_leaves_it_confirmed() {
    let (mut numbering, run) = with_an_open_run();
    let ending = numbering.end_run(|_: ClosingEvent<'_>| EndsWell);
    assert!(panics(|| now(ending)));
    let next = send_one(&mut numbering, Ok(()));
    assert_eq!(next.ended.unwrap(), format!("all;{run},2,2"));
}

#[test]
fn a_panic_in_the_function_that_adds_loses_the_batch() {
    let (mut numbering, run) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    add(&mut batch);
    assert!(panics(|| batch.add(&details(SOURCE), [], |_| raise())));
    // A caught panic doesn't open the batch again, and nor does an event that would be refused.
    let refused = EnvelopeDetails::default();
    assert!(panics(|| batch.add(&refused, [], |_| true)));
    assert!(panics(|| batch.add(&details(SOURCE), [], |_| true)));
    let sending = batch.send(async || Ok::<(), String>(()));
    assert!(panics(|| now(sending)));
    check_unchanged(&mut numbering, &run);
}

/// The function wasn't called, so the client's batch has nothing of this event.
#[test]
fn a_panic_in_the_programs_own_properties_loses_nothing() {
    let (mut numbering, _) = with_an_open_run();
    let mut batch = numbering.begin_batch().unwrap();
    let properties = std::iter::from_fn(|| -> Option<(&str, Property<'_>)> { raise() });
    assert!(panics(|| batch.add(&details(SOURCE), properties, |_| true)));
    assert_eq!(add(&mut batch).place(), (2, 1));
    let sent = now(batch.send(|| future::ready(Ok::<(), String>(()))));
    assert!(sent.is_ok());
}
