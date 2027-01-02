//! The events that a read knows of and hasn't given (ITEM-18, "The remembered event", decisions 0187, point 6, and 0191). If the stream goes past one of them, a gap
//! item says so.
//!
//! There are eight at most: three from the start, one that a check has found, and two each of those that switches have brought and that the hub has only named. Each way
//! stands for itself, so none pushes one of another out.
//!
//! What the hub names before the stream's first event isn't here yet: `live/names.rs` keeps it until then.

use crate::event::position::EventPosition;

/// What the read knows of an event that one source has shown.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum KnownEvent {
    Event(EventPosition),
    /// Its time isn't known, or can't be used. Any event with its number counts as this one.
    Number(i64),
}

impl KnownEvent {
    pub(crate) fn number(self) -> i64 {
        match self {
            Self::Event(event) => event.sequence_number,
            Self::Number(number) => number,
        }
    }

    /// Whether this event is the known one. Another offset alone changes nothing.
    pub(super) fn is(self, event: EventPosition) -> bool {
        match self {
            Self::Event(known) => known == event,
            Self::Number(number) => number == event.sequence_number,
        }
    }
}

/// Of several events, the one with the lowest number and the one with the highest. What lies between them is forgotten.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(crate) struct LowestAndHighest {
    lowest: Option<KnownEvent>,
    /// Only if there are two.
    highest: Option<KnownEvent>,
}

impl LowestAndHighest {
    /// Of two under one number, the first one stays.
    pub(crate) fn adds(&mut self, event: KnownEvent) {
        let number = event.number();
        let Some(lowest) = self.lowest else {
            self.lowest = Some(event);
            return;
        };
        if number < lowest.number() {
            self.highest.get_or_insert(lowest);
            self.lowest = Some(event);
        } else if number > lowest.number()
            && self.highest.is_none_or(|highest| number > highest.number())
        {
            self.highest = Some(event);
        }
    }

    /// The stream has come to this number. What is at it or before it isn't to come any more.
    #[cfg(feature = "storage")]
    pub(crate) fn goes_on_behind(&mut self, number: i64) {
        for place in [&mut self.lowest, &mut self.highest] {
            place.take_if(|event| event.number() <= number);
        }
        self.closes_up();
    }

    pub(crate) fn events(self) -> impl Iterator<Item = KnownEvent> {
        [self.lowest, self.highest].into_iter().flatten()
    }

    /// Whether one of them has the number of this event, and is another one.
    pub(crate) fn has_another_than(self, event: EventPosition) -> bool {
        self.events()
            .any(|known| known.number() == event.sequence_number && !known.is(event))
    }

    fn closes_up(&mut self) {
        if self.lowest.is_none() {
            self.lowest = self.highest.take();
        }
    }
}

/// At a start at a time, the events from before that time that the reader has passed over and that lie behind the first event of the read. There is one of each source, and each
/// counts by itself (decision 0193). What the files have shown says nothing of the hub, and stays if the hub disagrees.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(crate) struct PassedOver {
    pub(crate) in_the_hub: Option<KnownEvent>,
    pub(crate) in_the_files: Option<KnownEvent>,
}

/// See the module.
#[derive(Debug, Default, Clone, Copy)]
pub(crate) struct KnownEvents {
    /// The first event of the source in which the read did not begin.
    from_the_start: Option<KnownEvent>,
    passed_over: PassedOver,
    /// From the hub, by a check at the end of the files.
    found: Option<KnownEvent>,
    /// From the hub, at switches after a stall that the read gave up.
    brought: LowestAndHighest,
    /// The hub has only named them, as its newest or its oldest one.
    named: LowestAndHighest,
}

/// Which known events the stream leaves behind as it comes to its next one.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Passed {
    /// At least one with a lower number. A gap item in front of the next event covers it.
    pub(crate) lower: bool,
    /// At least one with the number of the next event, which is another one. Only an item of its own tells of it.
    pub(crate) another: bool,
}

impl KnownEvents {
    pub(crate) fn is_from_the_start(&mut self, event: KnownEvent) {
        self.from_the_start = Some(event);
    }

    #[cfg(feature = "storage")]
    pub(crate) fn are_passed_over(&mut self, events: PassedOver) {
        self.passed_over = events;
    }

    /// The hub disagrees with the files that the read is in. So nothing that it has shown counts.
    #[cfg(feature = "storage")]
    pub(super) fn forgets_the_hub(&mut self) {
        *self = Self {
            passed_over: PassedOver {
                in_the_hub: None,
                ..self.passed_over
            },
            ..Self::default()
        };
    }

    #[cfg(feature = "storage")]
    pub(super) fn is_found(&mut self, event: KnownEvent) {
        self.found = Some(event);
    }

    #[cfg(feature = "storage")]
    pub(super) fn is_brought(&mut self, event: KnownEvent) {
        self.brought.adds(event);
    }

    /// The hub can still have what is before it, so this holds back no check.
    #[cfg(feature = "storage")]
    pub(super) fn is_named(&mut self, event: KnownEvent) {
        self.named.adds(event);
    }

    /// The stream goes on behind this number, and what is up to it needs no item, or has one.
    #[cfg(feature = "storage")]
    pub(super) fn goes_on_behind(&mut self, number: i64) {
        for place in [
            &mut self.from_the_start,
            &mut self.passed_over.in_the_hub,
            &mut self.passed_over.in_the_files,
            &mut self.found,
        ] {
            place.take_if(|event| event.number() <= number);
        }
        self.brought.goes_on_behind(number);
        self.named.goes_on_behind(number);
    }

    /// Whether the hub has given a later event in place of the one that it was asked for, in a check or at a switch. Until the files have come to it, no other check is made:
    /// the hub no longer has what was before it.
    #[cfg(feature = "storage")]
    pub(super) fn has_found_one(&self) -> bool {
        self.found.is_some() || self.brought.lowest.is_some()
    }

    /// Whether the hub has shown a later event, in a read that is in the files.
    #[cfg(feature = "storage")]
    pub(super) fn has_one_of_the_hub(&self) -> bool {
        self.has_found_one()
            || self.from_the_start.is_some()
            || self.passed_over.in_the_hub.is_some()
            || self.named.lowest.is_some()
    }

    /// The highest number of them all.
    #[cfg(feature = "storage")]
    pub(super) fn highest(&self) -> Option<i64> {
        let several = self.brought.events().chain(self.named.events());
        // What the files have shown says nothing of the hub.
        [self.from_the_start, self.passed_over.in_the_hub, self.found]
            .into_iter()
            .flatten()
            .chain(several)
            .map(KnownEvent::number)
            .max()
    }

    /// Whether one of them has a lower number than this.
    #[cfg(feature = "storage")]
    pub(super) fn has_one_before(&self, number: i64) -> bool {
        let several = self.brought.events().chain(self.named.events());
        let PassedOver {
            in_the_hub,
            in_the_files,
        } = self.passed_over;
        [self.from_the_start, in_the_hub, in_the_files, self.found]
            .into_iter()
            .flatten()
            .chain(several)
            .any(|known| known.number() < number)
    }

    /// The stream comes to this event, also if it can't be read. Those that it leaves behind are told once.
    pub(crate) fn passes(&mut self, event: EventPosition) -> Passed {
        let mut passed = Passed::default();
        for place in [
            &mut self.from_the_start,
            &mut self.passed_over.in_the_hub,
            &mut self.passed_over.in_the_files,
            &mut self.found,
            &mut self.brought.lowest,
            &mut self.brought.highest,
            &mut self.named.lowest,
            &mut self.named.highest,
        ] {
            let Some(known) = place.take_if(|known| known.number() <= event.sequence_number) else {
                continue;
            };
            if known.number() < event.sequence_number {
                passed.lower = true;
            } else if !known.is(event) {
                passed.another = true;
            }
        }
        self.brought.closes_up();
        self.named.closes_up();
        passed
    }
}
