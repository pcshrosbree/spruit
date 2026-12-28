//! Whether an event can come out of a read.

use super::error::EventFault;
use super::position::{EventPosition, enqueued_time};
use crate::Timestamp;
use crate::capture::batch::Event as StoredEvent;

/// All that the check of an event looks at.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Head<'e> {
    pub(crate) sequence_number: i64,
    /// `None` if it cannot be used (EVENT-4).
    pub(crate) enqueued_time: Option<Timestamp>,
    pub(crate) offset: &'e str,
}

/// Why an event cannot come out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Unfit {
    pub(crate) fault: EventFault,
    /// Its time, if the check came that far and found it usable.
    pub(crate) enqueued_time: Option<Timestamp>,
}

/// The number alone, for a reader that has to know it before it looks for the time.
pub(crate) fn judge_number(number: i64, last: Option<i64>) -> Result<(), Unfit> {
    let rises = last.is_none_or(|last| number > last);
    rises.then_some(()).ok_or(Unfit {
        fault: EventFault::SequenceNumberNotRising,
        enqueued_time: None,
    })
}

impl<'e> Head<'e> {
    pub(crate) fn of(stored: StoredEvent<'e>) -> Self {
        Self {
            sequence_number: stored.sequence_number(),
            enqueued_time: enqueued_time(stored),
            offset: stored.offset(),
        }
    }

    /// Where the event is, if it can come out after the one with the number `last`. The faults are looked for in the order that CAP-3
    /// gives: the number, the time, the offset.
    pub(crate) fn judge(self, last: Option<i64>) -> Result<EventPosition, Unfit> {
        judge_number(self.sequence_number, last)?;
        self.judge_fields()
    }

    /// The time and the offset alone.
    pub(crate) fn judge_fields(self) -> Result<EventPosition, Unfit> {
        let position = self.position().ok_or(Unfit {
            fault: EventFault::EnqueuedTimeUnusable,
            enqueued_time: None,
        })?;
        if self.offset.is_empty() {
            return Err(Unfit {
                fault: EventFault::OffsetUnusable,
                enqueued_time: self.enqueued_time,
            });
        }
        Ok(position)
    }

    /// Where the event is, if its time can be used. Nothing else is looked at.
    pub(crate) fn position(self) -> Option<EventPosition> {
        let enqueued_time = self.enqueued_time?;
        Some(EventPosition {
            sequence_number: self.sequence_number,
            enqueued_time,
        })
    }
}
