//! The place at which a later read of the partition goes on, once a program has been given events (ITEM-19).

use super::files_error::copied;
use super::resume::{Reference, Resume, Side};
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::{ReadError, Timestamp};

/// Right behind an event that the program was given. It doesn't say which source had the event (invariant 2).
#[derive(Debug)]
pub(crate) struct Checkpoint {
    event: Reference,
    /// The running maximum up to the event, with which the next read goes on (MERGE-3).
    merge_time: Timestamp,
}

impl Checkpoint {
    /// Behind the last event of a batch. `None` if it has no event, which no read gives.
    ///
    /// This copies the offset, and so it is made only when somebody asks for it.
    ///
    /// # Errors
    ///
    /// There is no memory for the copy.
    pub(crate) fn behind(batch: &EventBatch) -> Result<Option<Self>, ReadError> {
        let Some(event) = batch.events().last() else {
            return Ok(None);
        };
        Ok(Some(Self {
            event: Reference {
                position: EventPosition {
                    sequence_number: event.sequence_number(),
                    enqueued_time: event.enqueued_time(),
                },
                offset: copied(event.offset())?,
            },
            merge_time: event.merge_time(),
        }))
    }

    /// The start of a read that goes on from here. The program chooses anew whether it goes past files that can't be read.
    pub(crate) fn resume(self, past_unreadable: bool) -> Resume {
        Resume {
            event: self.event,
            side: Side::After {
                merge_time: Some(self.merge_time.unix_milliseconds()),
            },
            past_unreadable,
        }
    }
}
