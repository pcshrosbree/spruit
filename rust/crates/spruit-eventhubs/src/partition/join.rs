//! The rules by which a read goes over a partition's files and its hub as one stream. They wait for nothing, and know only where events are.

use std::cmp::Ordering;

use crate::event::position::EventPosition;

/// A later event under a lower number shows another history of the partition if it is later by more milliseconds than this (decision 0097).
const ANOTHER_HISTORY: i64 = 10_000;

/// Where a read from the earliest event begins (ITEM-19). It is the event with the lowest number that either source holds.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Beginning {
    InTheFiles,
    InTheHub,
    /// The two have one number and different times, and nothing tells which one is right (ITEM-18, "No reference to tell").
    TwoEvents,
    /// The hub's event has a lower number and is clearly later. So its numbers have begun anew, as after the hub was deleted and made again
    /// under its name, and the files are from before that.
    TwoHistories,
}

/// Compares the first event of the files with the first one of the hub.
pub(super) fn beginning(files: EventPosition, hub: EventPosition) -> Beginning {
    let [files_time, hub_time] = [files, hub].map(|event| event.enqueued_time.unix_milliseconds());
    if files.sequence_number == hub.sequence_number {
        if files_time == hub_time {
            Beginning::InTheFiles
        } else {
            Beginning::TwoEvents
        }
    } else if files.sequence_number < hub.sequence_number {
        Beginning::InTheFiles
    } else if hub_time.saturating_sub(files_time) > ANOTHER_HISTORY {
        Beginning::TwoHistories
    } else {
        Beginning::InTheHub
    }
}

/// Why a start at a number looks into the hub, if the files hold no event with just that number. `first` is their first one behind it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Look {
    /// The hub holds nothing up to that event, so the read begins with it.
    No,
    /// The hub's first event should be the same one. If it gives none in time, the read begins in the files all the same.
    ToCompare,
    /// The hub can hold events before that one.
    ForEarlierOnes,
}

/// Decision 0164, points 4 and 5. `oldest` is the greatest oldest number that the hub has named.
pub(super) fn look(first: i64, oldest: Option<i64>) -> Look {
    match oldest.map(|oldest| oldest.cmp(&first)) {
        Some(Ordering::Greater) => Look::No,
        Some(Ordering::Equal) => Look::ToCompare,
        Some(Ordering::Less) | None => Look::ForEarlierOnes,
    }
}

/// The first event of the source in which the read did not begin. The stream may not go past it without it, whichever source it is in by
/// then: a source can have lost it since (ITEM-18, "The remembered event").
#[derive(Debug, Default)]
pub(super) struct Remembered {
    event: Option<Known>,
    /// A gap item has said that all has gone up to the next event, whichever that is.
    is_covered: bool,
}

/// What the read knows of an event that it has met in one source and not given.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Known {
    Event(EventPosition),
    /// Its time can't be used.
    Number(i64),
}

impl Known {
    pub(super) fn number(self) -> i64 {
        match self {
            Self::Event(event) => event.sequence_number,
            Self::Number(number) => number,
        }
    }
}

impl Remembered {
    pub(super) fn new(event: EventPosition) -> Self {
        Self {
            event: Some(Known::Event(event)),
            is_covered: false,
        }
    }

    /// An event whose time can't be used. Any other one with its number counts as that one.
    pub(super) fn by_its_number(number: i64) -> Self {
        Self {
            event: Some(Known::Number(number)),
            is_covered: false,
        }
    }

    /// `None` if the stream has had it, if there never was one, or if its time can't be used.
    pub(super) fn event(&self) -> Option<EventPosition> {
        match self.event? {
            Known::Event(event) => Some(event),
            Known::Number(_) => None,
        }
    }

    /// From here on, it is this event. The one before is forgotten.
    pub(super) fn is(&mut self, event: EventPosition) {
        *self = Self::new(event);
    }

    /// The same for one whose time can't be used.
    pub(super) fn is_known_by_its_number(&mut self, number: i64) {
        *self = Self::by_its_number(number);
    }

    pub(super) fn is_forgotten(&mut self) {
        *self = Self::default();
    }

    /// Whether there is one that the stream hasn't come to.
    pub(super) fn is_ahead(&self) -> bool {
        self.event.is_some()
    }

    /// The hub no longer has what was before the next event, and a gap item says so. The stream may go past this event with that one, which the item can name or not
    /// (ITEM-18, "What a gap item covers").
    pub(super) fn is_covered(&mut self) {
        self.is_covered = true;
    }

    /// The next event of the stream, also if it can't be read. An error has the remembered one, if the stream would go past it. Another event
    /// under its number is not that event.
    pub(super) fn meets(&mut self, event: EventPosition) -> Result<(), Known> {
        let is_covered = std::mem::take(&mut self.is_covered);
        let Some(remembered) = self.event else {
            return Ok(());
        };
        let (number, is_it) = match remembered {
            Known::Event(known) => (known.sequence_number, known == event),
            Known::Number(number) => (number, number == event.sequence_number),
        };
        if event.sequence_number < number {
            return Ok(());
        }
        self.event = None;
        // Another event under this number has not gone. It is a different one.
        let has_gone = is_covered && number < event.sequence_number;
        if is_it || has_gone {
            Ok(())
        } else {
            Err(remembered)
        }
    }
}
