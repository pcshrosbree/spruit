//! An event as a program gets it, by the rules in `spec/event-model.md`, made from what a Capture file stores.
//!
//! [`batch::EventBatch`] holds a block's stored events and works out what their values mean. An [`EventHubsEvent`] is a view
//! into it (decision 0036). Everything here comes from bytes that others wrote. A value that cannot be kept is dropped and
//! named (EVENT-14), and an event without a usable number, time or offset is an error ([`error::EventError`]).

pub(crate) mod batch;
mod dropped_key;
pub(crate) mod error;
mod field;
mod found_property;
pub(crate) mod judge;
mod message_fields;
pub(crate) mod position;
mod properties;
mod rows;
mod text;
pub(crate) mod time;

pub use dropped_key::{DroppedKey, DroppedPlace};
pub use found_property::FoundProperty;
pub use message_fields::MessageFields;
pub use properties::EventProperties;

use std::fmt;

use crate::Timestamp;
use crate::capture::PropertyValue;
use crate::capture::batch::Event as StoredEvent;
use rows::{EventRow, PartitionKey, SystemRow};

/// An event of an Event Hubs partition, with the values of the common view, which a Capture file and the hub both have.
///
/// It is a view into the block that it came in, and cannot outlive it. To keep an event, keep its block, or copy what you
/// need from it.
///
/// The event's offset in Event Hubs is not among the values yet.
#[derive(Clone, Copy)]
pub struct EventHubsEvent<'b> {
    stored: StoredEvent<'b>,
    row: &'b EventRow,
    system: &'b [SystemRow],
    properties: &'b [usize],
    dropped: &'b [rows::DroppedRow],
}

impl<'b> EventHubsEvent<'b> {
    /// The event's place in its partition. Numbers rise, with holes: never expect the last one plus 1, and never count events
    /// by subtracting.
    #[must_use]
    pub fn sequence_number(&self) -> i64 {
        self.stored.sequence_number()
    }

    /// When the hub took the event. It can go backwards within a partition.
    #[must_use]
    pub fn enqueued_time(&self) -> Timestamp {
        Timestamp::new(self.row.enqueued_time)
    }

    /// The greatest enqueued time so far in this read (MERGE-2). It travels with the event and is not a part of it (EVENT-3).
    #[cfg_attr(
        not(any(test, all(feature = "storage", spruit_first_read))),
        expect(dead_code, reason = "the merge, its user, is not written yet")
    )]
    pub(crate) fn merge_time(&self) -> Timestamp {
        Timestamp::new(self.row.merge_time)
    }

    /// The offset, never empty. The reader needs it for its checks. A program gets it only if it asks for it (EVENT-5).
    #[cfg_attr(
        not(any(test, all(feature = "storage", spruit_first_read))),
        expect(dead_code, reason = "no read can ask for it yet")
    )]
    pub(crate) fn offset(&self) -> &'b str {
        self.stored.offset()
    }

    /// The partition key, or `None` if the event has none. For an event sent through Kafka's endpoint with a key, it is that
    /// key read as UTF-8, or `None` if the key is not text. The key's bytes are among the
    /// [`annotations`](Self::annotations).
    #[must_use]
    pub fn partition_key(&self) -> Option<&'b str> {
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

    /// The body. `None` is no body, which is not the same as an empty one. If the sender used another kind of AMQP body than
    /// plain data, the bytes can be an encoded AMQP section, and nothing in a Capture file says so.
    #[must_use]
    pub fn body(&self) -> Option<&'b [u8]> {
        self.stored.body()
    }

    /// The application properties, which the sender gave the event.
    #[must_use]
    pub fn properties(&self) -> EventProperties<'b> {
        EventProperties::of(*self)
    }

    /// The message annotations that are not the hub's own. None has a null value.
    #[must_use]
    pub fn annotations(&self) -> EventProperties<'b> {
        EventProperties::annotations_of(*self)
    }

    /// The fields of the message, such as its id.
    #[must_use]
    pub fn fields(&self) -> MessageFields<'b> {
        MessageFields::of(*self)
    }

    /// The keys whose values the event has lost, each pair of place and key once, in no promised order. There are none for
    /// almost every event.
    pub fn dropped(&self) -> impl Iterator<Item = DroppedKey<'b>> + use<'b> {
        let stored = self.stored;
        self.dropped.iter().map(move |row| DroppedKey {
            place: row.place,
            key: row.key(stored),
        })
    }

    /// Looks for an application property, and tells one that the event does not have from one whose value Spruit dropped.
    /// The name is compared exactly.
    ///
    /// Use [`EventProperties::get`] if a dropped value may count as none. Annotations and fields that were dropped do not
    /// count here.
    ///
    /// If a property's name could not be used, [`dropped`](Self::dropped) has an entry without a key, and that fits no name.
    /// A 64-bit number without a sign, from 2^63 on, comes out of a Capture file as a negative one, and counts as present.
    #[must_use]
    pub fn find_property(&self, name: &str) -> FoundProperty<'b> {
        if let Some(value) = self.properties().get(name) {
            return FoundProperty::Present(value);
        }
        let is_dropped = self
            .dropped()
            .any(|lost| lost.place == DroppedPlace::Property && lost.key == Some(name));
        if is_dropped {
            FoundProperty::Dropped
        } else {
            FoundProperty::Absent
        }
    }
}

/// Its number and time. The rest is the event's contents, which a log should not get by accident.
impl fmt::Debug for EventHubsEvent<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EventHubsEvent")
            .field("sequence_number", &self.sequence_number())
            .field("enqueued_time", &self.enqueued_time())
            .finish_non_exhaustive()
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
