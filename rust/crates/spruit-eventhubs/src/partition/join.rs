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
