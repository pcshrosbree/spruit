//! Why an event stops the read.

use super::position::EventPosition;
use crate::Timestamp;
use crate::capture::batch::BatchError;

/// What is wrong with an event that stops the read.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum EventFault {
    /// It is not greater than that of the event before it, in the same file or in an earlier one.
    #[error("does not come after the one before it")]
    SequenceNumberNotRising,
    /// `x-opt-enqueued-time` is missing, repeated, not a `long`, or outside the years 1 to 9999 (EVENT-4).
    #[error("has no usable enqueued time")]
    EnqueuedTimeUnusable,
    /// `Offset` is empty (EVENT-5).
    #[error("has no usable offset")]
    OffsetUnusable,
}

/// An event that stops the read. It says where the event is, and nothing of its contents.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("the event with the sequence number {sequence_number} {fault}")]
pub(crate) struct EventError {
    pub(crate) fault: EventFault,
    /// The event's place in its block, from 0.
    pub(crate) place: usize,
    pub(crate) sequence_number: i64,
    /// Its time, if the check came that far and found it usable.
    pub(crate) enqueued_time: Option<Timestamp>,
}

impl EventError {
    /// Where the event is, if its time can be used.
    pub(crate) fn position(&self) -> Option<EventPosition> {
        let enqueued_time = self.enqueued_time?;
        Some(EventPosition {
            sequence_number: self.sequence_number,
            enqueued_time,
        })
    }
}

/// Why the events of a block could not all be made.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum ResolveError {
    #[error(transparent)]
    Event(#[from] EventError),
    /// There is no memory for the rows.
    #[error(transparent)]
    Memory(#[from] BatchError),
}
