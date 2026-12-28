//! What is known of each event beside its stored values: small rows that point at them.

use super::DroppedPlace;
use super::field::Field;
use crate::capture::batch::Event as StoredEvent;

/// The name under which a dropped partition key is reported (EVENT-17).
const PARTITION_KEY: &str = "partition-key";

/// A range of one of the batch's lists.
#[derive(Debug, Clone, Copy)]
pub(super) struct Range {
    pub(super) start: usize,
    pub(super) end: usize,
}

impl Range {
    /// The part of `list` that this range names. It was made for that list, so the default is never used.
    pub(super) fn of<T>(self, list: &[T]) -> &[T] {
        list.get(self.start..self.end).unwrap_or_default()
    }
}

/// One event.
#[derive(Debug, Clone, Copy)]
pub(super) struct EventRow {
    pub(super) enqueued_time: i64,
    pub(super) merge_time: i64,
    pub(super) partition_key: PartitionKey,
    pub(super) system: Range,
    pub(super) properties: Range,
    pub(super) dropped: Range,
}

/// Where the partition key is: the index of an entry of `SystemProperties`.
#[derive(Debug, Clone, Copy)]
pub(super) enum PartitionKey {
    None,
    /// The bytes of a Kafka key, which decide alone, also if they are not UTF-8.
    Kafka(usize),
    /// The text of `x-opt-partition-key`.
    Text(usize),
}

/// An entry of `SystemProperties` that the event keeps.
#[derive(Debug, Clone, Copy)]
pub(super) struct SystemRow {
    pub(super) index: usize,
    pub(super) meaning: Meaning,
}

/// What an entry of `SystemProperties` is to the program.
#[derive(Debug, Clone, Copy)]
pub(super) enum Meaning {
    Annotation,
    Field(Field),
    /// A creation or expiry time, in milliseconds since 1970.
    Time(Field, i64),
}

/// A key whose value was dropped.
#[derive(Debug, Clone, Copy)]
pub(super) struct DroppedRow {
    pub(super) place: DroppedPlace,
    pub(super) key: DroppedKey,
}

/// Where the name of a dropped key is.
#[derive(Debug, Clone, Copy)]
pub(super) enum DroppedKey {
    PartitionKey,
    /// The key of this entry of `SystemProperties`.
    System(usize),
    /// The key of this entry of `Properties`.
    Property(usize),
    /// The key cannot be used, so it has no name.
    Unnamed,
}

impl DroppedRow {
    /// The key's name. `None` only for [`DroppedKey::Unnamed`]: the others were made for entries that are there.
    pub(super) fn key<'b>(&self, stored: StoredEvent<'b>) -> Option<&'b str> {
        match self.key {
            DroppedKey::PartitionKey => Some(PARTITION_KEY),
            DroppedKey::System(index) => stored.system_property(index).map(|(key, _)| key),
            DroppedKey::Property(index) => stored.property(index).map(|(key, _)| key),
            DroppedKey::Unnamed => None,
        }
    }
}
