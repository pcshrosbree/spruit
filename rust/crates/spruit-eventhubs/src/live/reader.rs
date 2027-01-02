//! Makes the event of a message (EVENT-2 to EVENT-21).
//!
//! It writes the message down as Capture would have, in the form of a record, and lets [`EventBatch`] make the event of that,
//! as it does for files. So the rules for both origins are in one place.

use std::fmt;

use super::convert::{Place, convert};
use super::hub_fields::{EventAt, HubFieldFault, HubFields};
use super::items::Items;
use super::message_error::{MessageError, MessageFault};
use super::sections::{Body, Sections, data_of, find_annotations};
use super::value::{Compound, Value};
use crate::Timestamp;
use crate::capture::PropertyValue;
use crate::capture::batch::{Batch, BatchError, NewEvent};
use crate::event::DroppedPlace;
use crate::event::batch::{ENQUEUED_TIME, EventBatch, ReadState};
use crate::event::error::ResolveError;
use crate::event::position::EventPosition;
use crate::partition::resume::Reference;

/// The fields of the properties section in the order of the standard, by the names that a record has for them.
const FIELDS: [(&str, Place); 13] = [
    ("message-id", Place::Id),
    ("user-id", Place::Annotation),
    ("to", Place::Annotation),
    ("subject", Place::Annotation),
    ("reply-to", Place::Annotation),
    ("correlation-id", Place::Id),
    ("content-type", Place::Annotation),
    ("content-encoding", Place::Annotation),
    ("absolute-expiry-time", Place::Annotation),
    ("creation-time", Place::Annotation),
    ("group-id", Place::Annotation),
    ("group-sequence", Place::Annotation),
    ("reply-to-group-id", Place::Annotation),
];

const PARTITION_KEY: &str = "x-opt-partition-key";
/// Capture stores a text with this end for a value that has no stored form. The event code drops it everywhere but in a
/// partition key, where it would be a text like any other.
const LOST: PropertyValue<'_> =
    PropertyValue::String("a value cannot be converted to an Avro type");
/// So a partition key gets a value of a type that it cannot have, which drops it (EVENT-17).
const LOST_PARTITION_KEY: PropertyValue<'_> = PropertyValue::Long(0);

/// What came of a message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum LiveReading {
    /// The batch has the event.
    Event,
    /// A gap item takes the event's place. The batch is empty.
    Unreadable(UnreadableEvent),
}

/// An event whose message cannot be read. The hub's three fields can be used, so it is known which one it is.
#[derive(Clone, PartialEq, Eq)]
pub(crate) struct UnreadableEvent {
    pub(crate) position: EventPosition,
    /// It counts in comparisons as any event's does.
    pub(crate) offset: String,
    /// One fault of the message, for the log. If there are several, it need not be the first.
    pub(crate) why: MessageError,
}

/// Without the offset, which can be any text of the hub's.
impl fmt::Debug for UnreadableEvent {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("UnreadableEvent")
            .field("position", &self.position)
            .field("why", &self.why)
            .finish_non_exhaustive()
    }
}

/// Why the read cannot go on after a message.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum LiveError {
    /// Nobody can say which event the message is, or where it belongs.
    #[error("a message {fault}")]
    Event {
        fault: LiveFault,
        /// The event's number, if it can be used.
        sequence_number: Option<i64>,
        /// The event's time, if it can be used.
        enqueued_time: Option<Timestamp>,
    },
    /// There is no memory for the event.
    #[error(transparent)]
    Memory(#[from] BatchError),
}

/// What is wrong with such an event.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum LiveFault {
    /// `x-opt-sequence-number` (EVENT-5).
    #[error("has no usable sequence number")]
    SequenceNumberUnusable,
    /// `x-opt-enqueued-time` (EVENT-4).
    #[error("has no usable enqueued time")]
    EnqueuedTimeUnusable,
    /// `x-opt-offset` (EVENT-5).
    #[error("has no usable offset")]
    OffsetUnusable,
    /// The number is not greater than that of the event before it.
    #[error("does not come after the one before it")]
    SequenceNumberNotRising,
}

/// Why a message was not written into the batch.
#[derive(Debug)]
enum Stop {
    Message(MessageError),
    Read(LiveError),
}

impl From<MessageError> for Stop {
    fn from(error: MessageError) -> Self {
        Self::Message(error)
    }
}

impl From<BatchError> for Stop {
    fn from(error: BatchError) -> Self {
        Self::Read(error.into())
    }
}

/// Where keys were that cannot be used.
#[derive(Debug, Default, Clone, Copy)]
struct Unnamed {
    annotation: bool,
    property: bool,
}

/// Reads the messages of one partition, one after the other. Beside the limit, what it has is memory to use again.
pub(crate) struct LiveEventReader {
    /// Most application properties, and most annotations, that a message can have.
    max_map_entries: u64,
    /// A text that a value was turned into.
    made: String,
    /// The body of a message with several data sections.
    joined: Vec<u8>,
}

/// Without what its memory still has of the last message.
impl fmt::Debug for LiveEventReader {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LiveEventReader")
            .field("max_map_entries", &self.max_map_entries)
            .finish_non_exhaustive()
    }
}

impl LiveEventReader {
    /// `max_map_entries` is the limit for one map of a record too (EVENT-22).
    pub(crate) fn new(max_map_entries: u64) -> Self {
        Self {
            max_map_entries,
            made: String::new(),
            joined: Vec::new(),
        }
    }

    /// Reads a whole message into `batch`, in place of what that had. Nothing of the message is borrowed afterwards.
    ///
    /// `read` is the state that the read has for all its events, from files too. It changes only if the message
    /// gives an event, or if the memory runs out at the very end, which ends the read in any case.
    pub(crate) fn read(
        &mut self,
        message: &[u8],
        read: &mut ReadState,
        batch: &mut EventBatch,
    ) -> Result<LiveReading, LiveError> {
        let (at, unnamed) = match self.write_down(message, batch.stored_mut()) {
            Ok(written) => written,
            Err(Stop::Read(error)) => return Err(error),
            Err(Stop::Message(why)) => return unreadable(message, why),
        };
        match batch.resolve_from(0, read) {
            Ok(()) => {}
            Err(ResolveError::Memory(error)) => return Err(error.into()),
            // The other two faults were looked for before the event was written down.
            Err(ResolveError::Event(_)) => {
                return Err(LiveError::Event {
                    fault: LiveFault::SequenceNumberNotRising,
                    sequence_number: Some(at.sequence_number),
                    enqueued_time: Some(Timestamp::new(at.enqueued_time)),
                });
            }
        }
        if unnamed.annotation {
            batch.drop_unnamed(DroppedPlace::Annotation)?;
        }
        if unnamed.property {
            batch.drop_unnamed(DroppedPlace::Property)?;
        }
        Ok(LiveReading::Event)
    }

    /// Writes the message into `stored` as a record. If that fails, `stored` has no event.
    fn write_down<'m>(
        &mut self,
        message: &'m [u8],
        stored: &mut Batch,
    ) -> Result<(EventAt<'m>, Unnamed), Stop> {
        // How long a message can be is for the receiver to limit. The event before this one goes first, whatever comes of this one.
        stored.clear(usize::MAX);
        let sections = Sections::split(message)?;
        self.check_counts(&sections)?;
        let hub = hub_fields(entries_of(sections.annotations))?;
        let at = hub
            .all()
            .map_err(|fault| Stop::Read(without_a_place(fault, &hub)))?;
        let mut event = stored.start_event(at.sequence_number, at.offset, "")?;
        event.system_property(ENQUEUED_TIME, PropertyValue::Long(at.enqueued_time))?;
        let own = self.own_fields(sections.properties, &mut event)?;
        let unnamed = Unnamed {
            annotation: self.annotations(entries_of(sections.annotations), own, &mut event)?,
            property: self.properties(entries_of(sections.application_properties), &mut event)?,
        };
        let body = match sections.body {
            Body::None => None,
            Body::Data(bytes) | Body::Encoded(bytes) => Some(bytes),
            Body::SeveralData(encoded) => {
                self.join(encoded)?;
                Some(self.joined.as_slice())
            }
        };
        event.end(body)?;
        Ok((at, unnamed))
    }

    /// Refuses a message with too many entries, before anything is written down for them.
    fn check_counts(&self, sections: &Sections<'_>) -> Result<(), MessageError> {
        if let Some(map) = sections.application_properties
            && entry_count(map) > self.max_map_entries
        {
            return Err(MessageFault::TooManyEntries.at(map.position));
        }
        // Most messages have so few that none has to be looked at.
        if let Some(map) = sections.annotations
            && entry_count(map) > self.max_map_entries
            && counted(Items::new(map))? > self.max_map_entries
        {
            return Err(MessageFault::TooManyEntries.at(map.position));
        }
        Ok(())
    }

    /// Writes the fields of the properties section, and says which of them it sets.
    fn own_fields(
        &mut self,
        list: Option<Compound<'_>>,
        event: &mut NewEvent<'_>,
    ) -> Result<[bool; FIELDS.len()], Stop> {
        let mut set = [false; FIELDS.len()];
        let mut items = entries_of(list);
        for (is_set, (name, place)) in set.iter_mut().zip(FIELDS) {
            let Some(value) = items.next()? else {
                break;
            };
            if value != Value::Null {
                *is_set = true;
                let value = convert(value, place, &mut self.made)?.unwrap_or(LOST);
                event.system_property(name, value)?;
            }
        }
        // A longer list has fields that no standard names, and nobody reads those. Otherwise this was the last one, and no byte
        // may follow it.
        if list
            .is_none_or(|list| usize::try_from(list.count).is_ok_and(|count| count <= FIELDS.len()))
        {
            items.next()?;
        }
        Ok(set)
    }

    /// Writes the annotations that are neither the hub's three nor hidden by a field in `own` (EVENT-10). Whether one was
    /// lost whose key cannot be used.
    fn annotations(
        &mut self,
        mut entries: Items<'_>,
        own: [bool; FIELDS.len()],
        event: &mut NewEvent<'_>,
    ) -> Result<bool, Stop> {
        let mut unnamed = false;
        while let Some((key, value)) = entries.next_entry()? {
            // Capture stores nothing for a null. So it is as if it were not there, also beside a value with the same key
            // (EVENT-12). One of the hub's three has spoiled the field already.
            if value == Value::Null {
                continue;
            }
            let Some(name) = name_of(key) else {
                unnamed = true;
                continue;
            };
            let is_hidden = FIELDS
                .iter()
                .zip(own)
                .any(|((field, _), is_set)| is_set && *field == name);
            if is_hidden || HubFields::has(name) {
                continue;
            }
            let lost = if name == PARTITION_KEY {
                LOST_PARTITION_KEY
            } else {
                LOST
            };
            let value = convert(value, Place::Annotation, &mut self.made)?.unwrap_or(lost);
            event.system_property(name, value)?;
        }
        Ok(unnamed)
    }

    /// Writes the application properties. Whether one was lost whose key cannot be used.
    fn properties(
        &mut self,
        mut entries: Items<'_>,
        event: &mut NewEvent<'_>,
    ) -> Result<bool, Stop> {
        let mut unnamed = false;
        while let Some((key, value)) = entries.next_entry()? {
            if let Some(name) = name_of(key) {
                let value = convert(value, Place::Property, &mut self.made)?.unwrap_or(LOST);
                event.property(name, value)?;
            } else {
                unnamed = true;
            }
        }
        Ok(unnamed)
    }

    /// Puts the bytes of several data sections one behind the other (EVENT-6).
    fn join(&mut self, encoded: &[u8]) -> Result<(), Stop> {
        self.joined.clear();
        for part in data_of(encoded) {
            let part = part?;
            self.joined
                .try_reserve(part.len())
                .map_err(|_| BatchError::Allocation(part.len()))?;
            self.joined.extend_from_slice(part);
        }
        Ok(())
    }
}

fn entries_of(compound: Option<Compound<'_>>) -> Items<'_> {
    compound.map_or_else(Items::none, Items::new)
}

/// A key as text. A string and a symbol with the same letters are the same key.
fn name_of(key: Value<'_>) -> Option<&str> {
    if let Value::String(name) | Value::Symbol(name) = key {
        Some(name)
    } else {
        None
    }
}

/// How many keys the map has, each with its value.
fn entry_count(map: Compound<'_>) -> u64 {
    u64::from(map.count / 2)
}

/// How many of the annotations count toward the limit. A Capture file has the others nowhere, or outside its annotations.
fn counted(mut annotations: Items<'_>) -> Result<u64, MessageError> {
    let mut count = 0_u64;
    while let Some((key, value)) = annotations.next_entry()? {
        if value != Value::Null && !name_of(key).is_some_and(HubFields::is_number_or_offset) {
            count = count.saturating_add(1);
        }
    }
    Ok(count)
}

fn hub_fields(mut annotations: Items<'_>) -> Result<HubFields<'_>, MessageError> {
    let mut hub = HubFields::default();
    while let Some((key, value)) = annotations.next_entry()? {
        if let Some(name) = name_of(key) {
            hub.take(name, value);
        }
    }
    Ok(hub)
}

/// The number of the event that a message is, if it can be used. The rest of the message is not looked at.
pub(crate) fn number_of(message: &[u8]) -> Option<i64> {
    fields_before_a_fault(message).sequence_number()
}

/// The same with the offset. Each is `None` if it can't be used.
#[cfg(feature = "storage")]
pub(super) fn number_and_offset_of(message: &[u8]) -> (Option<i64>, Option<&str>) {
    let hub = fields_before_a_fault(message);
    (hub.sequence_number(), hub.offset())
}

/// Where the event of a message is. The rest of the message is not looked at.
#[cfg(any(feature = "storage", test))]
pub(super) fn position_of(message: &[u8]) -> Result<EventPosition, LiveError> {
    let hub = fields_before_a_fault(message);
    let at = hub.all().map_err(|fault| without_a_place(fault, &hub))?;
    Ok(EventPosition {
        sequence_number: at.sequence_number,
        enqueued_time: Timestamp::new(at.enqueued_time),
    })
}

/// Which event a message is. The rest of the message is not looked at.
pub(super) fn event_of(message: &[u8]) -> Result<Reference, LiveError> {
    let hub = fields_before_a_fault(message);
    let at = hub.all().map_err(|fault| without_a_place(fault, &hub))?;
    Ok(Reference {
        position: EventPosition {
            sequence_number: at.sequence_number,
            enqueued_time: Timestamp::new(at.enqueued_time),
        },
        offset: copied(at.offset)?,
    })
}

#[cfg(test)]
thread_local! {
    /// For so many more copies of an offset there is memory in this thread. A test can't use the memory up.
    static COPIES_LEFT: std::cell::Cell<usize> = const { std::cell::Cell::new(usize::MAX) };
}

/// Behind so many more copies of an offset, there is no memory for the next one.
#[cfg(all(test, feature = "storage"))]
pub(crate) fn has_memory_for_copies(count: usize) {
    COPIES_LEFT.set(count);
}

/// A copy of an offset, which can be nearly as long as a message.
pub(in crate::live) fn copied(offset: &str) -> Result<String, LiveError> {
    #[cfg(test)]
    {
        let Some(left) = COPIES_LEFT.get().checked_sub(1) else {
            return Err(BatchError::Allocation(offset.len()).into());
        };
        COPIES_LEFT.set(left);
    }
    let mut copy = String::new();
    copy.try_reserve_exact(offset.len())
        .map_err(|_| BatchError::Allocation(offset.len()))?;
    copy.push_str(offset);
    Ok(copy)
}

/// The annotation with the hub's epoch. Each message that was recorded from a hub has it as an `int`. Nothing that Microsoft has written down says which type it may have.
#[cfg(feature = "storage")]
const EPOCH: &str = "x-opt-sequence-number-epoch";

/// The epoch of an event. `None` if the message has none, or one that is no signed whole number, or more than one. If the annotations break off, nobody knows what would have come.
#[cfg(feature = "storage")]
pub(super) fn epoch_of(message: &[u8]) -> Option<i64> {
    let mut annotations = find_annotations(message).ok()?;
    let mut epoch = None;
    while let Some(key) = annotations.next().ok()? {
        // A key without a value is broken off too.
        let value = annotations.next().ok()??;
        if name_of(key) != Some(EPOCH) {
            continue;
        }
        let number = if let Value::Signed(number) = value {
            i64::from(number)
        } else if let Value::Long(number) = value {
            number
        } else {
            return None;
        };
        if epoch.replace(number).is_some() {
            return None;
        }
    }
    epoch
}

/// The hub's three fields. If the bytes are wrong, those from before the fault count.
fn fields_before_a_fault(message: &[u8]) -> HubFields<'_> {
    let mut hub = HubFields::default();
    if let Ok(mut annotations) = find_annotations(message) {
        // It ends at the fault, if that is in here.
        while let Ok(Some((key, value))) = annotations.next_entry() {
            if let Some(name) = name_of(key) {
                hub.take(name, value);
            }
        }
    }
    hub
}

/// What takes the place of a message that cannot be read: a gap item, if the three fields can be used.
fn unreadable(message: &[u8], why: MessageError) -> Result<LiveReading, LiveError> {
    let Reference { position, offset } = event_of(message)?;
    Ok(LiveReading::Unreadable(UnreadableEvent {
        position,
        offset,
        why,
    }))
}

fn without_a_place(fault: HubFieldFault, hub: &HubFields<'_>) -> LiveError {
    LiveError::Event {
        fault: match fault {
            HubFieldFault::SequenceNumber => LiveFault::SequenceNumberUnusable,
            HubFieldFault::EnqueuedTime => LiveFault::EnqueuedTimeUnusable,
            HubFieldFault::Offset => LiveFault::OffsetUnusable,
        },
        sequence_number: hub.sequence_number(),
        enqueued_time: hub.enqueued_time().map(Timestamp::new),
    }
}
