//! The rules by which the events of a hub become the items of a stream, as a machine: it is told of each event that comes, and says what
//! follows from it. It waits for nothing, and knows nothing of messages, receivers or clocks.

use std::cmp::Ordering;

use super::hub::Place;
use crate::Timestamp;
use crate::event::position::EventPosition;
#[cfg(feature = "storage")]
use crate::partition::known_events::PassedOver;
use crate::partition::known_events::{KnownEvent, KnownEvents, LowestAndHighest};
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
    /// Before anything else comes out for this event, it has to be known what the jump means.
    pub(crate) jump: Option<Jump>,
    /// The stream goes past an event that the read knows of. This comes last, right before the event, and there is no jump then.
    pub(crate) known_missing: Option<Gap>,
    pub(crate) then: Then,
}

impl Outcome {
    /// Nothing comes before it.
    pub(super) fn only(then: Then) -> Self {
        Self {
            gap: None,
            jump: None,
            known_missing: None,
            then,
        }
    }
}

impl Awaited {
    fn is_up_to_the_unreadable(&self, number: i64) -> bool {
        (self.unreadable.as_ref()).is_some_and(|newest| number <= newest.position.sequence_number)
    }

    /// Whether this number is greater than each that is awaited.
    fn is_past(&self, number: i64) -> bool {
        let awaited = [&self.reference, &self.unreadable].into_iter().flatten();
        awaited
            .map(|event| event.position.sequence_number)
            .all(|awaited| awaited < number)
    }
}

/// A step of more than one from the number of the last event to this one. Either there is a hole in the numbers, or the hub has removed
/// events that had not come yet. Only the hub can tell (decision 0163).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Jump {
    /// The number of the last event before it. That can be one that couldn't be read.
    last_number: i64,
    /// What a gap item here has as its last known event. It is from before the jump.
    last_known: Option<EventPosition>,
    pub(crate) next_found: EventPosition,
}

/// What the hub has said of the jumps among the messages in hand.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Known {
    /// An answer has come that isn't older than those messages.
    Answered {
        /// The greatest oldest number that any answer of this read has had. In one history it never falls, so a lower one lags behind.
        oldest: i64,
    },
    /// Nothing that helps.
    NotProven,
}

impl Jump {
    /// The gap item before the event. `None` if the hub still holds the last event before the jump: then it has removed nothing behind that one.
    /// But if the hub has named an event inside the jump, that one was there and hasn't come, whatever the oldest number is (decision 0191, point 4). `named` is what it had
    /// named before the answer that settles the jump, as far as it was still to come.
    pub(crate) fn gap(self, known: Known, named: LowestAndHighest) -> Option<Gap> {
        let is_inside = |named: KnownEvent| {
            self.last_number < named.number() && named.number() < self.next_found.sequence_number
        };
        let reason = match known {
            Known::Answered { oldest } => {
                if oldest <= self.last_number && !named.events().any(is_inside) {
                    return None;
                }
                GapReason::LivePositionMissing
            }
            Known::NotProven => GapReason::LiveContinuityUnproven,
        };
        Some(self.item(reason))
    }

    /// The gap item for another event under the number of the one behind the jump. The hub has named it only as it was asked what the jump means, or this item would be
    /// here instead of the jump. No item for the jump covers that event.
    pub(crate) fn known_missing(self, named: LowestAndHighest) -> Option<Gap> {
        named
            .has_another_than(self.next_found)
            .then(|| self.item(GapReason::KnownEventMissing))
    }

    fn item(self, reason: GapReason) -> Gap {
        Gap {
            reason,
            last_known: self.last_known,
            next_found: Some(self.next_found),
        }
    }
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
    /// The read ends: the hub has another event under the number of this one, which the checkpoint names or which came before a break (ITEM-18,
    /// "A mismatch").
    Mismatch(Reference),
    /// The read ends: after a break, something else has come than this event, and nobody can say what that means.
    NotTheSame(EventPosition),
}

/// See the module.
#[derive(Debug)]
pub(crate) struct LiveSteps {
    /// The event with which the first one that comes is compared. `None` once that has happened.
    expected: Option<(Reference, Side)>,
    /// The last event that the program has had, in this read or before it.
    last_had: Option<EventPosition>,
    /// The event behind which the read begins, whether the program has had it or not.
    begins_behind: Option<EventPosition>,
    /// The number of the last event that has come. One that can't be read counts like any other (ITEM-18, "An unreadable event").
    last_number: Option<i64>,
    /// If the stream goes past one of these without it, a gap item says so. What the hub names while this read is open isn't here: a jump over that means a lost place.
    known: KnownEvents,
    /// The same from before the event with which the place was lost, until it is taken.
    #[cfg(feature = "storage")]
    known_before_the_loss: Option<KnownEvents>,
    /// After a break, until it is known where the read stands.
    awaited: Option<Awaited>,
    /// Nothing had come before the break, and the start is made again. The event of the checkpoint has to come back then as well.
    starts_again: bool,
    absence: Absence,
}

/// What it means if an event that is compared with the next one doesn't come (decision 0166). If it does come, it is compared all the same.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Absence {
    /// The place is lost.
    Loses,
    /// Nothing: the hub has named that event as its newest one. If the next event has not the number right behind it, that is a jump. This holds for the
    /// receiver that is open.
    IsNoMatter,
    /// Nothing either: a gap item has said that all has gone up to the next event, whichever that is. This lasts until that one comes.
    IsCovered,
}

/// What has to come back after the hub was opened again, before anything new counts (invariant 4).
#[derive(Debug)]
struct Awaited {
    /// The last event that the read has given, or the one behind which it began. `None` if there is none, or once it is back.
    reference: Option<Reference>,
    /// The newest event behind it that couldn't be read, and was reported. `None` if there is none.
    unreadable: Option<Reference>,
    /// No event had come out before the break. So the hub was asked for that one itself.
    is_alone: bool,
    /// The number of the last event that the new receiver has given.
    before: Option<i64>,
}

impl LiveSteps {
    pub(crate) fn new(start: LiveStart) -> Self {
        let (expected, last_had, begins_behind) = match start {
            LiveStart::Earliest => (None, None, None),
            LiveStart::Event { event, side } => {
                // Only an event that the program has had gives a merge time (MERGE-3).
                let was_had = matches!(
                    side,
                    Side::After {
                        merge_time: Some(_)
                    }
                );
                let last_had = was_had.then_some(event.position);
                let begins_behind = last_known(&event, side);
                (Some((event, side)), last_had, begins_behind)
            }
        };
        Self {
            expected,
            last_had,
            begins_behind,
            last_number: None,
            known: KnownEvents::default(),
            #[cfg(feature = "storage")]
            known_before_the_loss: None,
            awaited: None,
            starts_again: false,
            absence: Absence::Loses,
        }
    }

    /// The read knows this event from its start.
    #[cfg(any(test, feature = "storage"))]
    pub(crate) fn remembers(&mut self, event: KnownEvent) {
        self.known.is_from_the_start(event);
    }

    /// The same at a start at a time, for events from before that time.
    #[cfg(feature = "storage")]
    pub(crate) fn are_passed_over(&mut self, events: PassedOver) {
        self.known.are_passed_over(events);
    }

    /// Whoever has this read opened knows of these.
    #[cfg(feature = "storage")]
    pub(crate) fn remembers_all(&mut self, known: KnownEvents) {
        self.known = known;
    }

    /// The files have this event, as a look has shown.
    #[cfg(feature = "storage")]
    pub(crate) fn has_seen_in_the_files(&mut self, event: KnownEvent) {
        self.known.is_in_the_files(event);
    }

    #[cfg(feature = "storage")]
    pub(crate) fn known(&self) -> KnownEvents {
        self.known
    }

    /// The events that the read knew of before the last one came, if the place was lost with that one.
    #[cfg(feature = "storage")]
    pub(crate) fn take_known_before_the_loss(&mut self) -> Option<KnownEvents> {
        self.known_before_the_loss.take()
    }

    /// The number of the last event that has come, also if it couldn't be read.
    #[cfg(feature = "storage")]
    pub(crate) fn last_number(&self) -> Option<i64> {
        self.last_number
    }

    /// The hub is opened again, and one of these is there. Until they have come back, no event is a new one.
    pub(crate) fn is_opened_again(
        &mut self,
        reference: Option<Reference>,
        unreadable: Option<Reference>,
    ) {
        self.awaited = Some(Awaited {
            is_alone: reference.is_none(),
            reference,
            unreadable,
            before: None,
        });
        self.compares_anew();
    }

    /// The hub is opened again at the start, since nothing had come.
    pub(crate) fn starts_again(&mut self) {
        self.starts_again = true;
        self.compares_anew();
    }

    fn compares_anew(&mut self) {
        if self.absence == Absence::IsNoMatter {
            self.absence = Absence::Loses;
        }
    }

    /// The hub has named the last event as its newest one. So nothing is missing behind that, also if the hub no longer holds it.
    pub(crate) fn is_confirmed(&mut self) {
        if self.absence == Absence::Loses {
            self.absence = Absence::IsNoMatter;
        }
    }

    /// All that the hub has named has gone. This is the gap item for it. It covers everything up to the next event.
    pub(crate) fn everything_has_gone(&mut self) -> Gap {
        self.absence = Absence::IsCovered;
        Gap {
            reason: GapReason::LivePositionMissing,
            last_known: self.last_known(),
            next_found: None,
        }
    }

    /// Whether something has to come back after a break.
    pub(crate) fn looks_for_its_place(&self) -> bool {
        let awaits = self.awaited.is_some() || (self.starts_again && self.expected.is_some());
        awaits && self.absence == Absence::Loses
    }

    /// Whether the next event is compared with one from before a break.
    pub(crate) fn has_been_opened_again(&self) -> bool {
        self.awaited.is_some()
    }

    /// The event of the checkpoint, if it still has to come out.
    pub(crate) fn is_due(&self) -> bool {
        matches!(self.expected, Some((_, Side::At)))
    }

    /// Whether the next event is compared with one that the read knows. It may not come out then.
    pub(crate) fn compares(&self) -> bool {
        self.expected.is_some() || self.awaited.is_some()
    }

    /// Whether an event has come that has a place in the partition.
    pub(crate) fn has_met_an_event(&self) -> bool {
        self.last_number.is_some()
    }

    /// The next event has come. `named` is what the hub has named while this read was open, as far as it was still to come.
    pub(crate) fn comes(&mut self, event: Arrival<'_>, named: LowestAndHighest) -> Outcome {
        let number = event.position.sequence_number;
        let last_known = self.last_known();
        // What is missing in front of the first event is for the rules of the start to say (ITEM-19).
        let has_a_reference = self.last_number.is_some() || self.expected.is_some();
        let mut gap = None;
        if let Some(awaited) = self.awaited.take() {
            let (before, then) = self.comes_after_a_break(awaited, event);
            if let Some(then) = then {
                return Outcome {
                    gap: before,
                    ..Outcome::only(then)
                };
            }
            gap = before;
        } else if self.last_number.is_some_and(|last| number <= last) {
            return Outcome::only(Then::NotRising);
        }
        let is_behind = (self.expected.as_ref())
            .map(|(expected, _)| expected.position.sequence_number)
            .filter(|&expected| expected < number && self.absence == Absence::IsNoMatter);
        // What was before the event is lost further down.
        let last_number = self.last_number.or(is_behind);
        self.last_number = Some(number);
        if let Some((expected, side)) = self.expected.take() {
            // Nothing had come before a break, so nothing is awaited here.
            let (before, then) =
                if self.absence != Absence::Loses && number > expected.position.sequence_number {
                    (None, None)
                } else {
                    compared(expected, side, event)
                };
            if let Some(then) = then {
                return Outcome {
                    gap: before,
                    ..Outcome::only(then)
                };
            }
            gap = before;
        }
        // An item for a break covers what is between its bounds, and none but `known-event-missing` another event under the number of the next one.
        let has_lost_its_place =
            gap.is_some_and(|gap| gap.reason == GapReason::LivePositionMissing);
        let is_covered = self.absence == Absence::IsCovered || has_lost_its_place;
        #[cfg(feature = "storage")]
        {
            self.known_before_the_loss = has_lost_its_place.then_some(self.known);
        }
        let passed = self.known.passes(event.position);
        let passes_one = has_a_reference && (passed.another || passed.lower && !is_covered);
        let is_missing = passes_one || has_a_reference && named.has_another_than(event.position);
        // The item for the known event covers the jump, so nobody has to explain that.
        let jump = last_number
            .filter(|_| !is_missing)
            .and_then(|last_number| self.jump_to(last_number, event.position));
        let known_missing = is_missing.then_some(Gap {
            reason: GapReason::KnownEventMissing,
            last_known,
            next_found: Some(event.position),
        });
        self.absence = Absence::Loses;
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
        Outcome {
            gap,
            jump,
            known_missing,
            then,
        }
    }

    /// The jump from this number to this event. Before the first event that comes, there is one only behind a checkpoint's event that the hub has confirmed.
    /// Otherwise the comparison with that event has its own gap item.
    fn jump_to(&self, last_number: i64, event: EventPosition) -> Option<Jump> {
        let is_next = last_number.checked_add(1) == Some(event.sequence_number);
        (!is_next && self.absence != Absence::IsCovered).then(|| Jump {
            last_number,
            last_known: self.last_known(),
            next_found: event,
        })
    }

    /// Compares an event with what has to come back. This is the gap item that comes first, and what follows. The second is `None` if the event is new:
    /// the hub no longer holds the last one (ITEM-18, "A lost place").
    fn comes_after_a_break(
        &mut self,
        mut awaited: Awaited,
        event: Arrival<'_>,
    ) -> (Option<Gap>, Option<Then>) {
        let number = event.position.sequence_number;
        if awaited.before.is_some_and(|before| number <= before) {
            return (None, Some(Then::NotRising));
        }
        awaited.before = Some(number);
        if self.absence != Absence::Loses && awaited.is_past(number) {
            return (None, None);
        }
        let Some(reference) = awaited.reference.take() else {
            let alone = (awaited.unreadable.as_ref()).filter(|_| awaited.is_alone);
            return match alone.map(|newest| number.cmp(&newest.position.sequence_number)) {
                Some(Ordering::Less) => (None, Some(Then::NotRising)),
                Some(Ordering::Greater) => (Some(self.has_lost_its_place(event.position)), None),
                Some(Ordering::Equal) | None => self.comes_among_the_unreadable(awaited, event),
            };
        };
        match number.cmp(&reference.position.sequence_number) {
            Ordering::Less => (None, Some(Then::NotRising)),
            Ordering::Equal if event.position != reference.position => {
                self.is_another_history(reference)
            }
            // What follows from a probable match with the hub itself is open (ITEM-18).
            Ordering::Equal if event.offset != reference.offset => {
                (None, Some(Then::NotTheSame(reference.position)))
            }
            Ordering::Equal => {
                self.awaited = Some(awaited).filter(|awaited| awaited.unreadable.is_some());
                (None, Some(Then::PassOver))
            }
            // The last one has gone. All behind it up to the newest unreadable one was reported.
            Ordering::Greater if awaited.is_up_to_the_unreadable(number) => {
                self.comes_among_the_unreadable(awaited, event)
            }
            Ordering::Greater => (Some(self.has_lost_its_place(event.position)), None),
        }
    }

    /// The hub holds nothing of what has to come back, and goes on with this event. This is the gap item for that (ITEM-18, "A lost place").
    fn has_lost_its_place(&mut self, next: EventPosition) -> Gap {
        // The item covers this step, so there is no jump.
        self.last_number = None;
        Gap {
            reason: GapReason::LivePositionMissing,
            last_known: self.last_known(),
            next_found: Some(next),
        }
    }

    /// The events between the last one and the newest that couldn't be read were all reported. That newest one is a place as good as the last event: if
    /// it is back as it was, nothing is missing. The ones before it say nothing.
    fn comes_among_the_unreadable(
        &mut self,
        mut awaited: Awaited,
        event: Arrival<'_>,
    ) -> (Option<Gap>, Option<Then>) {
        let Some(newest) = awaited.unreadable.take() else {
            return (None, Some(Then::NotTheSame(event.position)));
        };
        let number = event.position.sequence_number;
        let then = match number.cmp(&newest.position.sequence_number) {
            Ordering::Less if !event.is_readable => {
                awaited.unreadable = Some(newest);
                self.awaited = Some(awaited);
                Then::PassOver
            }
            Ordering::Equal if event.position != newest.position => {
                return self.is_another_history(newest);
            }
            Ordering::Equal if !event.is_readable && event.offset == newest.offset => {
                Then::PassOver
            }
            Ordering::Less | Ordering::Equal | Ordering::Greater => {
                Then::NotTheSame(newest.position)
            }
        };
        (None, Some(then))
    }

    /// The hub has another event under the number of this one (ITEM-18, "A mismatch").
    fn is_another_history(&self, known: Reference) -> (Option<Gap>, Option<Then>) {
        let gap = Gap {
            reason: GapReason::PositionMismatch,
            last_known: self.last_known(),
            next_found: None,
        };
        (Some(gap), Some(Then::Mismatch(known)))
    }

    /// What a gap item has as its last known event.
    fn last_known(&self) -> Option<EventPosition> {
        self.last_had.or(self.begins_behind)
    }

    /// An event has come whose number, time or offset can't be used, so the read ends. This is the gap item before the error, if one
    /// is due: the hub has gone past the event of the checkpoint, or past the last one before a break (ITEM-16, ITEM-18).
    pub(crate) fn cannot_be_placed(
        &mut self,
        number: Option<i64>,
        enqueued_time: Option<Timestamp>,
    ) -> Option<Gap> {
        let number = number.filter(|_| self.absence == Absence::Loses)?;
        let last_known = if let Some((expected, side)) = self.expected.take() {
            (number > expected.position.sequence_number).then(|| last_known(&expected, side))
        } else {
            let awaited = self.awaited.take()?;
            let last = if awaited.is_alone {
                awaited.unreadable.as_ref()
            } else {
                awaited.reference.as_ref()
            };
            let last = last?.position.sequence_number;
            (number > last && !awaited.is_up_to_the_unreadable(number)).then(|| self.last_known())
        }?;
        Some(Gap {
            reason: GapReason::LivePositionMissing,
            last_known,
            next_found: enqueued_time.map(|enqueued_time| EventPosition {
                sequence_number: number,
                enqueued_time,
            }),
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
