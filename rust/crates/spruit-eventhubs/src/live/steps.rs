//! The rules by which the events of a hub become the items of a stream, as a machine: it is told of each event that comes, and says what
//! follows from it. It waits for nothing, and knows nothing of messages, receivers or clocks.

use std::cmp::Ordering;

use super::hub::Place;
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::resume::{Reference, Side};
use crate::partition::{Gap, GapReason};

/// Where a read of the hub begins.
#[derive(Debug)]
pub(crate) enum LiveStart {
    /// With the oldest event that the hub holds.
    Earliest,
    /// From an event that a checkpoint names (ITEM-19).
    Event { event: Reference, side: Side },
}

impl LiveStart {
    /// Where the receiver begins. An event is asked for itself, so that it can be compared (invariant 4).
    pub(crate) fn place(&self) -> Place {
        match self {
            Self::Earliest => Place::Beginning,
            Self::Event { event, .. } => Place::AtNumber(event.position.sequence_number),
        }
    }
}

/// An event that has come, with the fields that are compared. It has no `Debug`: the hub's offset can be any text.
#[derive(Clone, Copy)]
pub(crate) struct Arrival<'e> {
    pub(crate) position: EventPosition,
    pub(crate) offset: &'e str,
    /// Whether the rest of its message can be read (decision 0113).
    pub(crate) is_readable: bool,
}

/// What follows from an event. The gap item comes first.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Outcome {
    pub(crate) gap: Option<Gap>,
    pub(crate) then: Then,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Then {
    /// The event comes out.
    Give,
    /// This stands in its place.
    GiveInstead(Gap),
    /// It is the one behind which the read begins.
    PassOver,
    /// The read ends: its number isn't greater than that of the event before it, or lower than the one that the hub was asked for.
    NotRising,
    /// The read ends: the hub has another event under the number of this one, which the checkpoint names (ITEM-18, "A mismatch").
    Mismatch(Reference),
}

/// See the module.
#[derive(Debug)]
pub(crate) struct LiveSteps {
    /// The event with which the first one that comes is compared. `None` once that has happened.
    expected: Option<(Reference, Side)>,
    /// The last event that the program has had, in this read or before it.
    last_had: Option<EventPosition>,
    /// The number of the last event that has come. One that can't be read counts like any other (ITEM-18, "An unreadable event").
    last_number: Option<i64>,
}

impl LiveSteps {
    pub(crate) fn new(start: LiveStart) -> Self {
        let (expected, last_had) = match start {
            LiveStart::Earliest => (None, None),
            LiveStart::Event { event, side } => {
                // Only an event that the program has had gives a merge time (MERGE-3).
                let was_had = matches!(
                    side,
                    Side::After {
                        merge_time: Some(_)
                    }
                );
                let last_had = was_had.then_some(event.position);
                (Some((event, side)), last_had)
            }
        };
        Self {
            expected,
            last_had,
            last_number: None,
        }
    }

    /// Whether the next event is compared with the one of the checkpoint. It may not come out then.
    pub(crate) fn compares(&self) -> bool {
        self.expected.is_some()
    }

    /// Whether an event has come that has a place in the partition.
    pub(crate) fn has_met_an_event(&self) -> bool {
        self.last_number.is_some()
    }

    /// The next event has come.
    pub(crate) fn comes(&mut self, event: Arrival<'_>) -> Outcome {
        let number = event.position.sequence_number;
        if self.last_number.is_some_and(|last| number <= last) {
            return Outcome {
                gap: None,
                then: Then::NotRising,
            };
        }
        self.last_number = Some(number);
        let mut gap = None;
        if let Some((expected, side)) = self.expected.take() {
            let (before, then) = compared(expected, side, event);
            if let Some(then) = then {
                return Outcome { gap: before, then };
            }
            gap = before;
        }
        let then = if event.is_readable {
            self.last_had = Some(event.position);
            Then::Give
        } else {
            let reason = GapReason::EventUnreadable {
                event: event.position,
            };
            Then::GiveInstead(Gap {
                reason,
                last_known: self.last_had,
                next_found: None,
            })
        };
        Outcome { gap, then }
    }

    /// An event has come whose number, time or offset can't be used, so the read ends. This is the gap item before the error, if one
    /// is due: the hub has gone past the event of the checkpoint (ITEM-16, ITEM-18).
    pub(crate) fn cannot_be_placed(
        &mut self,
        number: Option<i64>,
        enqueued_time: Option<Timestamp>,
    ) -> Option<Gap> {
        let (expected, side) = self.expected.take()?;
        let number = number.filter(|&number| number > expected.position.sequence_number)?;
        let next_found = enqueued_time.map(|enqueued_time| EventPosition {
            sequence_number: number,
            enqueued_time,
        });
        Some(Gap {
            reason: GapReason::LivePositionMissing,
            last_known: last_known(&expected, side),
            next_found,
        })
    }
}

/// Compares the hub's first event with the one that the checkpoint names. This is the gap item that comes first, and what follows. The second
/// is `None` if the read goes on with this event as with any other.
fn compared(expected: Reference, side: Side, event: Arrival<'_>) -> (Option<Gap>, Option<Then>) {
    let last_known = last_known(&expected, side);
    let gap = |reason, next_found| {
        Some(Gap {
            reason,
            last_known,
            next_found,
        })
    };
    let next_found = Some(event.position);
    match (event.position.sequence_number).cmp(&expected.position.sequence_number) {
        Ordering::Less => (None, Some(Then::NotRising)),
        Ordering::Greater => (gap(GapReason::LivePositionMissing, next_found), None),
        Ordering::Equal if event.position != expected.position => (
            gap(GapReason::PositionMismatch, None),
            Some(Then::Mismatch(expected)),
        ),
        Ordering::Equal => {
            let (next_found, then) = match side {
                // What else the hub has sent already doesn't count, or the item would depend on how the hub divides its events.
                Side::After { .. } => (None, Some(Then::PassOver)),
                Side::At => (next_found, None),
            };
            let is_proven = event.offset == expected.offset;
            let unproven = gap(GapReason::PositionUnproven, next_found);
            (unproven.filter(|_| !is_proven), then)
        }
    }
}

/// What a gap item at the beginning of the read has as its last known event: that of the checkpoint, if it isn't still to come (ITEM-16).
fn last_known(expected: &Reference, side: Side) -> Option<EventPosition> {
    match side {
        Side::After { .. } => Some(expected.position),
        Side::At => None,
    }
}
