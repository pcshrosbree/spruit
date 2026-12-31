//! What an event is to the check, and what the check shows of it.

use super::{
    Answer, EnvelopeFailure, Event, Finding, Numbered, Reader, Says, closing, failed, missing,
    name, named, naming, not_checked, other_cloud_event, plain,
};

/// The confirmed number has to be lower than the event's own (ENV-1). The check value is right here, so only this rule stops the event.
#[test]
fn an_event_that_confirms_its_own_number_fails_and_moves_nothing() {
    let mut reader = Reader::new();
    reader.expect(&plain(1, 1, 0), &[]);
    reader.expect(&plain(1, 5, 0), &[]);
    let before = format!("{:?}", reader.run(1));
    for (number, confirmed) in [(9, 9), (9, 20), (3, 3), (0, 0)] {
        let event = plain(1, number, confirmed).event();
        assert_eq!(reader.read(&event), None);
        let reason = EnvelopeFailure::WrongForm;
        assert_eq!(reader.findings, [Finding::CannotTell(reason)]);
        assert_eq!(format!("{:?}", reader.run(1)), before);
    }
    assert_eq!(reader.check.counts().failed, 4);
    assert_eq!(reader.check.counts().numbered(), 2);
}

#[test]
fn every_answer_counts_as_an_event_with_a_number() {
    let mut reader = Reader::with_limits(1, 10);
    for number in [1, 3, 5, 5, 5, 2, 2, 2] {
        reader.give(&plain(1, number, 0));
    }
    for event in [Event::default(), other_cloud_event()] {
        reader.read(&event);
    }
    let counts = reader.check.counts();
    assert_eq!(
        (counts.new, counts.came_before, counts.cannot_tell),
        (3, 2, 3)
    );
    assert_eq!(counts.numbered(), 8);
    assert_eq!((counts.ordinary, counts.other_cloud_event), (1, 1));
}

/// The buffer has the findings of the latest event alone, whatever that event is.
#[test]
fn no_finding_of_an_earlier_event_stays_in_the_buffer() {
    let silent = [
        plain(2, 5, 4).event(),
        Event::default(),
        other_cloud_event(),
    ];
    for next in silent {
        let mut reader = Reader::new();
        reader.expect(&plain(2, 5, 4), &[not_checked(2, 1, 4)]);
        reader.read(&next);
        assert_eq!(reader.findings, []);
    }
}

/// The remark stays, also in later events, and stands with no other finding.
#[test]
fn a_missing_event_may_be_one_that_failed_before() {
    let mut reader = Reader::new();
    reader.expect(&plain(1, 1, 0), &[]);
    reader.expect(&plain(1, 3, 2), &[missing(1, 2, 2)]);
    reader.read(&failed(EnvelopeFailure::NotText));
    for (number, last) in [(5, 4), (7, 6)] {
        let Finding::Missing { run, numbers, .. } = missing(1, last, last) else {
            panic!();
        };
        let finding = Finding::Missing {
            run,
            numbers,
            or_failed: true,
        };
        reader.expect(&plain(1, number, last), &[finding]);
    }
}

/// A closed run is forgotten first, and stays closed when it is named or has another event.
#[test]
fn neither_a_statement_nor_an_event_opens_a_closed_run() {
    let mut reader = Reader::with_limits(16, 3);
    reader.expect(&closing(1, 1, 0), &[]);
    reader.expect(&plain(2, 1, 0), &[]);
    reader.expect(&plain(1, 2, 1), &[]);
    reader.expect(&naming(3, named(1, 2, 2, &[])), &[]);
    reader.expect(&plain(4, 1, 0), &[]);
    let held = [1, 2, 3, 4].map(|run| reader.holds(run));
    assert_eq!(held, [false, true, true, true]);
}

/// Strangers choose the texts of an event, and a log should not get them by accident. A name of a run has a fixed form.
#[test]
fn nothing_shows_a_text_of_an_event() {
    const SECRET: &str = "secret";
    let mut reader = Reader::new();
    let first = Numbered {
        says: Some(Says {
            more: true,
            named: vec![named(2, 3, 5, &[(4, 5)])],
        }),
        ..plain(1, 1, 0)
    };
    for event in [first, plain(1, 7, 5)] {
        let mut event = event.event();
        for field in ["type", "source", "id", "partitionkey"] {
            event.set_text(field, SECRET);
        }
        event.seal();
        assert_eq!(reader.read(&event), Some(Answer::New));
        let shown = format!("{:?} {:?}", reader.check, reader.findings);
        assert!(shown.contains(&name(1).to_string()), "{shown}");
        for text in [SECRET, "all", "more;", "4-5"] {
            assert!(!shown.contains(text), "{text} in {shown}");
        }
    }
}
