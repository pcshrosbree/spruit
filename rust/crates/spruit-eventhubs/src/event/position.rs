//! Where an event is in its partition.

use crate::Timestamp;

/// An event's sequence number and enqueued time: what a gap item says of the events on its two sides (ITEM-16).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct EventPosition {
    pub(crate) sequence_number: i64,
    /// Its own time, and not the merge time.
    pub(crate) enqueued_time: Timestamp,
}
