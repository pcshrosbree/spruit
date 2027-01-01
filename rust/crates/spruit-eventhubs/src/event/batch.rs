//! A block's events: the stored values, and what each of them is to the program.

use std::ops;

use super::error::{EventError, ResolveError};
use super::field::Field;
use super::judge::{Head, Unfit, judge_number};
use super::position::EventPosition;
use super::rows::{DroppedKey, DroppedRow, EventRow, Meaning, PartitionKey, Range, SystemRow};
use super::{DroppedPlace, EventHubsEvent, text, time};
use crate::Timestamp;
use crate::capture::PropertyValue;
#[cfg(feature = "storage")]
use crate::capture::batch::copied_rows;
use crate::capture::batch::{Batch, BatchError, Event as StoredEvent, push_row};

pub(crate) const ENQUEUED_TIME: &str = "x-opt-enqueued-time";
const PARTITION_KEY: &str = "x-opt-partition-key";
const KAFKA_KEY: &str = "x-opt-kafka-key";
/// Names of the hub's own that a record has elsewhere, or that only live has. They are left out unchecked (EVENT-12).
const LEFT_OUT: [&str; 3] = [
    "x-opt-sequence-number",
    "x-opt-offset",
    "x-opt-sequence-number-epoch",
];

/// What a read keeps from block to block, and from one file to the next. Empty at a fresh start.
#[derive(Debug, Default)]
pub(crate) struct ReadState {
    /// The greatest enqueued time so far (MERGE-2).
    merge_time: Option<i64>,
    /// The event with which the next one is compared.
    last: Option<EventPosition>,
    /// Whether `last` has been added to a batch. Otherwise the read only starts after it.
    given: bool,
    /// The entries of one map, in the order of their keys. Used again for each map. It is here and not in the batch, so that
    /// a program that keeps a batch does not keep it too.
    order: Vec<usize>,
    /// A test sets it, since it cannot use up the memory: there is none for the event with this number.
    #[cfg(test)]
    pub(crate) no_memory_for: Option<i64>,
}

impl ReadState {
    /// Where the event is with which the next one is compared: the last one that was added to a batch, or the one after which
    /// the read starts.
    pub(crate) fn last(&self) -> Option<EventPosition> {
        self.last
    }

    /// The number of the last event that was added to a batch. The program may not have had it yet.
    pub(crate) fn last_sequence_number(&self) -> Option<i64> {
        self.last
            .filter(|_| self.given)
            .map(|last| last.sequence_number)
    }

    /// Starts the read after this event, which does not come out and gives no merge time (MERGE-3).
    pub(crate) fn go_on_after(&mut self, event: EventPosition) {
        self.last = Some(event);
        self.given = false;
    }

    /// Starts with the merge time of a checkpoint, in milliseconds since 1970 (MERGE-3).
    pub(crate) fn start_at_merge_time(&mut self, merge_time: i64) {
        self.merge_time = Some(merge_time);
    }

    /// Lets go of an event that the read has only started after.
    pub(crate) fn forget_what_was_not_given(&mut self) {
        self.last = self.last.filter(|_| self.given);
    }

    /// Starts with this merge time and after no event.
    pub(crate) fn begin_anew(&mut self, merge_time: Option<i64>) {
        self.merge_time = merge_time;
        self.last = None;
        self.given = false;
    }

    /// The merge time that an event with this enqueued time gets.
    fn merge_time_of(&self, enqueued_time: i64) -> i64 {
        self.merge_time
            .map_or(enqueued_time, |before| before.max(enqueued_time))
    }

    /// Takes in an event that the batch has.
    fn admit(&mut self, event: EventPosition, merge_time: i64) {
        self.merge_time = Some(merge_time);
        self.last = Some(event);
        self.given = true;
    }
}

/// Events with their values. A batch can be filled again, and then keeps the memory it has.
#[derive(Debug)]
pub(crate) struct EventBatch {
    stored: Batch,
    /// The place of the first stored event that is one of the batch's. A read can start inside a block.
    first: usize,
    rows: Rows,
}

/// The rows of all events, each kind in one list.
#[derive(Debug, Default)]
struct Rows {
    events: Vec<EventRow>,
    system: Vec<SystemRow>,
    properties: Vec<usize>,
    dropped: Vec<DroppedRow>,
}

/// What the pass over `SystemProperties` finds for later.
#[derive(Debug, Default)]
struct Found {
    /// Set only if the entry is there once and is a `long`.
    enqueued_time: Option<i64>,
    /// An entry that is there once, with bytes.
    kafka_key: Option<usize>,
    /// An entry that is there once and is not null.
    partition_key: Option<usize>,
    partition_key_repeated: bool,
}

impl EventBatch {
    pub(crate) fn new() -> Self {
        Self {
            stored: Batch::new(),
            first: 0,
            rows: Rows::default(),
        }
    }

    /// The stored events, for the decoder to fill. The batch has no events until [`EventBatch::resolve_from`] has made them.
    pub(crate) fn stored_mut(&mut self) -> &mut Batch {
        self.rows.clear();
        &mut self.stored
    }

    /// The stored events, also those that are none of the batch's.
    pub(crate) fn stored(&self) -> &Batch {
        &self.stored
    }

    /// Works out what the stored values mean, event by event, from the one at `first` on. Those before it are none of the
    /// batch's. It ends with an error at an event that stops the read. The
    /// batch then has the good events before that one, which the program still gets (CAP-3).
    ///
    /// The read is over after an error, and no more events may come out. The caller can still use `read` to judge the event at
    /// which a new read could start. Nothing here refuses more.
    pub(crate) fn resolve_from(
        &mut self,
        first: usize,
        read: &mut ReadState,
    ) -> Result<(), ResolveError> {
        self.resolve_range(first..usize::MAX, read)
    }

    /// The same for the events at these places alone.
    pub(crate) fn resolve_range(
        &mut self,
        places: ops::Range<usize>,
        read: &mut ReadState,
    ) -> Result<(), ResolveError> {
        self.rows.clear();
        self.first = places.start;
        let stored = self.stored.events().enumerate();
        for (place, stored) in stored.take(places.end).skip(places.start) {
            #[cfg(test)]
            if read.no_memory_for == Some(stored.sequence_number()) {
                return Err(BatchError::Allocation(1).into());
            }
            self.rows.add(place, stored, read)?;
        }
        Ok(())
    }

    /// The same for all stored events.
    #[cfg(test)]
    pub(crate) fn resolve(&mut self, read: &mut ReadState) -> Result<(), ResolveError> {
        self.resolve_from(0, read)
    }

    /// Says of the last event that it has lost a value whose key cannot be used (EVENT-21). Only a live message can have one:
    /// Capture's files hold their keys as text.
    ///
    /// Call it right after a [`EventBatch::resolve_from`] that went well. After one that failed, rows can be left that are part of
    /// no event, and they would become this one's.
    pub(crate) fn drop_unnamed(&mut self, place: DroppedPlace) -> Result<(), BatchError> {
        debug_assert!(!self.is_empty(), "the row would be nobody's");
        let row = DroppedRow {
            place,
            key: DroppedKey::Unnamed,
        };
        push_row(&mut self.rows.dropped, row)?;
        if let Some(event) = self.rows.events.last_mut() {
            event.dropped.end = self.rows.dropped.len();
        }
        Ok(())
    }

    /// Leaves only so many of its events, from the first one on, and gives the others as a batch of their own. Both have all stored values, so this copies them.
    ///
    /// # Errors
    ///
    /// There is no memory for the others. This batch is cut all the same.
    #[cfg(feature = "storage")]
    pub(crate) fn split_off(&mut self, count: usize) -> Result<Self, BatchError> {
        let others = self.copied_from(count);
        self.rows.events.truncate(count);
        others
    }

    #[cfg(feature = "storage")]
    fn copied_from(&self, count: usize) -> Result<Self, BatchError> {
        let events = self.rows.events.get(count..).unwrap_or_default();
        Ok(Self {
            stored: self.stored.copied()?,
            first: self.first.saturating_add(count),
            rows: Rows {
                events: copied_rows(events)?,
                system: copied_rows(&self.rows.system)?,
                properties: copied_rows(&self.rows.properties)?,
                dropped: copied_rows(&self.rows.dropped)?,
            },
        })
    }

    pub(crate) fn is_empty(&self) -> bool {
        self.rows.events.is_empty()
    }

    /// How many rows of each kind it has.
    #[cfg(test)]
    pub(super) fn row_counts(&self) -> [usize; 4] {
        let rows = &self.rows;
        [
            rows.events.len(),
            rows.system.len(),
            rows.properties.len(),
            rows.dropped.len(),
        ]
    }

    /// For how many rows of each kind it has memory.
    #[cfg(test)]
    pub(super) fn capacities(&self) -> [usize; 4] {
        let rows = &self.rows;
        [
            rows.events.capacity(),
            rows.system.capacity(),
            rows.properties.capacity(),
            rows.dropped.capacity(),
        ]
    }

    /// The events, in the order stored.
    pub(crate) fn events(&self) -> impl Iterator<Item = EventHubsEvent<'_>> {
        let rows = &self.rows;
        self.stored
            .events()
            .skip(self.first)
            .zip(&rows.events)
            .map(|(stored, row)| EventHubsEvent {
                stored,
                row,
                system: row.system.of(&rows.system),
                properties: row.properties.of(&rows.properties),
                dropped: row.dropped.of(&rows.dropped),
            })
    }
}

impl Rows {
    fn clear(&mut self) {
        self.events.clear();
        self.system.clear();
        self.properties.clear();
        self.dropped.clear();
    }

    /// Adds one event. If that fails, what it had added is not part of any event. The faults are looked for in the
    /// order that CAP-3 gives: the number, the time, the offset.
    fn add(
        &mut self,
        place: usize,
        stored: StoredEvent<'_>,
        read: &mut ReadState,
    ) -> Result<(), ResolveError> {
        let sequence_number = stored.sequence_number();
        let at_fault = |unfit: Unfit| EventError {
            fault: unfit.fault,
            place,
            sequence_number,
            enqueued_time: unfit.enqueued_time,
        };
        let last = read.last.map(|last| last.sequence_number);
        judge_number(sequence_number, last).map_err(at_fault)?;
        let (system, properties, dropped) =
            (self.system.len(), self.properties.len(), self.dropped.len());
        let found = self.system_properties(stored, &mut read.order)?;
        let time = found.enqueued_time.filter(|time| time::in_range(*time));
        let head = Head {
            sequence_number,
            enqueued_time: time.map(Timestamp::new),
            offset: stored.offset(),
        };
        let position = head.judge_fields().map_err(at_fault)?;
        let enqueued_time = position.enqueued_time.unix_milliseconds();
        let partition_key = self.partition_key(stored, &found)?;
        self.own_properties(stored, &mut read.order)?;
        let merge_time = read.merge_time_of(enqueued_time);
        let row = EventRow {
            enqueued_time,
            merge_time,
            partition_key,
            system: Range {
                start: system,
                end: self.system.len(),
            },
            properties: Range {
                start: properties,
                end: self.properties.len(),
            },
            dropped: Range {
                start: dropped,
                end: self.dropped.len(),
            },
        };
        push_row(&mut self.events, row)?;
        // Last, so that the state never names an event that the batch does not have.
        read.admit(position, merge_time);
        Ok(())
    }

    /// Goes through `SystemProperties` (EVENT-10, EVENT-12, EVENT-15).
    fn system_properties(
        &mut self,
        stored: StoredEvent<'_>,
        order: &mut Vec<usize>,
    ) -> Result<Found, BatchError> {
        let mut found = Found::default();
        let entry = |index| stored.system_property(index);
        sort_by_key(order, stored.system_properties().len(), |index| {
            entry(index).map(|(key, _)| key)
        })?;
        for same in order.chunk_by(|a, b| key_of(entry(*a)) == key_of(entry(*b))) {
            let Some((index, (key, value))) = same
                .first()
                .and_then(|index| Some((*index, entry(*index)?)))
            else {
                continue;
            };
            let repeated = same.len() > 1;
            match key {
                ENQUEUED_TIME => {
                    if let (false, PropertyValue::Long(time)) = (repeated, value) {
                        found.enqueued_time = Some(time);
                    }
                    continue;
                }
                PARTITION_KEY => {
                    found.partition_key_repeated = repeated;
                    let is_set = !repeated && value != PropertyValue::Null;
                    found.partition_key = is_set.then_some(index);
                    continue;
                }
                _ if LEFT_OUT.contains(&key) => continue,
                _ => {}
            }
            if !repeated && value == PropertyValue::Null {
                continue;
            }
            if key == KAFKA_KEY && !repeated && matches!(value, PropertyValue::Bytes(_)) {
                found.kafka_key = Some(index);
            }
            // Repeats are looked for before a value is converted (EVENT-15).
            let meaning = if repeated { None } else { meaning(key, value) };
            match meaning {
                Some(meaning) => push_row(&mut self.system, SystemRow { index, meaning })?,
                None => push_row(
                    &mut self.dropped,
                    DroppedRow {
                        place: Field::named(key)
                            .map_or(DroppedPlace::Annotation, |_| DroppedPlace::Field),
                        key: DroppedKey::System(index),
                    },
                )?,
            }
        }
        Ok(found)
    }

    /// Chooses the partition key (EVENT-17). A Kafka key decides alone, also if it is no text.
    fn partition_key(
        &mut self,
        stored: StoredEvent<'_>,
        found: &Found,
    ) -> Result<PartitionKey, BatchError> {
        let value = |index| stored.system_property(index).map(|(_, value)| value);
        if let Some(index) = found.kafka_key {
            return Ok(PartitionKey::Kafka(index));
        }
        if let Some(index) = found.partition_key
            && matches!(value(index), Some(PropertyValue::String(_)))
        {
            return Ok(PartitionKey::Text(index));
        }
        if found.partition_key_repeated || found.partition_key.is_some() {
            push_row(
                &mut self.dropped,
                DroppedRow {
                    place: DroppedPlace::Field,
                    key: DroppedKey::PartitionKey,
                },
            )?;
        }
        Ok(PartitionKey::None)
    }

    /// Goes through `Properties` (EVENT-9, EVENT-15).
    fn own_properties(
        &mut self,
        stored: StoredEvent<'_>,
        order: &mut Vec<usize>,
    ) -> Result<(), BatchError> {
        let entry = |index| stored.property(index);
        sort_by_key(order, stored.properties().len(), |index| {
            entry(index).map(|(key, _)| key)
        })?;
        for same in order.chunk_by(|a, b| key_of(entry(*a)) == key_of(entry(*b))) {
            let Some((index, (_, value))) = same
                .first()
                .and_then(|index| Some((*index, entry(*index)?)))
            else {
                continue;
            };
            if same.len() > 1 || text::drops_property(value) {
                push_row(
                    &mut self.dropped,
                    DroppedRow {
                        place: DroppedPlace::Property,
                        key: DroppedKey::Property(index),
                    },
                )?;
            } else {
                push_row(&mut self.properties, index)?;
            }
        }
        Ok(())
    }
}

/// What an entry that is there once, and is neither null nor the hub's own, is to the program. `None` if it is dropped.
fn meaning(key: &str, value: PropertyValue<'_>) -> Option<Meaning> {
    if let Some(field) = Field::named(key) {
        return field.meaning(value);
    }
    let lost = matches!(value, PropertyValue::String(text) if text::says_lost(text));
    (!lost).then_some(Meaning::Annotation)
}

fn key_of<'b>(entry: Option<(&'b str, PropertyValue<'b>)>) -> Option<&'b str> {
    entry.map(|(key, _)| key)
}

/// Puts the indexes of a map's entries in the order of their keys, so that repeated keys are side by side. The work grows
/// little faster than the map does: comparing each key with each other one would let a large map stall the reader.
pub(super) fn sort_by_key<'b>(
    order: &mut Vec<usize>,
    count: usize,
    key: impl Fn(usize) -> Option<&'b str>,
) -> Result<(), BatchError> {
    order.clear();
    order
        .try_reserve(count)
        .map_err(|_| BatchError::Allocation(count.saturating_mul(size_of::<usize>())))?;
    order.extend(0..count);
    order.sort_unstable_by(|a, b| key(*a).cmp(&key(*b)));
    Ok(())
}
