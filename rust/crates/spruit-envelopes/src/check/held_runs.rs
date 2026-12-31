//! The runs that the check holds.

use std::cmp::Reverse;

use super::held_run::HeldRun;
use super::holes::HOLES;
use super::report::Report;
use crate::RunName;
use crate::ended;

/// How many runs are held after each event (CHECK-6).
const RUNS: usize = 100;

/// How many runs one event can bring: its own, and those that it names.
const RUNS_OF_AN_EVENT: usize = ended::RUNS + 1;

/// The runs, in no order that counts.
///
/// It is a plain list, and a run is found by going through it. Strangers choose the names, and no choice makes this slower than the full
/// list, which is short. The search begins at the end, since the newest run is most often the one.
#[derive(Debug)]
pub(super) struct HeldRuns {
    runs: Vec<HeldRun>,
    /// How many events runs have had so far. An event also counts for each run that it names. No partition reaches the greatest value.
    events: u64,
    holes_limit: usize,
    runs_limit: usize,
}

impl HeldRuns {
    pub(super) fn new() -> Self {
        Self {
            runs: Vec::new(),
            events: 0,
            holes_limit: HOLES,
            runs_limit: RUNS,
        }
    }

    /// For the shared lists, most of which have lower limits. There is no place for more than 16 holes.
    #[cfg(test)]
    pub(super) fn with_limits(holes: usize, runs: usize) -> Self {
        Self {
            holes_limit: holes.clamp(1, HOLES),
            runs_limit: runs,
            ..Self::new()
        }
    }

    /// Whether the run is held, and an event with number 1 has arrived in it.
    pub(super) fn has_first_event(&self, name: RunName) -> bool {
        let mut runs = self.runs.iter().rev();
        runs.any(|run| run.name == name && run.has_first_event)
    }

    /// Lets `change` see the run that the report is about, as the one that had the latest event, and then keeps its holes to the limit.
    ///
    /// If the run isn't held, it is taken in first, and its numbers up to `unknown` are *not checked*. There can then be more runs than the
    /// limit, until [`Self::forget_all_but`] is called.
    pub(super) fn reach<T>(
        &mut self,
        name: RunName,
        unknown: i64,
        report: &mut Report<'_>,
        change: impl FnOnce(&mut HeldRun, &mut Report<'_>) -> T,
    ) -> T {
        self.events = self.events.saturating_add(1);
        let run = if let Some(run) = self.runs.iter_mut().rev().find(|run| run.name == name) {
            run
        } else {
            make_room(&mut self.runs, self.runs_limit);
            self.runs.push_mut(HeldRun::unknown_up_to(unknown, report))
        };
        run.last_event = self.events;
        let result = change(run, report);
        run.keep_to(self.holes_limit, report);
        result
    }

    /// Forgets runs until no more than the limit are left, and says how many it forgot. A closed run goes before an open one, and then the one
    /// whose last event lies furthest back. The run with this name always stays.
    pub(super) fn forget_all_but(&mut self, own: RunName) -> u64 {
        let mut forgotten = 0_u64;
        while self.runs.len() > self.runs_limit {
            let runs = self.runs.iter().enumerate();
            let others = runs.filter(|(_, run)| run.name != own);
            let next = others.min_by_key(|(_, run)| (Reverse(run.is_closed), run.last_event));
            let Some((index, _)) = next else {
                // Only the event's own run is left. A limit of 100 is never exceeded by one run, so only a test with a limit of 0 gets here.
                break;
            };
            // The last one of the list takes its place, so that the others needn't move. If it is the last one itself, it is gone. With a limit
            // of 100, it never is: the last one came with this event, as nine at most did. So more than 90 others had their last event before it.
            let last = self.runs.pop();
            if let (Some(place), Some(last)) = (self.runs.get_mut(index), last) {
                *place = last;
            }
            forgotten = forgotten.saturating_add(1);
        }
        forgotten
    }
}

/// Makes room for one more run if there is none. The memory doubles, and stops at what an event can need at most.
fn make_room(runs: &mut Vec<HeldRun>, limit: usize) {
    if runs.len() < runs.capacity() {
        return;
    }
    let left = limit
        .saturating_add(RUNS_OF_AN_EVENT)
        .saturating_sub(runs.len());
    runs.reserve_exact(runs.len().clamp(1, left.max(1)));
}

#[cfg(test)]
impl HeldRuns {
    /// The runs in the order in which they last had an event.
    pub(super) fn in_order(&self) -> Vec<&HeldRun> {
        let mut runs: Vec<_> = self.runs.iter().collect();
        runs.sort_by_key(|run| run.last_event);
        runs
    }

    /// Where the runs stand on the heap, and for how many there is room. This is all of the heap that a check uses.
    pub(super) fn storage(&self) -> (*const HeldRun, usize) {
        (self.runs.as_ptr(), self.runs.capacity())
    }
}
