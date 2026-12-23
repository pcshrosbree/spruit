//! A batch that owns the memory of its events, filled in one walk over a block's records.
//!
//! All text goes into one [`String`] and all byte strings and bodies into one [`Vec`]. A row for
//! each event, and one for each property, say where its values end. UTF-8 is checked once, before the
//! text is copied; reading text from the batch does not validate it
//! again.

use std::collections::TryReserveError;

use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::map_blocks::MapBlocks;
use crate::record::{BODY_UNION, PropertyValue};
use crate::schema::{SchemaForm, ValueKind};

/// Events with their values, independent of the file they were read from. A batch can be filled
/// again, and then keeps the memory it has.
#[derive(Debug, Clone, Default)]
pub struct Batch {
    text: String,
    bytes: Vec<u8>,
    events: Vec<EventRow>,
    entries: Vec<EntryRow>,
}

/// Where one event's values are. Each value starts where the one before it ends, so only ends and
/// the event's own starts are kept.
#[derive(Debug, Clone, Copy)]
struct EventRow {
    sequence_number: i64,
    text_start: usize,
    offset_end: usize,
    time_end: usize,
    entries_start: usize,
    system_end: usize,
    entries_end: usize,
    /// Where the body is in `bytes`; `None` for a null body.
    body: Option<(usize, usize)>,
}

#[derive(Debug, Clone, Copy)]
struct EntryRow {
    key_start: usize,
    key_end: usize,
    value: EntryValue,
}

#[derive(Debug, Clone, Copy)]
enum EntryValue {
    Long(i64),
    Double(f64),
    /// The text from the key's end to here.
    String(usize),
    Bytes(usize, usize),
    Null,
}

impl Batch {
    /// An empty batch, which allocates nothing until it is filled.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// The number of events.
    #[must_use]
    pub fn len(&self) -> usize {
        self.events.len()
    }

    /// Whether the batch has no events.
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.events.is_empty()
    }

    /// The events, in the order stored.
    pub fn events(&self) -> impl ExactSizeIterator<Item = Event<'_>> {
        self.events.iter().map(|row| Event { batch: self, row })
    }

    pub(crate) fn clear(&mut self) {
        self.text.clear();
        self.bytes.clear();
        self.events.clear();
        self.entries.clear();
    }

    /// The bytes that the batch holds, its rows included. It can have allocated more: its buffers
    /// have spare room, and keep what they had when the batch is filled again.
    pub(crate) fn bytes_held(&self) -> usize {
        let events = self.events.len().saturating_mul(size_of::<EventRow>());
        let entries = self.entries.len().saturating_mul(size_of::<EntryRow>());
        self.text
            .len()
            .saturating_add(self.bytes.len())
            .saturating_add(events)
            .saturating_add(entries)
    }

    /// Decodes one record at the cursor into a new last event. If the record does not decode, there
    /// is no new event; values read before the fault stay behind, where no event refers to them,
    /// until the batch is filled again. // HOT: once per record.
    pub(crate) fn push_record(
        &mut self,
        cursor: &mut Cursor<'_>,
        form: SchemaForm,
        max_map_entries: u64,
    ) -> Result<(), DecodeError> {
        let text_start = self.text.len();
        let entries_start = self.entries.len();
        let sequence_number = cursor.read_long("SequenceNumber")?;
        self.push_text(cursor.read_str("Offset")?)?;
        let offset_end = self.text.len();
        self.push_text(cursor.read_str("EnqueuedTimeUtc")?)?;
        let time_end = self.text.len();
        self.push_map(cursor, form.system_properties_union(), max_map_entries)?;
        let system_end = self.entries.len();
        self.push_map(cursor, form.properties_union(), max_map_entries)?;
        let body = if cursor.read_union(BODY_UNION, "Body union")? {
            Some(self.push_bytes(cursor.read_bytes("Body")?)?)
        } else {
            None
        };
        self.events.try_reserve(1).map_err(no_memory::<EventRow>)?;
        self.events.push(EventRow {
            sequence_number,
            text_start,
            offset_end,
            time_end,
            entries_start,
            system_end,
            entries_end: self.entries.len(),
            body,
        });
        Ok(())
    }

    /// Takes the last event back out. Its values stay behind, as in [`Batch::push_record`].
    pub(crate) fn pop(&mut self) {
        self.events.pop();
    }

    fn push_map(
        &mut self,
        cursor: &mut Cursor<'_>,
        union: &'static [ValueKind],
        max_entries: u64,
    ) -> Result<(), DecodeError> {
        let mut blocks = MapBlocks::new(max_entries);
        while blocks.next_entry(cursor)? {
            let key_start = self.text.len();
            self.push_text(cursor.read_str("property key")?)?;
            let key_end = self.text.len();
            let value = match cursor.read_union(union, "property value union")? {
                ValueKind::Long => EntryValue::Long(cursor.read_long("long property")?),
                ValueKind::Double => EntryValue::Double(cursor.read_double("double property")?),
                ValueKind::String => {
                    self.push_text(cursor.read_str("string property")?)?;
                    EntryValue::String(self.text.len())
                }
                ValueKind::Bytes => {
                    let (start, end) = self.push_bytes(cursor.read_bytes("bytes property")?)?;
                    EntryValue::Bytes(start, end)
                }
                ValueKind::Null => EntryValue::Null,
            };
            self.entries.try_reserve(1).map_err(no_memory::<EntryRow>)?;
            self.entries.push(EntryRow {
                key_start,
                key_end,
                value,
            });
        }
        Ok(())
    }

    fn push_text(&mut self, value: &str) -> Result<(), DecodeError> {
        self.text
            .try_reserve(value.len())
            .map_err(|_| out_of_memory(value.len()))?;
        self.text.push_str(value);
        Ok(())
    }

    fn push_bytes(&mut self, value: &[u8]) -> Result<(usize, usize), DecodeError> {
        self.bytes
            .try_reserve(value.len())
            .map_err(|_| out_of_memory(value.len()))?;
        let start = self.bytes.len();
        self.bytes.extend_from_slice(value);
        Ok((start, self.bytes.len()))
    }

    fn text(&self, start: usize, end: usize) -> &str {
        self.text.get(start..end).unwrap_or_default()
    }

    fn bytes(&self, start: usize, end: usize) -> &[u8] {
        self.bytes.get(start..end).unwrap_or_default()
    }
}

fn no_memory<Row>(_: TryReserveError) -> DecodeError {
    out_of_memory(size_of::<Row>())
}

/// The error when a batch cannot grow by `bytes`. The reader puts in where the block is.
fn out_of_memory(bytes: usize) -> DecodeError {
    DecodeError::AllocationFailed { offset: 0, bytes }
}

/// One event: a view into its [`Batch`].
#[derive(Debug, Clone, Copy)]
pub struct Event<'b> {
    batch: &'b Batch,
    row: &'b EventRow,
}

impl<'b> Event<'b> {
    /// `SequenceNumber`.
    #[must_use]
    pub fn sequence_number(&self) -> i64 {
        self.row.sequence_number
    }

    /// `Offset`, as stored.
    #[must_use]
    pub fn offset(&self) -> &'b str {
        self.batch.text(self.row.text_start, self.row.offset_end)
    }

    /// `EnqueuedTimeUtc`, as stored.
    #[must_use]
    pub fn enqueued_time_utc(&self) -> &'b str {
        self.batch.text(self.row.offset_end, self.row.time_end)
    }

    /// `SystemProperties`, in the order stored, duplicate keys included.
    pub fn system_properties(
        &self,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        self.entries(self.row.entries_start, self.row.system_end)
    }

    /// `Properties`, in the order stored, duplicate keys included.
    pub fn properties(
        &self,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        self.entries(self.row.system_end, self.row.entries_end)
    }

    /// `Body`: `None` for the union's `null`, which differs from an empty body.
    #[must_use]
    pub fn body(&self) -> Option<&'b [u8]> {
        self.row
            .body
            .map(|(start, end)| self.batch.bytes(start, end))
    }

    fn entries(
        &self,
        start: usize,
        end: usize,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        let batch = self.batch;
        let rows = batch.entries.get(start..end).unwrap_or_default();
        rows.iter().map(move |entry| {
            let value = match entry.value {
                EntryValue::Long(value) => PropertyValue::Long(value),
                EntryValue::Double(value) => PropertyValue::Double(value),
                EntryValue::String(end) => PropertyValue::String(batch.text(entry.key_end, end)),
                EntryValue::Bytes(start, end) => PropertyValue::Bytes(batch.bytes(start, end)),
                EntryValue::Null => PropertyValue::Null,
            };
            (batch.text(entry.key_start, entry.key_end), value)
        })
    }
}
