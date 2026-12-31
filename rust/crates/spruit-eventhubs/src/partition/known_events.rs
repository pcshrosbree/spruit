//! The events that a read of files and hub knows of and hasn't given (ITEM-18, "The remembered event", decision 0187, point 6). The stream may not go past one of them
//! without a word.
//!
//! There are six at most: one from the start, one that a check has found, and two each of those that switches have brought and that the hub has only named. Each way
//! stands for itself, so none pushes one of another out.

use super::join::{Known, Remembered};
use crate::event::position::EventPosition;

/// An event, and why it can't be used, if it can't. `F` is that error.
#[derive(Debug)]
struct Place<F> {
    event: Remembered,
    fault: Option<F>,
}

impl<F> Default for Place<F> {
    fn default() -> Self {
        Self {
            event: Remembered::default(),
            fault: None,
        }
    }
}

impl<F> Place<F> {
    fn is(&mut self, event: Known, fault: Option<F>) {
        *self = Self {
            event: Remembered::of(event),
            fault,
        };
    }

    /// If there is one already, the lower of the two stays. This gives the other one, unless it has the same number.
    fn is_the_lower(&mut self, event: Known, fault: Option<F>) -> Option<Self> {
        let mut other = Self::default();
        other.is(event, fault);
        let known = self.event.known();
        if known.is_none_or(|known| known.number() > event.number()) {
            std::mem::swap(self, &mut other);
        }
        let is_another = known.is_some_and(|known| known.number() != event.number());
        is_another.then_some(other)
    }
}

/// See the module.
#[derive(Debug)]
pub(super) struct KnownEvents<F> {
    /// The first event of the source in which the read did not begin.
    from_the_start: Place<F>,
    /// From the hub, by a check at the end of the files.
    found: Place<F>,
    /// From the hub, at a switch after a stall that the read gave up. Of several, this is the lowest.
    brought: Place<F>,
    /// And this is the highest, if there are two.
    brought_last: Place<F>,
    /// The hub has only named it as its newest one. That is for the files alone. Of several, this is the lowest.
    named: Place<F>,
    /// And this is the highest.
    named_last: Place<F>,
}

impl<F> Default for KnownEvents<F> {
    fn default() -> Self {
        Self {
            from_the_start: Place::default(),
            found: Place::default(),
            brought: Place::default(),
            brought_last: Place::default(),
            named: Place::default(),
            named_last: Place::default(),
        }
    }
}

impl<F> KnownEvents<F> {
    pub(super) fn is_from_the_start(&mut self, event: Known, fault: Option<F>) {
        self.from_the_start.is(event, fault);
    }

    pub(super) fn is_found(&mut self, event: Known, fault: Option<F>) {
        self.found.is(event, fault);
    }

    pub(super) fn is_brought(&mut self, event: Known, fault: Option<F>) {
        if !self.brought.event.is_ahead() {
            self.brought = std::mem::take(&mut self.brought_last);
        }
        if let Some(other) = self.brought.is_the_lower(event, fault) {
            let number = |place: &Place<F>| place.event.known().map(Known::number);
            if number(&self.brought_last) < number(&other) {
                self.brought_last = other;
            }
        }
    }

    /// The hub can still have what is before it, so this holds back no check.
    pub(super) fn is_named(&mut self, event: EventPosition) {
        self.named.is_the_lower(Known::Event(event), None);
        let last = self.named_last.event.known();
        if last.is_none_or(|last| last.number() < event.sequence_number) {
            self.named_last.is(Known::Event(event), None);
        }
    }

    /// The hub has another history than the files, so none of its events means anything here (ITEM-18, "A mismatch").
    pub(super) fn are_forgotten(&mut self) {
        *self = Self::default();
    }

    /// Whether the hub has given a later event in place of the one that it was asked for, in a check or at a switch. Until the files have come to it, no other check is made:
    /// the hub no longer has what was before it.
    pub(super) fn has_found_one(&self) -> bool {
        [&self.found, &self.brought, &self.brought_last]
            .into_iter()
            .any(|place| place.event.is_ahead())
    }

    /// The one that a check has found, if its time can be used.
    pub(super) fn found(&self) -> Option<EventPosition> {
        self.found.event.event()
    }

    pub(super) fn has_any(&self) -> bool {
        self.places().iter().any(|place| place.event.is_ahead())
    }

    /// Those that the stream may not go past, whatever the hub says of the events before the next one, if their time can be used. Those that the hub has only named aren't
    /// among them: the read of the hub has heard the same answers, and judges a jump by them (decision 0163).
    pub(super) fn events(&self) -> impl Iterator<Item = EventPosition> {
        [
            &self.from_the_start,
            &self.found,
            &self.brought,
            &self.brought_last,
        ]
        .into_iter()
        .filter_map(|place| place.event.event())
    }

    /// Why the one from the start can't be used.
    pub(super) fn fault_from_the_start(&self) -> Option<&F> {
        self.from_the_start.fault.as_ref()
    }

    /// The hub no longer has what was before the next event, and a gap item says so. The stream may go past the hub's own events with that one. `with_the_first` says
    /// whether that holds for the one from the start too: it can be an event of the files.
    pub(super) fn are_covered(&mut self, with_the_first: bool) {
        for place in [&mut self.found, &mut self.brought, &mut self.brought_last] {
            place.event.is_covered();
        }
        if with_the_first {
            self.from_the_start.event.is_covered();
        }
    }

    /// The stream goes on in the hub. The read of it has heard the same, and its own gap item says so if an event is missing there.
    pub(super) fn named_ones_are_the_hubs(&mut self) {
        self.named = Place::default();
        self.named_last = Place::default();
    }

    /// A gap item at the start says what is missing before the first event of the files. The other places have none before that one.
    pub(super) fn named_ones_are_covered(&mut self) {
        self.named.event.is_covered();
        self.named_last.event.is_covered();
    }

    /// The next event of the stream, also if it can't be read. An error has the lowest of those that the stream would go past, and why that one can't be used.
    pub(super) fn meets(&mut self, event: EventPosition) -> Result<(), (Known, Option<F>)> {
        let mut first: Option<(Known, Option<F>)> = None;
        for place in [
            &mut self.from_the_start,
            &mut self.found,
            &mut self.brought,
            &mut self.brought_last,
            &mut self.named,
            &mut self.named_last,
        ] {
            if let Err(missing) = place.event.meets(event)
                && (first.as_ref()).is_none_or(|(known, _)| missing.number() < known.number())
            {
                first = Some((missing, place.fault.take()));
            }
        }
        first.map_or(Ok(()), Err)
    }

    fn places(&self) -> [&Place<F>; 6] {
        [
            &self.from_the_start,
            &self.found,
            &self.brought,
            &self.brought_last,
            &self.named,
            &self.named_last,
        ]
    }
}
