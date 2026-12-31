//! Where the findings about one run go.

use super::finding::Finding;
use crate::RunName;
use crate::span::Span;

/// Puts the run's name on each finding, and the remark that a missing event may be one that failed.
pub(super) struct Report<'f> {
    run: RunName,
    has_failed: bool,
    findings: &'f mut Vec<Finding>,
}

impl<'f> Report<'f> {
    pub(super) fn new(run: RunName, has_failed: bool, findings: &'f mut Vec<Finding>) -> Self {
        Self {
            run,
            has_failed,
            findings,
        }
    }

    pub(super) fn run(&self) -> RunName {
        self.run
    }

    pub(super) fn missing(&mut self, numbers: Span) {
        self.findings.push(Finding::Missing {
            run: self.run,
            numbers,
            or_failed: self.has_failed,
        });
    }

    pub(super) fn given_up(&mut self, numbers: Span) {
        let run = self.run;
        self.findings.push(Finding::GivenUp { run, numbers });
    }

    pub(super) fn not_checked(&mut self, numbers: Span) {
        let run = self.run;
        self.findings.push(Finding::NotChecked { run, numbers });
    }
}
