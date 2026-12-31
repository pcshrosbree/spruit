//! The rules by which a read goes over a partition's files and its hub as one stream. They wait for nothing, and know only where events are.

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

/// The first event of the source in which the read did not begin. The stream may not go past it without it, whichever source it is in by
/// then: a source can have lost it since (ITEM-18, "The remembered event").
#[derive(Debug, Default)]
pub(super) struct Remembered {
    event: Option<EventPosition>,
    /// A gap item has said that all has gone up to the next event, whichever that is.
    is_covered: bool,
}

impl Remembered {
    pub(super) fn new(event: EventPosition) -> Self {
        Self {
            event: Some(event),
            is_covered: false,
        }
    }

    /// `None` if the stream has had it, or if there never was one.
    pub(super) fn event(&self) -> Option<EventPosition> {
        self.event
    }

    /// A gap item without a next event has come out. The stream may go past this event with the next one (ITEM-18, "What a gap item covers").
    pub(super) fn is_covered(&mut self) {
        self.is_covered = true;
    }

    /// The next event of the stream, also if it can't be read. An error has the remembered one, if the stream would go past it. Another event
    /// under its number is not that event.
    pub(super) fn meets(&mut self, event: EventPosition) -> Result<(), EventPosition> {
        let is_covered = std::mem::take(&mut self.is_covered);
        let Some(remembered) = self
            .event
            .filter(|remembered| remembered.sequence_number <= event.sequence_number)
        else {
            return Ok(());
        };
        self.event = None;
        // Another event under this number has not gone. It is a different one.
        let has_gone = is_covered && remembered.sequence_number < event.sequence_number;
        if event == remembered || has_gone {
            Ok(())
        } else {
            Err(remembered)
        }
    }
}
