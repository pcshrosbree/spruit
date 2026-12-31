//! The check, given real events that the crate's own reader has read.

use std::collections::BTreeSet;

use super::Check;
use super::answer::Answer;
use super::counts::Counts;
use super::finding::Finding;
use super::held_run::HeldRun;
use crate::read::tests::{Event, Kept};
use crate::span::Span;
use crate::{Envelope, EnvelopeFailure, RunName};

mod events_tests;
mod limits_tests;
mod lists_tests;
mod model;
mod numbers_tests;
mod properties_tests;
mod repeats;
#[cfg(feature = "numbering")]
mod sender_tests;
mod storage_tests;

const GREATEST: i64 = i64::MAX;

/// The limits of the page. They stand here as numbers, so that a changed one in the check is noticed.
const HOLES: usize = 16;
const RUNS: usize = 100;
const RUNS_AT_ONCE: usize = 109;

const REASONS: [EnvelopeFailure; 6] = [
    EnvelopeFailure::TwoPrefixes,
    EnvelopeFailure::MissingField,
    EnvelopeFailure::NotText,
    EnvelopeFailure::UnknownVersion,
    EnvelopeFailure::WrongCheckValue,
    EnvelopeFailure::WrongForm,
];

/// What a statement says about one run. The test has a small number for each run.
#[derive(Debug, Clone, PartialEq, Eq)]
struct Named {
    run: i64,
    confirmed: i64,
    last: i64,
    uncertain: Vec<(i64, i64)>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct Says {
    more: bool,
    named: Vec<Named>,
}

/// An event with a number, as a test writes it down.
#[derive(Debug, Clone, PartialEq, Eq)]
struct Numbered {
    run: i64,
    number: i64,
    confirmed: i64,
    says: Option<Says>,
    is_closing: bool,
}

/// An event with a number that says nothing else.
fn plain(run: i64, number: i64, confirmed: i64) -> Numbered {
    Numbered {
        run,
        number,
        confirmed,
        says: None,
        is_closing: false,
    }
}

fn closing(run: i64, number: i64, confirmed: i64) -> Numbered {
    Numbered {
        is_closing: true,
        ..plain(run, number, confirmed)
    }
}

/// The first event of a run that names one other run.
fn naming(run: i64, named: Named) -> Numbered {
    Numbered {
        says: Some(Says {
            more: false,
            named: vec![named],
        }),
        ..plain(run, 1, 0)
    }
}

fn named(run: i64, confirmed: i64, last: i64, uncertain: &[(i64, i64)]) -> Named {
    Named {
        run,
        confirmed,
        last,
        uncertain: uncertain.to_vec(),
    }
}

fn name(run: i64) -> RunName {
    RunName::from_text(&format!("{run:032x}")).unwrap()
}

/// The text of `spruitended`, by ENV-4.
fn text_of(says: &Says) -> String {
    let mut text = String::from(if says.more { "more" } else { "all" });
    for named in &says.named {
        let run = name(named.run);
        text.push_str(&format!(";{run},{},{}", named.confirmed, named.last));
        for (first, last) in &named.uncertain {
            text.push_str(&format!(",{first}-{last}"));
        }
    }
    text
}

impl Numbered {
    /// The event with all its fields and the right check value.
    fn event(&self) -> Event {
        let run = name(self.run).to_string();
        let mut event = Event::with(&[
            ("specversion", "1.0"),
            ("type", "com.example.reading"),
            ("source", "/plant-7/line-2"),
            ("id", "reading-7"),
            ("spruitnumber", &format!("{:020}", self.number)),
            ("spruitrun", &run),
            ("spruitconfirmed", &format!("{:020}", self.confirmed)),
        ]);
        if let Some(says) = &self.says {
            event.set_text("spruitended", &text_of(says));
        }
        if self.is_closing {
            event.set_text("spruitclosing", "true");
        }
        event.seal();
        event
    }
}

/// An event that fails for this reason.
fn failed(reason: EnvelopeFailure) -> Event {
    let mut event = plain(1, 7, 6).event();
    match reason {
        EnvelopeFailure::TwoPrefixes => {
            event.set_property("ce_id", Kept::Text("reading-7".to_owned()));
        }
        EnvelopeFailure::MissingField => event.remove("spruitconfirmed"),
        EnvelopeFailure::NotText => event.set("spruitrun", Kept::NotText),
        EnvelopeFailure::UnknownVersion => event.set_text("spruitcheck", "2-00000000"),
        EnvelopeFailure::WrongCheckValue => event.set_text("id", "reading-8"),
        EnvelopeFailure::WrongForm => event.set_text("specversion", "0.3"),
    }
    event
}

fn other_cloud_event() -> Event {
    Event::with(&[
        ("specversion", "1.0"),
        ("type", "a"),
        ("source", "b"),
        ("id", "c"),
    ])
}

fn missing(run: i64, first: i64, last: i64) -> Finding {
    Finding::Missing {
        run: name(run),
        numbers: Span { first, last },
        or_failed: false,
    }
}

fn given_up(run: i64, first: i64, last: i64) -> Finding {
    Finding::GivenUp {
        run: name(run),
        numbers: Span { first, last },
    }
}

fn not_checked(run: i64, first: i64, last: i64) -> Finding {
    Finding::NotChecked {
        run: name(run),
        numbers: Span { first, last },
    }
}

/// A check with a buffer that it uses for all events. After each event, it looks at what holds at all times.
struct Reader {
    check: Check,
    findings: Vec<Finding>,
    holes: usize,
    runs: usize,
}

impl Reader {
    fn new() -> Self {
        Self {
            check: Check::new(),
            findings: Vec::new(),
            holes: HOLES,
            runs: RUNS,
        }
    }

    fn with_limits(holes: usize, runs: usize) -> Self {
        Self {
            check: Check::with_limits(holes, runs),
            holes,
            runs,
            ..Self::new()
        }
    }

    fn read(&mut self, event: &Event) -> Option<Answer> {
        let answer = self.check.take(&event.envelope(), &mut self.findings);
        self.check_what_always_holds();
        answer
    }

    fn give(&mut self, event: &Numbered) -> Answer {
        let real = event.event();
        assert!(
            matches!(real.envelope(), Envelope::Numbered(_)),
            "{event:?}"
        );
        self.read(&real).unwrap()
    }

    /// Gives an event that is new and brings these findings.
    fn expect(&mut self, event: &Numbered, findings: &[Finding]) {
        assert_eq!(self.give(event), Answer::New, "{event:?}");
        assert_eq!(self.findings, findings, "{event:?}");
    }

    fn held(&self) -> Vec<&HeldRun> {
        self.check.runs.in_order()
    }

    fn run(&self, run: i64) -> &HeldRun {
        let name = name(run);
        let held = self.held().into_iter().find(|held| held.name == name);
        held.unwrap()
    }

    fn holds(&self, run: i64) -> bool {
        let name = name(run);
        self.held().iter().any(|held| held.name == name)
    }

    fn check_what_always_holds(&self) {
        let held = self.held();
        assert!(held.len() <= self.runs, "{} runs", held.len());
        assert!(self.check.runs.storage().1 <= self.runs + RUNS_AT_ONCE - RUNS);
        let names: BTreeSet<_> = held.iter().map(|run| run.name.to_string()).collect();
        assert_eq!(names.len(), held.len(), "a run is held twice");
        for run in held {
            assert!(run.reported() <= run.highest(), "{run:?}");
            assert!(run.first() <= run.highest(), "{run:?}");
            assert!(run.holes().len() <= self.holes, "{run:?}");
            for hole in run.holes() {
                assert!(hole.first <= hole.last, "{run:?}");
                assert!(run.first() <= hole.first, "{run:?}");
                assert!(hole.last <= run.highest(), "{run:?}");
            }
            for [lower, higher] in run.holes().array_windows() {
                // A number that has arrived lies between them.
                assert!(lower.last < higher.first - 1, "{run:?}");
            }
        }
    }
}
