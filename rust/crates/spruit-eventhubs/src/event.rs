//! An event as a program gets it, by the rules in `spec/event-model.md`, made from what a Capture file stores.
//!
//! [`batch::EventBatch`] holds a block's stored events and works out what their values mean. An [`Event`] is a view into it
//! (decision 0036). Everything here comes from bytes that others wrote. A value that cannot be kept is dropped and named
//! (EVENT-14), and an event without a usable number, time or offset is an error ([`error::EventError`]).

pub(crate) mod batch;
pub(crate) mod error;
pub(crate) mod field;
mod rows;
mod text;
mod time;

use crate::capture::batch::{Event as StoredEvent, PropertyValue};
use field::{Field, FieldValue};
use rows::{EventRow, Meaning, PartitionKey, SystemRow};

/// Where a dropped key was (EVENT-14).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Place {
    /// Among the annotations.
    Annotation,
    /// A field of the properties section, or the partition key.
    Field,
    /// Among the application properties.
    Property,
}

/// One event: a view into its [`batch::EventBatch`]. It has no `Debug`, which would print the events around it too.
#[derive(Clone, Copy)]
pub(crate) struct Event<'b> {
    stored: StoredEvent<'b>,
    row: &'b EventRow,
    system: &'b [SystemRow],
    properties: &'b [usize],
    dropped: &'b [rows::DroppedRow],
}

impl<'b> Event<'b> {
    /// The event's place in its partition.
    pub(crate) fn sequence_number(&self) -> i64 {
        self.stored.sequence_number()
    }

    /// When the hub took the event, in milliseconds since 1970-01-01T00:00:00Z. Always in the years 1 to 9999.
    pub(crate) fn enqueued_time(&self) -> i64 {
        self.row.enqueued_time
    }

    /// The greatest enqueued time so far in this read (MERGE-2), in the same form. It travels with the event and is not a
    /// part of it (EVENT-3).
    pub(crate) fn merge_time(&self) -> i64 {
        self.row.merge_time
    }

    /// The offset, never empty. The reader needs it for its checks, also when the program did not ask for it (EVENT-5).
    pub(crate) fn offset(&self) -> &'b str {
        self.stored.offset()
    }

    /// The partition key, if the event has one (EVENT-17).
    pub(crate) fn partition_key(&self) -> Option<&'b str> {
        let (PartitionKey::Kafka(index) | PartitionKey::Text(index)) = self.row.partition_key
        else {
            return None;
        };
        match self.stored.system_property(index)? {
            (_, PropertyValue::String(text)) => Some(text),
            // Bytes that are not UTF-8 are no key, and nothing is lost: they are among the annotations.
            (_, PropertyValue::Bytes(bytes)) => std::str::from_utf8(bytes).ok(),
            _ => None,
        }
    }

    /// The body. `None` is no body, which is not the same as an empty one (EVENT-6). It can be an encoded AMQP section, and
    /// nothing in the file says so (EVENT-7).
    pub(crate) fn body(&self) -> Option<&'b [u8]> {
        self.stored.body()
    }

    /// The application properties, each key once, in no promised order.
    pub(crate) fn properties(
        &self,
    ) -> impl Iterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        let stored = self.stored;
        self.properties
            .iter()
            .filter_map(move |index| stored.property(*index))
    }

    /// The annotations, each key once, in no promised order. None has a null value.
    pub(crate) fn annotations(
        &self,
    ) -> impl Iterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        let stored = self.stored;
        self.system
            .iter()
            .filter(|row| matches!(row.meaning, Meaning::Annotation))
            .filter_map(move |row| stored.system_property(row.index))
            .map(|(key, value)| (key, text::replaced(value)))
    }

    /// The fields of the properties section that are set, in no promised order (EVENT-10).
    pub(crate) fn fields(&self) -> impl Iterator<Item = (Field, FieldValue<'b>)> + use<'b> {
        let stored = self.stored;
        self.system.iter().filter_map(move |row| match row.meaning {
            Meaning::Annotation => None,
            Meaning::Time(field, time) => Some((field, FieldValue::Time(time))),
            Meaning::Field(field) => {
                let (_, value) = stored.system_property(row.index)?;
                Some((field, field.value(value)?))
            }
        })
    }

    /// The keys whose values were dropped, in no promised order. Each pair of place and key is there once.
    pub(crate) fn dropped(&self) -> impl Iterator<Item = (Place, &'b str)> + use<'b> {
        let stored = self.stored;
        self.dropped
            .iter()
            .filter_map(move |row| Some((row.place, row.key(stored)?)))
    }
}

#[cfg(test)]
#[allow(
    clippy::expect_used,
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
