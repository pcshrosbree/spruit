//! What the check counts (CHECK-2).

use super::answer::Answer;

/// The events of each result and of each answer, and the runs that were forgotten. A count stays at its greatest value, which no
/// partition reaches.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub(crate) struct Counts {
    pub(crate) ordinary: u64,
    pub(crate) other_cloud_event: u64,
    pub(crate) failed: u64,
    pub(crate) new: u64,
    pub(crate) came_before: u64,
    pub(crate) cannot_tell: u64,
    pub(crate) forgotten: u64,
}

impl Counts {
    /// The events with a number: each has one of the three answers. If there are none, the silence of the check means nothing.
    pub(crate) fn numbered(&self) -> u64 {
        self.new
            .saturating_add(self.came_before)
            .saturating_add(self.cannot_tell)
    }

    pub(super) fn add_ordinary(&mut self) {
        add(&mut self.ordinary, 1);
    }

    pub(super) fn add_other_cloud_event(&mut self) {
        add(&mut self.other_cloud_event, 1);
    }

    pub(super) fn add_failed(&mut self) {
        add(&mut self.failed, 1);
    }

    pub(super) fn add_answer(&mut self, answer: Answer) {
        let count = match answer {
            Answer::New => &mut self.new,
            Answer::CameBefore => &mut self.came_before,
            Answer::CannotTell => &mut self.cannot_tell,
        };
        add(count, 1);
    }

    pub(super) fn add_forgotten(&mut self, runs: u64) {
        add(&mut self.forgotten, runs);
    }
}

fn add(count: &mut u64, more: u64) {
    *count = count.saturating_add(more);
}
