//! The check for missing and repeated events of one partition ([the page on the check], CHECK-1 to CHECK-10).
//!
//! It leans only on what the reader of the fields gives: an [`Envelope`], and the names and numbers in it. It reads no clock and does no input
//! or output.
//!
//! [the page on the check]: https://github.com/pcshrosbree/spruit/blob/main/spec/check.md

mod answer;
mod counts;
mod finding;
mod held_run;
mod held_runs;
mod holes;
#[cfg(test)]
mod repeats;
mod report;

use crate::ended::Statement;
use crate::{Envelope, NumberedEvent};
use answer::Answer;
use counts::Counts;
use finding::Finding;
use held_runs::HeldRuns;
use report::Report;

/// What a reader learns from the numbers of the events of one partition. Give it each event that the read brings, in the read's order.
///
/// It takes no event away. Its memory has a fixed bound, and so has the work for one event, whatever strangers write into events.
#[derive(Debug)]
pub(crate) struct Check {
    runs: HeldRuns,
    /// Whether an event has failed since the check began. It may have been any event, so from then on each missing one may be it.
    has_failed: bool,
    counts: Counts,
}

impl Check {
    pub(crate) fn new() -> Self {
        Self::with(HeldRuns::new())
    }

    /// With limits of the test's own, since most of the shared lists have lower ones. A run keeps 1 hole at least, and 16 at most.
    #[cfg(test)]
    pub(crate) fn with_limits(holes: usize, runs: usize) -> Self {
        Self::with(HeldRuns::with_limits(holes, runs))
    }

    fn with(runs: HeldRuns) -> Self {
        Self {
            runs,
            has_failed: false,
            counts: Counts::default(),
        }
    }

    /// What the check has counted since it began.
    pub(crate) fn counts(&self) -> Counts {
        self.counts
    }

    /// Takes the next event, and says whether its number came before. There is no answer for an event without a number that can be used.
    ///
    /// Afterwards, `findings` has what this event brings, in the order of the page, and nothing of an earlier event. The findings stand
    /// before the event.
    ///
    /// # Allocations
    ///
    /// None, but for the growth of `findings` if the event brings more than any before it, and that of the check's own memory if it has to
    /// hold more runs at once than ever before. So use one buffer for all events.
    pub(crate) fn take(
        &mut self,
        envelope: &Envelope<'_>,
        findings: &mut Vec<Finding>,
    ) -> Option<Answer> {
        self.take_known(envelope, false, findings)
    }

    /// As [`Self::take`], for a caller that knows whether another event with this run and number was delivered. That is a finding, which
    /// stands behind those on earlier runs and before those on the event's own run (CHECK-8).
    fn take_known(
        &mut self,
        envelope: &Envelope<'_>,
        is_used_twice: bool,
        findings: &mut Vec<Finding>,
    ) -> Option<Answer> {
        findings.clear();
        match envelope {
            Envelope::Ordinary => self.counts.add_ordinary(),
            Envelope::OtherCloudEvent(_) => self.counts.add_other_cloud_event(),
            Envelope::Failed(reason) => {
                self.has_failed = true;
                self.counts.add_failed();
                findings.push(Finding::CannotTell(*reason));
            }
            Envelope::Numbered(event) => {
                let answer = self.take_numbered(event, is_used_twice, findings);
                self.counts.add_answer(answer);
                return Some(answer);
            }
        }
        None
    }

    fn take_numbered(
        &mut self,
        event: &NumberedEvent<'_>,
        is_used_twice: bool,
        findings: &mut Vec<Finding>,
    ) -> Answer {
        let run = event.run;
        if let Some(statement) = event.ended
            && !self.runs.has_first_event(run)
        {
            if statement.has_more() {
                findings.push(Finding::MoreRuns { run });
            }
            self.take_statement(statement, findings);
        }
        if is_used_twice {
            let number = event.number;
            findings.push(Finding::NumberUsedTwice { run, number });
        }
        let mut report = Report::new(run, self.has_failed, findings);
        // No event has the number 0, so there is a number before this one.
        let before = event.number.saturating_sub(1);
        let answer = self.runs.reach(run, before, &mut report, |held, report| {
            let answer = held.arrive(event.number, event.is_closing);
            held.report_up_to(event.confirmed, [], report);
            answer
        });
        self.counts.add_forgotten(self.runs.forget_all_but(run));
        answer
    }

    /// Takes in what the first event of a run says about earlier runs (CHECK-4). The runs are held beyond the limit until the event's own
    /// run is there too.
    fn take_statement(&mut self, statement: Statement<'_>, findings: &mut Vec<Finding>) {
        for ended in statement.runs() {
            let mut report = Report::new(ended.run, self.has_failed, findings);
            self.runs
                .reach(ended.run, ended.last, &mut report, |held, report| {
                    // Both do nothing for a run that has just been taken in: it is reported up to its last number already.
                    held.extend_to(ended.last);
                    held.report_up_to(ended.last, ended.uncertain(), report);
                });
        }
    }
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::cast_possible_wrap,
    clippy::cast_sign_loss,
    reason = "a test reports failure by panicking"
)]
mod tests;
