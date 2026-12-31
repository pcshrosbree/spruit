//! A second way to work out the page's rules: with a mark for each single number, and neither ranges nor a number up to which was reported.

use std::collections::BTreeMap;
use std::mem;

use super::{
    Answer, Counts, Finding, Named, Numbered, Reader, Span, given_up, missing, name, not_checked,
};

/// What became of one number.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Mark {
    Arrived,
    /// It hasn't arrived, and no finding has it.
    Open,
    /// It hasn't arrived, and a finding has it.
    Reported,
}

/// What a finding says of one number.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Kind {
    Missing,
    GivenUp,
    NotChecked,
}

#[derive(Debug)]
struct Run {
    name: i64,
    /// Each number from the first one that is judged to the highest that is known of.
    marks: BTreeMap<i64, Mark>,
    highest: i64,
    has_first_event: bool,
    is_closed: bool,
}

/// What one run brings with one event, number by number.
type Found = Vec<(i64, Kind)>;

impl Run {
    fn unknown_up_to(name: i64, highest: i64, found: &mut Found) -> Self {
        found.extend((1..=highest).map(|number| (number, Kind::NotChecked)));
        Self {
            name,
            marks: (1..=highest).map(|n| (n, Mark::Reported)).collect(),
            highest,
            has_first_event: false,
            is_closed: false,
        }
    }

    fn extend_to(&mut self, highest: i64) {
        for number in self.highest + 1..=highest {
            self.marks.insert(number, Mark::Open);
            self.highest = number;
        }
    }

    fn report_up_to(&mut self, last: i64, kind: impl Fn(i64) -> Kind, found: &mut Found) {
        for (number, mark) in self.marks.range_mut(..=last) {
            if *mark == Mark::Open {
                *mark = Mark::Reported;
                found.push((*number, kind(*number)));
            }
        }
    }

    fn arrive(&mut self, event: &Numbered) -> Answer {
        self.has_first_event |= event.number == 1;
        self.is_closed |= event.is_closing;
        self.extend_to(event.number);
        match self.marks.get_mut(&event.number) {
            None => Answer::CannotTell,
            Some(Mark::Arrived) => Answer::CameBefore,
            Some(mark) => {
                *mark = Mark::Arrived;
                Answer::New
            }
        }
    }

    /// The stretches of numbers that haven't arrived.
    fn holes(&self) -> Vec<Span> {
        let mut holes: Vec<Span> = Vec::new();
        for (number, mark) in &self.marks {
            if *mark == Mark::Arrived {
                continue;
            }
            match holes.last_mut() {
                Some(hole) if hole.last + 1 == *number => hole.last = *number,
                _ => holes.push(Span {
                    first: *number,
                    last: *number,
                }),
            }
        }
        holes
    }

    fn keep_to(&mut self, limit: usize, found: &mut Found) {
        while self.holes().len() > limit {
            let lowest = self.holes()[0];
            self.report_up_to(lowest.last, |_| Kind::NotChecked, found);
            self.marks = self.marks.split_off(&(lowest.last + 1));
        }
    }
}

/// The findings about one run: one for as many numbers in a row as there are of one kind.
fn joined(run: i64, found: &Found, has_failed: bool) -> Vec<Finding> {
    let mut spans: Vec<(Span, Kind)> = Vec::new();
    for (number, kind) in found {
        match spans.last_mut() {
            Some((span, last)) if span.last + 1 == *number && last == kind => span.last = *number,
            _ => spans.push((
                Span {
                    first: *number,
                    last: *number,
                },
                *kind,
            )),
        }
    }
    let finding = |(Span { first, last }, kind)| match (kind, missing(run, first, last)) {
        (Kind::Missing, Finding::Missing { run, numbers, .. }) => Finding::Missing {
            run,
            numbers,
            or_failed: has_failed,
        },
        (Kind::GivenUp, _) => given_up(run, first, last),
        (Kind::NotChecked, _) => not_checked(run, first, last),
        (Kind::Missing, other) => panic!("{other:?}"),
    };
    spans.into_iter().map(finding).collect()
}

/// The check, worked out with marks.
#[derive(Debug)]
pub(super) struct Model {
    /// The one whose last event lies furthest back comes first.
    runs: Vec<Run>,
    holes_limit: usize,
    runs_limit: usize,
    pub(super) has_failed: bool,
    pub(super) counts: Counts,
}

impl Model {
    pub(super) fn new(holes_limit: usize, runs_limit: usize) -> Self {
        Self {
            runs: Vec::new(),
            holes_limit,
            runs_limit,
            has_failed: false,
            counts: Counts::default(),
        }
    }

    /// Lets a run have its latest event, and gives what is found about it.
    fn reach<T>(
        &mut self,
        name: i64,
        unknown: i64,
        change: impl FnOnce(&mut Run, &mut Found) -> T,
    ) -> (T, Vec<Finding>) {
        let mut found = Vec::new();
        let runs = mem::take(&mut self.runs).into_iter();
        let (mut own, others) = runs.partition::<Vec<_>, _>(|run| run.name == name);
        self.runs = others;
        let new = || Run::unknown_up_to(name, unknown, &mut found);
        let mut run = own.pop().unwrap_or_else(new);
        let result = change(&mut run, &mut found);
        run.keep_to(self.holes_limit, &mut found);
        self.runs.push(run);
        (result, joined(name, &found, self.has_failed))
    }

    fn name_run(&mut self, named: &Named) -> Vec<Finding> {
        let is_uncertain = |number| {
            let mut ranges = named.uncertain.iter();
            ranges.any(|(first, last)| (*first..=*last).contains(&number))
        };
        let kind = |number| {
            if is_uncertain(number) {
                Kind::GivenUp
            } else {
                Kind::Missing
            }
        };
        let ((), findings) = self.reach(named.run, named.last, |run, found| {
            run.extend_to(named.last);
            run.report_up_to(named.last, kind, found);
        });
        findings
    }

    pub(super) fn give(&mut self, event: &Numbered) -> (Answer, Vec<Finding>) {
        let mut findings = Vec::new();
        let mut own = self.runs.iter().filter(|run| run.name == event.run);
        let is_passed_over = own.any(|run| run.has_first_event);
        if let Some(says) = event.says.as_ref().filter(|_| !is_passed_over) {
            if says.more {
                let run = name(event.run);
                findings.push(Finding::MoreRuns { run });
            }
            for named in &says.named {
                findings.extend(self.name_run(named));
            }
        }
        let (answer, own) = self.reach(event.run, event.number - 1, |run, found| {
            let answer = run.arrive(event);
            run.report_up_to(event.confirmed, |_| Kind::Missing, found);
            answer
        });
        findings.extend(own);
        while self.runs.len() > self.runs_limit {
            let others = || self.runs.iter().filter(|run| run.name != event.run);
            let next = others().find(|run| run.is_closed).or(others().next());
            let next = next.unwrap().name;
            self.runs.retain(|run| run.name != next);
            self.counts.forgotten += 1;
        }
        match answer {
            Answer::New => self.counts.new += 1,
            Answer::CameBefore => self.counts.came_before += 1,
            Answer::CannotTell => self.counts.cannot_tell += 1,
        }
        (answer, findings)
    }

    /// Compares what the check remembers with the marks.
    pub(super) fn compare(&self, reader: &Reader) {
        assert_eq!(reader.check.counts(), self.counts);
        let held = reader.held();
        let names: Vec<_> = held.iter().map(|run| run.name).collect();
        let wanted: Vec<_> = self.runs.iter().map(|run| name(run.name)).collect();
        assert_eq!(names, wanted);
        for (held, run) in held.into_iter().zip(&self.runs) {
            assert_eq!(held.highest(), run.highest, "{run:?}");
            assert_eq!(held.holes(), run.holes(), "{run:?}");
            // All numbers from the first one to the highest have a mark.
            let judged = run.highest - held.first() + 1;
            assert_eq!(judged, run.marks.len() as i64, "{run:?}");
            assert_eq!(held.has_first_event, run.has_first_event, "{run:?}");
            assert_eq!(held.is_closed, run.is_closed, "{run:?}");
            for (number, mark) in &run.marks {
                match mark {
                    Mark::Arrived => {}
                    Mark::Open => assert!(*number > held.reported(), "{number} of {run:?}"),
                    Mark::Reported => assert!(*number <= held.reported(), "{number} of {run:?}"),
                }
            }
        }
    }
}
