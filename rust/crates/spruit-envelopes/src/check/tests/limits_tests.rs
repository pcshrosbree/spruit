//! The limits of the page itself: 16 holes, 100 runs, 109 runs while an event is dealt with, and fewer than 500 findings.

use super::{
    Answer, Finding, HOLES, Named, Numbered, RUNS, RUNS_AT_ONCE, Reader, Says, name, not_checked,
    plain,
};

/// How many numbers lie between two that arrive, in a run made for its holes.
const STEP: i64 = 100;

const HOLES_AS_NUMBER: i64 = HOLES as i64;

/// How many runs a statement can name.
const NAMED: i64 = 8;

/// The page's bound for one event.
const FINDINGS_BELOW: usize = 500;

/// Gives the run events until it has 16 holes. Nothing is reported yet.
fn fill_with_holes(reader: &mut Reader, run: i64) {
    for index in 0..=HOLES_AS_NUMBER {
        reader.expect(&plain(run, 1 + index * STEP, 0), &[]);
    }
    assert_eq!(reader.run(run).holes().len(), HOLES);
}

#[test]
fn the_seventeenth_hole_costs_the_lowest_one() {
    let mut reader = Reader::new();
    fill_with_holes(&mut reader, 1);
    let next = 1 + (HOLES_AS_NUMBER + 1) * STEP;
    reader.expect(&plain(1, next, 0), &[not_checked(1, 2, STEP)]);
    assert_eq!(reader.run(1).holes().len(), HOLES);
    assert_eq!(reader.run(1).first(), 1 + STEP);
    // The lowest hole becomes two when a number in it arrives. That is one too many as well.
    let inside = STEP + 50;
    reader.expect(
        &plain(1, inside, 0),
        &[not_checked(1, 2 + STEP, inside - 1)],
    );
    assert_eq!(reader.run(1).first(), inside);
}

#[test]
fn a_statement_can_bring_the_seventeenth_hole() {
    let mut reader = Reader::new();
    fill_with_holes(&mut reader, 1);
    let highest = 1 + HOLES_AS_NUMBER * STEP;
    let event = Numbered {
        says: Some(Says {
            more: false,
            named: vec![Named {
                run: 1,
                confirmed: 0,
                last: highest + 5,
                uncertain: vec![(1, highest + 5)],
            }],
        }),
        ..plain(2, 1, 0)
    };
    assert_eq!(reader.give(&event), Answer::New);
    assert_eq!(reader.findings.len(), HOLES + 1);
    assert_eq!(reader.run(1).holes().len(), HOLES);
    assert_eq!(reader.run(1).first(), 1 + STEP);
}

#[test]
fn the_hundred_and_first_run_costs_the_oldest_one() {
    let mut reader = Reader::new();
    let runs = RUNS as i64;
    for run in 1..=runs {
        reader.expect(&plain(run, 1, 0), &[]);
    }
    assert_eq!(reader.held().len(), RUNS);
    // The first one isn't the oldest any more.
    reader.expect(&plain(1, 2, 1), &[]);
    reader.expect(&plain(runs + 1, 1, 0), &[]);
    assert_eq!(reader.held().len(), RUNS);
    assert!(reader.holds(1) && !reader.holds(2) && reader.holds(3));
    assert_eq!(reader.check.counts().forgotten, 1);
}

/// With a limit of 0, every other run goes, and the event's own is still held.
#[test]
fn the_own_run_stays_when_no_other_is_left_to_forget() {
    let mut reader = Reader {
        // The own run is one more than the limit.
        runs: 1,
        ..Reader::with_limits(HOLES, 0)
    };
    for (run, forgotten) in [(1, 0), (1, 0), (2, 1)] {
        reader.give(&plain(run, 1, 0));
        assert!(reader.holds(run));
        assert_eq!(reader.held().len(), 1);
        assert_eq!(reader.check.counts().forgotten, forgotten);
    }
}

/// The own run is held already, so the run that its first event names stands behind it in the list. With a limit of 1, that one has to go.
#[test]
fn the_last_run_of_the_list_can_be_the_one_to_go() {
    let mut reader = Reader::with_limits(HOLES, 1);
    reader.expect(&plain(1, 2, 0), &[not_checked(1, 1, 1)]);
    let event = Numbered {
        says: Some(Says {
            more: false,
            named: vec![Named {
                run: 2,
                confirmed: 3,
                last: 3,
                uncertain: Vec::new(),
            }],
        }),
        ..plain(1, 1, 0)
    };
    reader.expect(&event, &[not_checked(2, 1, 3)]);
    assert!(reader.holds(1) && !reader.holds(2));
    assert_eq!(reader.run(1).highest(), 2);
    assert_eq!(reader.check.counts().forgotten, 1);
}

/// Each event brings nine runs that nobody has seen. More than enough of them come to push out everything many times.
#[test]
fn a_flood_of_made_up_runs_stays_within_the_limits() {
    const EVENTS: i64 = 400;
    let mut reader = Reader::new();
    reader.expect(&plain(1, 1, 0), &[]);
    for event in 1..=EVENTS {
        let first = event * (NAMED + 1);
        let named = (1..=NAMED).map(|index| Named {
            run: first + index,
            confirmed: 0,
            last: 7,
            uncertain: vec![(1, 7)],
        });
        let event = Numbered {
            says: Some(Says {
                more: false,
                named: named.collect(),
            }),
            ..plain(first, 1, 0)
        };
        assert_eq!(reader.give(&event), Answer::New);
        assert_eq!(reader.findings.len(), NAMED as usize);
        assert!(reader.holds(first));
        assert!(reader.check.runs.storage().1 <= RUNS_AT_ONCE);
    }
    assert_eq!(reader.held().len(), RUNS);
    let runs = 1 + EVENTS * (NAMED + 1);
    let forgotten = reader.check.counts().forgotten;
    assert_eq!(forgotten as usize, runs as usize - RUNS);
    // The honest run comes back as one that was never there.
    reader.expect(&plain(1, 3, 1), &[not_checked(1, 1, 2)]);
}

/// Each run has 16 holes with nothing reported, and the statement brings a 17th. Each of the 16 ranges lies inside a hole of its own, so that
/// each cuts it into three findings.
#[test]
fn the_event_that_finds_the_most_finds_fewer_than_500() {
    let mut reader = Reader::new();
    for run in 1..=NAMED {
        fill_with_holes(&mut reader, run);
    }
    let named = (1..=NAMED).map(|run| Named {
        run,
        confirmed: 49,
        last: 1 + (HOLES_AS_NUMBER + 1) * STEP,
        uncertain: (0..HOLES_AS_NUMBER)
            .map(|index| (index * STEP + 50, index * STEP + 60))
            .collect(),
    });
    let own = NAMED + 1;
    let event = Numbered {
        says: Some(Says {
            more: true,
            named: named.collect(),
        }),
        ..plain(own, 1, 0)
    };
    assert_eq!(reader.give(&event), Answer::New);
    let for_a_run = HOLES * 3 + 1;
    assert_eq!(reader.findings.len(), 1 + 8 * for_a_run);
    assert!(reader.findings.len() < FINDINGS_BELOW);
    assert_eq!(reader.findings[0], Finding::MoreRuns { run: name(own) });
}
