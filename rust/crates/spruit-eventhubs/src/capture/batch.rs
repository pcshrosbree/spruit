//! Stored events in a batch that owns their memory (decision 0036).
//!
//! All text goes into one [`String`], and all byte strings and bodies into one [`Vec`]. A row for each event and
//! one for each property say where its values are. Text is checked to be UTF-8 once, before it is added.

use super::property_value::PropertyValue;

/// What an event counts towards a batch's limit, besides its values.
pub(crate) const EVENT_CHARGE: usize = 96;
/// What a property counts towards a batch's limit, besides its key and value.
pub(crate) const PROPERTY_CHARGE: usize = 40;

/// Events with their values, independent of the file that they came from. A batch can be filled again, and then
/// keeps the memory it has.
#[derive(Debug)]
pub(crate) struct Batch {
    max_bytes: usize,
    /// What counts towards the limit so far. An event that is not ended still counts.
    held: usize,
    text: String,
    bytes: Vec<u8>,
    events: Vec<EventRow>,
    system_properties: Vec<PropertyRow>,
    properties: Vec<PropertyRow>,
}

/// Why a batch takes no more.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum BatchError {
    /// It would go over this limit.
    #[error("over the limit of {0} bytes")]
    TooLarge(usize),
    /// There is no memory for this many more bytes.
    #[error("no memory for {0} bytes")]
    Allocation(usize),
}

/// A range of the batch's text, bytes or rows.
#[derive(Debug, Clone, Copy)]
struct Span {
    start: usize,
    end: usize,
}

#[derive(Debug, Clone, Copy)]
struct EventRow {
    sequence_number: i64,
    offset: Span,
    enqueued_time_utc: Span,
    system_properties: Span,
    properties: Span,
    /// `None` for a null body.
    body: Option<Span>,
}

#[derive(Debug, Clone, Copy)]
struct PropertyRow {
    key: Span,
    value: StoredValue,
}

#[derive(Debug, Clone, Copy)]
enum StoredValue {
    Long(i64),
    Double(f64),
    String(Span),
    Bytes(Span),
    Null,
}

impl Batch {
    /// An empty batch that takes nothing until [`Batch::clear`] gives it a limit.
    pub(crate) fn new() -> Self {
        Self {
            max_bytes: 0,
            held: 0,
            text: String::new(),
            bytes: Vec::new(),
            events: Vec::new(),
            system_properties: Vec::new(),
            properties: Vec::new(),
        }
    }

    #[cfg_attr(
        not(any(test, fuzzing)),
        expect(dead_code, reason = "for the tests and the fuzz target")
    )]
    pub(crate) fn len(&self) -> usize {
        self.events.len()
    }

    /// The events, in the order stored.
    pub(crate) fn events(&self) -> impl ExactSizeIterator<Item = Event<'_>> {
        self.events.iter().map(|row| Event { batch: self, row })
    }

    /// The same values once more, in memory of their own.
    #[cfg(feature = "storage")]
    pub(crate) fn copied(&self) -> Result<Self, BatchError> {
        let mut text = String::new();
        text.try_reserve_exact(self.text.len())
            .map_err(|_| BatchError::Allocation(self.text.len()))?;
        text.push_str(&self.text);
        Ok(Self {
            max_bytes: self.max_bytes,
            held: self.held,
            text,
            bytes: copied_rows(&self.bytes)?,
            events: copied_rows(&self.events)?,
            system_properties: copied_rows(&self.system_properties)?,
            properties: copied_rows(&self.properties)?,
        })
    }

    /// Empties the batch, which then refuses to grow over `max_bytes`. Its values count with their size, and each event
    /// and property with a fixed charge, so that both languages refuse the same block.
    ///
    /// The buffers keep their memory, and grow only for a block that needs more than any before it. That memory does not
    /// count here: each of the five buffers can have been the large one in another block.
    pub(crate) fn clear(&mut self, max_bytes: usize) {
        self.max_bytes = max_bytes;
        self.held = 0;
        self.text.clear();
        self.bytes.clear();
        self.events.clear();
        self.system_properties.clear();
        self.properties.clear();
    }

    /// Whether nothing is left in any buffer, not even a value that no event refers to.
    #[cfg(test)]
    pub(crate) fn holds_nothing(&self) -> bool {
        self.text.is_empty()
            && self.bytes.is_empty()
            && self.events.is_empty()
            && self.system_properties.is_empty()
            && self.properties.is_empty()
    }

    /// Starts a new event. It becomes part of the batch with [`NewEvent::end`]; until then, and if it is dropped
    /// before, no event refers to its values.
    pub(crate) fn start_event(
        &mut self,
        sequence_number: i64,
        offset: &str,
        enqueued_time_utc: &str,
    ) -> Result<NewEvent<'_>, BatchError> {
        self.take_room(EVENT_CHARGE)?;
        let row = EventRow {
            sequence_number,
            offset: self.push_text(offset)?,
            enqueued_time_utc: self.push_text(enqueued_time_utc)?,
            system_properties: Span::empty_at(self.system_properties.len()),
            properties: Span::empty_at(self.properties.len()),
            body: None,
        };
        Ok(NewEvent { batch: self, row })
    }

    /// Counts `more` towards the limit, before it is added.
    fn take_room(&mut self, more: usize) -> Result<(), BatchError> {
        let held = self.held.saturating_add(more);
        if held > self.max_bytes {
            return Err(BatchError::TooLarge(self.max_bytes));
        }
        self.held = held;
        Ok(())
    }

    fn push_text(&mut self, value: &str) -> Result<Span, BatchError> {
        self.take_room(value.len())?;
        self.text
            .try_reserve(value.len())
            .map_err(|_| BatchError::Allocation(value.len()))?;
        let start = self.text.len();
        self.text.push_str(value);
        Ok(Span {
            start,
            end: self.text.len(),
        })
    }

    fn push_bytes(&mut self, value: &[u8]) -> Result<Span, BatchError> {
        self.take_room(value.len())?;
        self.bytes
            .try_reserve(value.len())
            .map_err(|_| BatchError::Allocation(value.len()))?;
        let start = self.bytes.len();
        self.bytes.extend_from_slice(value);
        Ok(Span {
            start,
            end: self.bytes.len(),
        })
    }

    fn property_row(
        &mut self,
        key: &str,
        value: PropertyValue<'_>,
    ) -> Result<PropertyRow, BatchError> {
        self.take_room(PROPERTY_CHARGE)?;
        let key = self.push_text(key)?;
        let value = match value {
            PropertyValue::Long(value) => StoredValue::Long(value),
            PropertyValue::Double(value) => StoredValue::Double(value),
            PropertyValue::String(value) => StoredValue::String(self.push_text(value)?),
            PropertyValue::Bytes(value) => StoredValue::Bytes(self.push_bytes(value)?),
            PropertyValue::Null => StoredValue::Null,
        };
        Ok(PropertyRow { key, value })
    }

    // Every span was made by the methods above and stays inside its buffer, so the defaults below are never used.

    fn text(&self, span: Span) -> &str {
        self.text.get(span.start..span.end).unwrap_or_default()
    }

    fn bytes(&self, span: Span) -> &[u8] {
        self.bytes.get(span.start..span.end).unwrap_or_default()
    }

    fn entries<'b>(
        &'b self,
        rows: &'b [PropertyRow],
        span: Span,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        let rows = rows.get(span.start..span.end).unwrap_or_default();
        rows.iter().map(|row| self.entry(row))
    }

    fn entry(&self, row: &PropertyRow) -> (&str, PropertyValue<'_>) {
        let value = match row.value {
            StoredValue::Long(value) => PropertyValue::Long(value),
            StoredValue::Double(value) => PropertyValue::Double(value),
            StoredValue::String(span) => PropertyValue::String(self.text(span)),
            StoredValue::Bytes(span) => PropertyValue::Bytes(self.bytes(span)),
            StoredValue::Null => PropertyValue::Null,
        };
        (self.text(row.key), value)
    }

    /// The entry at `index` of the rows that `span` names.
    fn entry_at<'b>(
        &'b self,
        rows: &'b [PropertyRow],
        span: Span,
        index: usize,
    ) -> Option<(&'b str, PropertyValue<'b>)> {
        let row = rows.get(span.start..span.end)?.get(index)?;
        Some(self.entry(row))
    }
}

impl Span {
    fn empty_at(start: usize) -> Self {
        Self { start, end: start }
    }
}

/// Adds one row, with memory asked for in a way that can fail.
pub(crate) fn push_row<Row>(rows: &mut Vec<Row>, row: Row) -> Result<(), BatchError> {
    rows.try_reserve(1)
        .map_err(|_| BatchError::Allocation(size_of::<Row>()))?;
    rows.push(row);
    Ok(())
}

#[cfg(feature = "storage")]
pub(crate) fn copied_rows<Row: Copy>(rows: &[Row]) -> Result<Vec<Row>, BatchError> {
    let mut copy = Vec::new();
    copy.try_reserve_exact(rows.len())
        .map_err(|_| BatchError::Allocation(size_of_val(rows)))?;
    copy.extend_from_slice(rows);
    Ok(copy)
}

/// An event that is being added to a [`Batch`].
#[derive(Debug)]
pub(crate) struct NewEvent<'b> {
    batch: &'b mut Batch,
    row: EventRow,
}

impl NewEvent<'_> {
    /// Adds an entry to `SystemProperties`, after the ones already there.
    pub(crate) fn system_property(
        &mut self,
        key: &str,
        value: PropertyValue<'_>,
    ) -> Result<(), BatchError> {
        let row = self.batch.property_row(key, value)?;
        push_row(&mut self.batch.system_properties, row)?;
        self.row.system_properties.end = self.batch.system_properties.len();
        Ok(())
    }

    /// Adds an entry to `Properties`, after the ones already there.
    pub(crate) fn property(
        &mut self,
        key: &str,
        value: PropertyValue<'_>,
    ) -> Result<(), BatchError> {
        let row = self.batch.property_row(key, value)?;
        push_row(&mut self.batch.properties, row)?;
        self.row.properties.end = self.batch.properties.len();
        Ok(())
    }

    /// Ends the event with its body, `None` for a null one, and makes it the batch's last event.
    pub(crate) fn end(mut self, body: Option<&[u8]>) -> Result<(), BatchError> {
        self.row.body = body.map(|body| self.batch.push_bytes(body)).transpose()?;
        push_row(&mut self.batch.events, self.row)
    }
}

/// One event: a view into its [`Batch`].
#[derive(Debug, Clone, Copy)]
pub(crate) struct Event<'b> {
    batch: &'b Batch,
    row: &'b EventRow,
}

impl<'b> Event<'b> {
    /// `SequenceNumber`.
    pub(crate) fn sequence_number(&self) -> i64 {
        self.row.sequence_number
    }

    /// `Offset`, as stored.
    pub(crate) fn offset(&self) -> &'b str {
        self.batch.text(self.row.offset)
    }

    /// `EnqueuedTimeUtc`, as stored.
    #[cfg_attr(
        not(test),
        expect(
            dead_code,
            reason = "no event has it (EVENT-4); the tests show that it is read past correctly"
        )
    )]
    pub(crate) fn enqueued_time_utc(&self) -> &'b str {
        self.batch.text(self.row.enqueued_time_utc)
    }

    /// `SystemProperties`, in the order stored, with every repeated key.
    pub(crate) fn system_properties(
        &self,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        self.batch
            .entries(&self.batch.system_properties, self.row.system_properties)
    }

    /// `Properties`, in the order stored, with every repeated key.
    pub(crate) fn properties(
        &self,
    ) -> impl ExactSizeIterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        self.batch
            .entries(&self.batch.properties, self.row.properties)
    }

    /// The entry at `index` of `SystemProperties`, in the order stored.
    pub(crate) fn system_property(&self, index: usize) -> Option<(&'b str, PropertyValue<'b>)> {
        self.batch.entry_at(
            &self.batch.system_properties,
            self.row.system_properties,
            index,
        )
    }

    /// The entry at `index` of `Properties`, in the order stored.
    pub(crate) fn property(&self, index: usize) -> Option<(&'b str, PropertyValue<'b>)> {
        self.batch
            .entry_at(&self.batch.properties, self.row.properties, index)
    }

    /// `Body`. `None` is a null body, which is not the same as an empty one.
    pub(crate) fn body(&self) -> Option<&'b [u8]> {
        self.row.body.map(|span| self.batch.bytes(span))
    }
}

/// The charges cover the rows, so that the limit also bounds what a batch holds.
const _: () = assert!(
    size_of::<EventRow>() <= EVENT_CHARGE && size_of::<PropertyRow>() <= PROPERTY_CHARGE,
    "a row takes more than its charge"
);
