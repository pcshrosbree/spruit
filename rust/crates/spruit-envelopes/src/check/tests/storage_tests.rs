//! The heap that a check uses. It has one list of runs, and the caller one of findings. An allocation that is freed on the way isn't seen here.

use super::{HOLES, HeldRun, Named, Numbered, RUNS, RUNS_AT_ONCE, Reader, Says, plain};

/// What a check takes from the heap is this for each place in its list.
const BYTES_FOR_A_RUN: usize = 336;

#[test]
fn a_place_for_a_run_has_a_known_size() {
    assert_eq!(size_of::<HeldRun>(), BYTES_FOR_A_RUN);
}

/// A new check takes nothing, and one run doesn't pay for more. From then on the room doubles, up to what one event can need at most.
#[test]
fn it_grows_with_the_runs() {
    let mut reader = Reader::new();
    assert_eq!(reader.check.runs.storage().1, 0);
    let mut rooms = Vec::new();
    for run in 1..=2 * RUNS as i64 {
        reader.expect(&plain(run, 1, 0), &[]);
        rooms.push(reader.check.runs.storage().1);
    }
    rooms.dedup();
    assert_eq!(rooms, [1, 2, 4, 8, 16, 32, 64, RUNS_AT_ONCE]);
}

/// An event of a made-up run with holes of its own, which names eight others.
fn made_up(event: i64) -> [Numbered; 3] {
    let first = event * 9;
    let named = (1..=8).map(|index| Named {
        run: first + index,
        confirmed: 0,
        last: 7,
        uncertain: vec![(1, 2), (4, 7)],
    });
    let says = Says {
        more: true,
        named: named.collect(),
    };
    [
        Numbered {
            says: Some(says),
            ..plain(first, 1, 0)
        },
        plain(first, 5, 0),
        plain(first, 9, 8),
    ]
}

/// Neither new runs nor new holes nor findings need more, once the first events have made room.
#[test]
fn it_stops_growing() {
    let mut reader = Reader::new();
    let mut warm_up = (1..=20).flat_map(made_up);
    assert!(warm_up.all(|event| {
        reader.give(&event);
        true
    }));
    let runs = reader.check.runs.storage();
    let findings = (reader.findings.as_ptr(), reader.findings.capacity());
    for event in (21..=320).flat_map(made_up) {
        reader.give(&event);
        assert_eq!(reader.check.runs.storage(), runs);
        let now = (reader.findings.as_ptr(), reader.findings.capacity());
        assert_eq!(now, findings);
    }
    assert!(reader.check.counts().forgotten > 2_000);
}

/// The holes stand in the run's own place, so 100 full runs take no more than 100 runs without a hole.
#[test]
fn holes_take_no_memory_of_their_own() {
    let mut reader = Reader::new();
    for run in 1..=RUNS as i64 {
        reader.give(&plain(run, 1, 0));
    }
    let storage = reader.check.runs.storage();
    for run in 1..=RUNS as i64 {
        for hole in 1..=HOLES as i64 {
            reader.give(&plain(run, 1 + 2 * hole, 0));
        }
    }
    let held = reader.held();
    assert!(held.iter().all(|run| run.holes().len() == HOLES));
    assert_eq!(reader.check.runs.storage(), storage);
}
