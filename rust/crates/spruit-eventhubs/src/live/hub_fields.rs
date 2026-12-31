//! The three annotations by which the hub says which event a message is.

use std::fmt;

use super::value::Value;
use crate::event::batch::ENQUEUED_TIME;
use crate::event::time;

const SEQUENCE_NUMBER: &str = "x-opt-sequence-number";
const OFFSET: &str = "x-opt-offset";

/// A field as far as the annotations have been read.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
enum Seen<T> {
    #[default]
    NotYet,
    Once(T),
    /// It was no value for this field, or it came again.
    Spoiled,
}

impl<T: Copy> Seen<T> {
    /// Takes in one more occurrence. `None` is a value that does not fit.
    fn take(&mut self, value: Option<T>) {
        *self = match (&self, value) {
            (Self::NotYet, Some(value)) => Self::Once(value),
            _ => Self::Spoiled,
        };
    }

    fn usable(self) -> Option<T> {
        if let Self::Once(value) = self {
            Some(value)
        } else {
            None
        }
    }
}

/// The reader cannot place an event that lacks one of these (EVENT-4, EVENT-5).
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(super) struct HubFields<'m> {
    sequence_number: Seen<i64>,
    enqueued_time: Seen<i64>,
    offset: Seen<Hidden<'m>>,
}

/// The first field that cannot be used, in the order of EVENT-5.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum HubFieldFault {
    SequenceNumber,
    EnqueuedTime,
    Offset,
}

/// All three, once each is known to be usable.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct EventAt<'m> {
    pub(super) sequence_number: i64,
    /// Milliseconds since 1970, in the years 1 to 9999.
    pub(super) enqueued_time: i64,
    /// Not empty.
    pub(super) offset: &'m str,
}

/// Without the offset, as for [`Hidden`].
impl fmt::Debug for EventAt<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EventAt")
            .field("sequence_number", &self.sequence_number)
            .field("enqueued_time", &self.enqueued_time)
            .finish_non_exhaustive()
    }
}

/// An offset, which can be any text of the hub's. So its `Debug` doesn't show it.
#[derive(Clone, Copy, PartialEq, Eq)]
struct Hidden<'m>(&'m str);

impl fmt::Debug for Hidden<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("_")
    }
}

impl<'m> HubFields<'m> {
    /// Whether an annotation with this name is one of the three.
    pub(super) fn has(name: &str) -> bool {
        matches!(name, SEQUENCE_NUMBER | ENQUEUED_TIME | OFFSET)
    }

    /// Whether it is the number or the offset. A record has these two outside its annotations, so they do not count among them.
    pub(super) fn is_number_or_offset(name: &str) -> bool {
        matches!(name, SEQUENCE_NUMBER | OFFSET)
    }

    /// Takes in an annotation. One that is none of the three changes nothing.
    pub(super) fn take(&mut self, name: &str, value: Value<'m>) {
        match name {
            SEQUENCE_NUMBER => self.sequence_number.take(long(value)),
            ENQUEUED_TIME => self.enqueued_time.take(timestamp(value)),
            OFFSET => self.offset.take(text(value).map(Hidden)),
            _ => {}
        }
    }

    pub(super) fn sequence_number(&self) -> Option<i64> {
        self.sequence_number.usable()
    }

    pub(super) fn enqueued_time(&self) -> Option<i64> {
        self.enqueued_time.usable()
    }

    #[cfg(feature = "storage")]
    pub(super) fn offset(&self) -> Option<&'m str> {
        self.offset.usable().map(|Hidden(offset)| offset)
    }

    pub(super) fn all(&self) -> Result<EventAt<'m>, HubFieldFault> {
        Ok(EventAt {
            sequence_number: self
                .sequence_number
                .usable()
                .ok_or(HubFieldFault::SequenceNumber)?,
            enqueued_time: self
                .enqueued_time
                .usable()
                .ok_or(HubFieldFault::EnqueuedTime)?,
            offset: self.offset.usable().ok_or(HubFieldFault::Offset)?.0,
        })
    }
}

fn long(value: Value<'_>) -> Option<i64> {
    if let Value::Long(number) = value {
        Some(number)
    } else {
        None
    }
}

fn timestamp(value: Value<'_>) -> Option<i64> {
    if let Value::Timestamp(milliseconds) = value {
        Some(milliseconds).filter(|milliseconds| time::in_range(*milliseconds))
    } else {
        None
    }
}

fn text(value: Value<'_>) -> Option<&str> {
    if let Value::String(text) = value {
        Some(text).filter(|text| !text.is_empty())
    } else {
        None
    }
}
