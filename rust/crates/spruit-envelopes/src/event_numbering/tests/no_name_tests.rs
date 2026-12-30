//! A source of random bits that fails, or that gives the same twice.

use std::error::Error;

use super::{Event, EventNumbering, add, close, now, send_one};
use crate::{EndRunError, RunName, RunNameError, SendOutcome};

fn fail() -> Result<RunName, RunNameError> {
    Err(RunNameError::new(getrandom::Error::UNSUPPORTED))
}

/// For a call that needs no name.
fn never() -> Result<RunName, RunNameError> {
    panic!("a name was drawn")
}

/// The event that the next batch would begin with. The batch isn't sent.
fn look_at_the_next(numbering: &mut EventNumbering) -> Event {
    add(&mut numbering.begin_batch().unwrap())
}

/// The next batch begins a new run, and says of the earlier ones what it would have said without the failure.
fn check_failure_at_a_batch(numbering: &mut EventNumbering) {
    let before = look_at_the_next(numbering);
    assert_eq!(before.place(), (1, 0));
    let error = numbering.begin_batch_with(fail).unwrap_err();
    assert!(error.source().unwrap().is::<getrandom::Error>());
    let after = send_one(numbering, Ok(()));
    assert_eq!((after.place(), &after.ended), ((1, 0), &before.ended));
    assert_ne!(after.run, before.run);
}

#[test]
fn a_first_batch_without_a_name_changes_nothing() {
    check_failure_at_a_batch(&mut EventNumbering::new("3"));
}

#[test]
fn a_batch_after_a_run_that_ended_changes_nothing_without_a_name() {
    let mut numbering = EventNumbering::new("3");
    send_one(&mut numbering, Ok(()));
    send_one(&mut numbering, Err("no answer"));
    send_one(&mut numbering, Err("no answer"));
    check_failure_at_a_batch(&mut numbering);
}

#[test]
fn a_closing_event_without_a_name_changes_nothing() {
    let mut numbering = EventNumbering::new("3");
    send_one(&mut numbering, Err("no answer"));
    let before = look_at_the_next(&mut numbering);
    let ending = numbering.end_run_with(fail, async |_| -> Result<(), String> { panic!("called") });
    let Err(EndRunError::NoRunName(error)) = now(ending) else {
        panic!("another end");
    };
    assert!(error.source().unwrap().is::<getrandom::Error>());
    let closing = close(&mut numbering, Ok(())).unwrap();
    assert_eq!((closing.place(), closing.ended), ((1, 0), before.ended));
}

#[test]
fn no_name_is_drawn_while_a_run_is_open() {
    let mut numbering = EventNumbering::new("3");
    let first = send_one(&mut numbering, Ok(()));
    let mut batch = numbering.begin_batch_with(never).unwrap();
    assert_eq!(add(&mut batch).run, first.run);
    drop(batch);
    let ending = numbering.end_run_with(never, async |_| Ok::<(), String>(()));
    assert_eq!(now(ending).unwrap(), SendOutcome::Confirmed);
}

#[test]
fn no_name_is_drawn_if_there_is_nothing_to_close() {
    let mut numbering = EventNumbering::new("3");
    let closed = async |_: crate::ClosingEvent<'_>| Ok::<(), String>(());
    let nothing = now(numbering.end_run_with(never, closed));
    assert_eq!(nothing.unwrap(), SendOutcome::NothingSent);
    send_one(&mut numbering, Ok(()));
    for end in [Ok(()), Err("no answer")] {
        assert!(close(&mut numbering, end).is_some());
        let nothing = now(numbering.end_run_with(never, closed));
        assert_eq!(nothing.unwrap(), SendOutcome::NothingSent);
        send_one(&mut numbering, Ok(()));
    }
}

/// A reader refuses an event that names its own run, or one run twice.
#[test]
fn a_name_that_an_earlier_run_has_is_no_name() {
    let mut numbering = EventNumbering::new("3");
    let runs = [(); 2].map(|()| send_one(&mut numbering, Err("no answer")).run);
    let before = look_at_the_next(&mut numbering);
    for run in runs {
        let error = numbering.begin_batch_with(|| Ok(run)).unwrap_err();
        assert!(error.source().is_some());
        let ending = numbering.end_run_with(
            || Ok(run),
            async |_| -> Result<(), String> { panic!("called") },
        );
        assert!(matches!(now(ending), Err(EndRunError::NoRunName(_))));
    }
    assert_eq!(look_at_the_next(&mut numbering).ended, before.ended);
}

/// The calls that a program has, and not only those with a source of the test's own.
#[test]
fn each_object_draws_its_own_names() {
    let mut names = Vec::new();
    for _ in 0..20 {
        let mut numbering = EventNumbering::new("3");
        names.push(send_one(&mut numbering, Err("no answer")).run);
        names.push(close(&mut numbering, Ok(())).unwrap().run);
    }
    let texts: Vec<_> = names.iter().map(RunName::to_string).collect();
    let mut different = texts.clone();
    different.sort();
    different.dedup();
    assert_eq!(different.len(), texts.len());
    // Each digit's place has more than one digit among them. By chance, that fails once in more than 10^45 runs.
    for place in 0..32 {
        let first = texts[0].as_bytes()[place];
        assert!(texts.iter().any(|text| text.as_bytes()[place] != first));
    }
}
