//! Where an event is in its partition.

use super::batch::ENQUEUED_TIME;
use super::error::EventFault;
use super::time;
use crate::Timestamp;
use crate::capture::PropertyValue;
use crate::capture::batch::Event as StoredEvent;

/// An event's sequence number and enqueued time: what a gap item says of the events on its two sides (ITEM-16).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct EventPosition {
    pub(crate) sequence_number: i64,
    /// Its own time, and not the merge time.
    pub(crate) enqueued_time: Timestamp,
}

impl EventPosition {
    /// Where a stored event is that a read names as its reference. Such an event needs an offset too (ITEM-19).
    pub(crate) fn of(stored: StoredEvent<'_>) -> Result<Self, EventFault> {
        let enqueued_time = enqueued_time(stored).ok_or(EventFault::EnqueuedTimeUnusable)?;
        if stored.offset().is_empty() {
            return Err(EventFault::OffsetUnusable);
        }
        Ok(Self {
            sequence_number: stored.sequence_number(),
            enqueued_time,
        })
    }
}

/// The enqueued time of an event that is only looked at, by the rule of EVENT-4. `None` if it cannot be used.
pub(crate) fn enqueued_time(stored: StoredEvent<'_>) -> Option<Timestamp> {
    let mut times = stored
        .system_properties()
        .filter(|(key, _)| *key == ENQUEUED_TIME);
    match (times.next(), times.next()) {
        (Some((_, PropertyValue::Long(time))), None) if time::in_range(time) => {
            Some(Timestamp::new(time))
        }
        _ => None,
    }
}
