//! What holds for all events, honest or not, tried on random ones.

use std::collections::{BTreeMap, BTreeSet};

use proptest::prelude::*;

use super::model::Model;
use super::{
    EnvelopeFailure, Event, Finding, GREATEST, Named, Numbered, Reader, Says, failed, name,
    other_cloud_event,
};

/// The most that one event brings: its own run, and three that it names.
const RUNS_AT_LEAST: usize = 4;

#[derive(Debug, Clone)]
enum Given {
    Numbered(Numbered),
    Failed,
    OtherCloudEvent,
    Ordinary,
}

/// What a statement says of a run, by the rules of ENV-4. The pairs say how long each range is, and how many known numbers lie before the next.
fn named(run: i64, confirmed: i64, ranges: &[(i64, i64)], known: i64) -> Named {
    let mut uncertain = Vec::new();
    let mut next = confirmed + 1;
    for (length, gap) in ranges {
        uncertain.push((next, next + length));
        next += length + 1 + gap;
    }
    let last = uncertain
        .last()
        .map_or(confirmed.max(1), |(_, last)| last + known);
    Named {
        run,
        confirmed: if uncertain.is_empty() {
            last
        } else {
            confirmed
        },
        last,
        uncertain,
    }
}

fn says(runs: i64) -> impl Strategy<Value = Says> {
    let named = (
        1..=runs,
        0..20_i64,
        prop::collection::vec((0..4_i64, 1..4_i64), 0..4),
        0..4_i64,
    )
        .prop_map(|(run, confirmed, ranges, known)| named(run, confirmed, &ranges, known));
    (any::<bool>(), prop::collection::vec(named, 1..=3))
        .prop_map(|(more, named)| Says { more, named })
}

/// An event with a number up to `greatest`. Its confirmed number is any lower one, and most often a near one.
fn numbered(runs: i64, greatest: i64) -> impl Strategy<Value = Numbered> {
    let number = prop_oneof![1 => Just(1), 3 => 1..=greatest];
    let back = prop_oneof![2 => 1..5_i64, 1 => 1..=greatest];
    let says = prop::option::weighted(0.8, says(runs));
    (1..=runs, number, back, says, prop::bool::weighted(0.1)).prop_map(
        |(run, number, back, says, is_closing)| Numbered {
            run,
            number,
            confirmed: (number - back).max(0),
            says: says.and_then(|says| allowed(says, run, number)),
            is_closing,
        },
    )
}

/// The statement as an event of this run can have it: only at number 1, without the run itself, and with no run twice.
fn allowed(mut says: Says, run: i64, number: i64) -> Option<Says> {
    let mut seen = BTreeSet::from([run]);
    says.named.retain(|named| seen.insert(named.run));
    (number == 1 && !says.named.is_empty()).then_some(says)
}

fn given(runs: i64, greatest: i64) -> impl Strategy<Value = Given> {
    prop_oneof![
        30 => numbered(runs, greatest).prop_map(Given::Numbered),
        1 => Just(Given::Failed),
        1 => Just(Given::OtherCloudEvent),
        1 => Just(Given::Ordinary),
    ]
}

/// The numbers of each run that was held without a break: those in a finding, and those that have arrived.
#[derive(Default)]
struct Seen {
    found: BTreeMap<String, BTreeSet<i64>>,
    arrived: BTreeMap<String, BTreeSet<i64>>,
}

impl Seen {
    /// No number is in two findings, and none that has arrived is in one.
    fn add_findings(&mut self, findings: &[Finding]) {
        for finding in findings {
            let (run, numbers) = match finding {
                Finding::Missing { run, numbers, .. }
                | Finding::GivenUp { run, numbers }
                | Finding::NotChecked { run, numbers } => (run, numbers),
                Finding::MoreRuns { .. }
                | Finding::NumberUsedTwice { .. }
                | Finding::CannotTell(_) => continue,
            };
            let found = self.found.entry(run.to_string()).or_default();
            let arrived = self.arrived.entry(run.to_string()).or_default();
            for number in numbers.first..=numbers.last {
                assert!(found.insert(number), "{number} twice: {findings:?}");
                assert!(!arrived.contains(&number), "{number}: {findings:?}");
            }
        }
    }

    /// The event stands behind its findings. Runs that were forgotten begin anew.
    fn add_event(&mut self, event: &Numbered, reader: &Reader) {
        let run = name(event.run).to_string();
        self.arrived.entry(run).or_default().insert(event.number);
        let held: BTreeSet<_> = reader.held().iter().map(|r| r.name.to_string()).collect();
        self.found.retain(|run, _| held.contains(run));
        self.arrived.retain(|run, _| held.contains(run));
    }
}

fn play(events: &[Given], holes: usize, runs: usize) {
    let mut reader = Reader::with_limits(holes, runs);
    let mut model = Model::new(holes, runs);
    let mut seen = Seen::default();
    for given in events {
        match given {
            Given::Numbered(event) => {
                let wanted = model.give(event);
                let answer = reader.give(event);
                assert_eq!((answer, &reader.findings), (wanted.0, &wanted.1));
                seen.add_findings(&reader.findings);
                seen.add_event(event, &reader);
            }
            Given::Failed => {
                let reason = EnvelopeFailure::WrongCheckValue;
                model.has_failed = true;
                model.counts.failed += 1;
                assert_eq!(reader.read(&failed(reason)), None);
                assert_eq!(reader.findings, [Finding::CannotTell(reason)]);
            }
            Given::OtherCloudEvent => {
                model.counts.other_cloud_event += 1;
                assert_eq!(reader.read(&other_cloud_event()), None);
                assert_eq!(reader.findings, []);
            }
            Given::Ordinary => {
                model.counts.ordinary += 1;
                assert_eq!(reader.read(&Event::default()), None);
                assert_eq!(reader.findings, []);
            }
        }
        model.compare(&reader);
    }
}

/// Any number of 64 bits that an event can have, most often one near the ends.
fn any_number() -> impl Strategy<Value = i64> {
    prop_oneof![1..5_i64, GREATEST - 5..=GREATEST, 1..=GREATEST]
}

/// Numbers from anywhere, put in order, so that they have the form of ENV-4 where they can.
fn named_anywhere() -> impl Strategy<Value = Named> {
    (1..=5_i64, prop::collection::btree_set(any_number(), 1..12)).prop_map(|(run, numbers)| {
        let numbers: Vec<_> = numbers.into_iter().collect();
        let confirmed = numbers[0] - 1;
        let mut uncertain: Vec<(i64, i64)> = Vec::new();
        for pair in numbers.as_chunks::<2>().0 {
            if uncertain.last().is_none_or(|(_, last)| pair[0] > last + 1) {
                uncertain.push((pair[0], pair[1]));
            }
        }
        let last = if uncertain.is_empty() {
            confirmed.max(1)
        } else {
            numbers[numbers.len() - 1]
        };
        Named {
            run,
            confirmed: if uncertain.is_empty() {
                last
            } else {
                confirmed
            },
            last,
            uncertain,
        }
    })
}

fn numbered_anywhere() -> impl Strategy<Value = Numbered> {
    let numbers = (
        prop_oneof![1 => Just(1), 2 => any_number()],
        any_number(),
        any::<bool>(),
    );
    let says = prop::collection::vec(named_anywhere(), 1..4);
    (1..=5_i64, numbers, says, any::<bool>()).prop_map(
        |(run, (number, confirmed, is_near), named, more)| Numbered {
            run,
            number,
            confirmed: if is_near {
                number - 1
            } else {
                confirmed.min(number - 1)
            },
            says: allowed(Says { more, named }, run, number),
            is_closing: false,
        },
    )
}

proptest! {
    /// The check gives the same as the model, which has a mark for each single number.
    ///
    /// **What this proves:** the ranges and the one number for what was reported lose nothing: answers, findings, counts, holes, and
    /// which runs are held, in which order. No number is reported twice while its run is held, and none that has arrived is reported.
    ///
    /// **Why random inputs matter:** a finding depends on how holes, reported numbers, uncertain ranges and the two limits overlap.
    /// There are far more such overlaps than anyone would write down.
    ///
    /// **Parameters:** `events`: up to 60 events of 6 runs, with numbers up to 30, statements that need not be true, closing events, and events
    /// without a number. `holes`: 1 to 4. `runs`: 4 to 6, so that runs are forgotten.
    #[test]
    fn it_gives_the_same_as_a_mark_for_each_number(
        events in prop::collection::vec(given(6, 30), 0..60),
        holes in 1..=4_usize,
        runs in RUNS_AT_LEAST..=6,
    ) {
        play(&events, holes, runs);
    }

    /// The same with the real limit of holes.
    ///
    /// **What this proves:** the 17th hole costs the lowest one, wherever it comes from, and nothing else changes.
    ///
    /// **Why random inputs matter:** with 16 holes, a number can arrive in, beside or between any of them.
    ///
    /// **Parameters:** `events`: 40 to 100 events of 2 runs with numbers up to 90, so that most cases reach 17 holes.
    #[test]
    fn it_gives_the_same_with_sixteen_holes(
        events in prop::collection::vec(given(2, 90), 40..100),
    ) {
        play(&events, super::HOLES, RUNS_AT_LEAST);
    }

    /// No number makes the check panic or overflow, and what always holds for its memory does so near the greatest number too.
    ///
    /// **What this proves:** each step up or down from a number stays within 64 bits. The tests are built with overflow checks.
    ///
    /// **Why random inputs matter:** each such step has its own edge, and a sender chooses all numbers.
    ///
    /// **Parameters:** `events`: up to 40 events of 5 runs. Their numbers, and those of their statements, are near 1, near the greatest, or
    /// anywhere between. `holes`: 1 to 16.
    #[test]
    fn no_number_is_an_edge_to_fall_over(
        events in prop::collection::vec(numbered_anywhere(), 0..40),
        holes in 1..=super::HOLES,
    ) {
        let mut reader = Reader::with_limits(holes, RUNS_AT_LEAST);
        for event in &events {
            reader.give(event);
        }
    }
}
