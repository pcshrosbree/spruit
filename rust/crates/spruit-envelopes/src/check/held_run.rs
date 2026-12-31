//! What the check remembers of one run (CHECK-3).

use super::answer::Answer;
use super::holes::Holes;
use super::report::Report;
use crate::RunName;
use crate::span::Span;

/// A run that the check holds. Nothing here is a text of an event: a run is known by its name alone.
#[derive(Debug)]
pub(super) struct HeldRun {
    pub(super) name: RunName,
    /// The lowest number that is still judged.
    first: i64,
    /// The highest number that is known of. All numbers from the first one to this one have arrived or are in a hole.
    highest: i64,
    holes: Holes,
    /// Each number of a hole up to here was in a finding, and none above it was. It is never above the highest number.
    reported: i64,
    /// Whether an event with number 1 has arrived.
    pub(super) has_first_event: bool,
    pub(super) is_closed: bool,
    /// When the run had its last event, on a count that goes up with each event of a run.
    pub(super) last_event: u64,
}

impl HeldRun {
    /// A run that is taken in. Nobody knows what became of the numbers up to `highest`, if there are any. So they are *not checked*.
    pub(super) fn unknown_up_to(highest: i64, report: &mut Report<'_>) -> Self {
        let mut holes = Holes::new();
        if let Some(unknown) = Span::new(1, highest) {
            holes.append(unknown);
            report.not_checked(unknown);
        }
        Self {
            name: report.run(),
            first: 1,
            highest,
            holes,
            reported: highest,
            has_first_event: false,
            is_closed: false,
            last_event: 0,
        }
    }

    /// Notes that an event with this number has arrived.
    pub(super) fn arrive(&mut self, number: i64, is_closing: bool) -> Answer {
        self.has_first_event |= number == 1;
        self.is_closed |= is_closing;
        if number > self.highest {
            // Above another number, so there is one before it.
            self.extend_to(number.saturating_sub(1));
            self.highest = number;
            Answer::New
        } else if self.holes.fill(number) {
            Answer::New
        } else if number < self.first {
            Answer::CannotTell
        } else {
            Answer::CameBefore
        }
    }

    /// Notes that the run has numbers up to this one. Those that were not known of are a hole.
    pub(super) fn extend_to(&mut self, highest: i64) {
        if highest > self.highest {
            self.holes.append(Span {
                // Below another number, so there is a next one.
                first: self.highest.saturating_add(1),
                last: highest,
            });
            self.highest = highest;
        }
    }

    /// Reports each number of a hole up to this one that wasn't reported yet: as given up if it is one of the uncertain ones, which rise, and
    /// as missing otherwise.
    pub(super) fn report_up_to(
        &mut self,
        last: i64,
        uncertain: impl IntoIterator<Item = Span>,
        report: &mut Report<'_>,
    ) {
        if last <= self.reported {
            return;
        }
        let mut uncertain = uncertain.into_iter().peekable();
        for hole in self.holes.as_slice() {
            let mut rest = self.unreported(*hole, last);
            while let Some(numbers) = rest {
                // Later holes lie higher, so they don't need this one either.
                if uncertain
                    .next_if(|range| range.last < numbers.first)
                    .is_some()
                {
                    continue;
                }
                let range = uncertain.peek().copied();
                let Some(range) = range.filter(|range| range.first <= numbers.last) else {
                    report.missing(numbers);
                    break;
                };
                let (known, _) = numbers.without(range.first.max(numbers.first));
                if let Some(known) = known {
                    report.missing(known);
                }
                report.given_up(Span {
                    first: range.first.max(numbers.first),
                    last: range.last.min(numbers.last),
                });
                (_, rest) = numbers.without(range.last.min(numbers.last));
            }
        }
        self.reported = last;
    }

    /// Gives up the lowest hole if the run has more than the limit. An event brings one too many at most.
    pub(super) fn keep_to(&mut self, limit: usize, report: &mut Report<'_>) {
        let Some(hole) = self.holes.remove_lowest_above(limit) else {
            return;
        };
        if let Some(numbers) = self.unreported(hole, hole.last) {
            report.not_checked(numbers);
        }
        // Another hole lies above this one, so there is a next number.
        self.first = hole.last.saturating_add(1);
    }

    /// The numbers of a hole up to `last` that are above those that were reported.
    fn unreported(&self, hole: Span, last: i64) -> Option<Span> {
        // If the greatest number was reported, there is no next one. But then `last` is lower, and there is nothing left.
        let next = self.reported.saturating_add(1);
        Span::new(hole.first.max(next), hole.last.min(last))
    }
}

#[cfg(test)]
impl HeldRun {
    pub(super) fn first(&self) -> i64 {
        self.first
    }

    pub(super) fn highest(&self) -> i64 {
        self.highest
    }

    pub(super) fn reported(&self) -> i64 {
        self.reported
    }

    pub(super) fn holes(&self) -> &[Span] {
        self.holes.as_slice()
    }
}
