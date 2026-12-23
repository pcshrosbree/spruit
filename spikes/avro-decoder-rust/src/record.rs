//! One Capture record, decoded in place from a block's data.

use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::map_blocks::MapBlocks;
use crate::schema::{SchemaForm, ValueKind};

/// The branches of the `Body` union, `["null","bytes"]`.
pub(crate) const BODY_UNION: &[bool] = &[false, true];

/// One record of the six-field Capture schema. Strings, byte strings and the body borrow from the
/// block's data; nothing is copied.
#[derive(Debug, Clone)]
pub struct CaptureRecord<'b> {
    /// `SequenceNumber`.
    pub sequence_number: i64,
    /// `Offset`, as stored: Capture writes decimal digits.
    pub offset: &'b str,
    /// `EnqueuedTimeUtc`, as stored: Capture writes text such as `12/17/2026 10:21:14 PM`.
    pub enqueued_time_utc: &'b str,
    /// `SystemProperties`.
    pub system_properties: PropertyMap<'b>,
    /// `Properties`, the application properties.
    pub properties: PropertyMap<'b>,
    /// `Body`: `None` for the union's `null`, which differs from an empty body.
    pub body: Option<&'b [u8]>,
}

/// One property value.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum PropertyValue<'b> {
    /// `long`
    Long(i64),
    /// `double`
    Double(f64),
    /// `string`
    String(&'b str),
    /// `bytes`
    Bytes(&'b [u8]),
    /// `null`: only in a union that has the branch.
    Null,
}

/// A property map, already checked, whose entries are decoded again as they are iterated, so
/// that decoding a record allocates nothing.
#[derive(Debug, Clone, Copy)]
pub struct PropertyMap<'b> {
    data: &'b [u8],
    start: usize,
    len: u64,
    union: &'static [ValueKind],
    max_entries: u64,
}

impl<'b> PropertyMap<'b> {
    /// The number of entries, duplicate keys included.
    #[must_use]
    pub fn len(&self) -> u64 {
        self.len
    }

    /// Whether the map has no entries.
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    /// The entries, in the order stored. Duplicate keys are not merged.
    #[must_use]
    pub fn iter(&self) -> PropertyIter<'b> {
        PropertyIter {
            cursor: Cursor::at(self.data, self.start),
            blocks: MapBlocks::new(self.max_entries),
            union: self.union,
            failed: false,
        }
    }

    /// Reads and checks a map at the cursor, leaving the cursor after it.
    pub(crate) fn read(
        cursor: &mut Cursor<'b>,
        union: &'static [ValueKind],
        max_entries: u64,
    ) -> Result<Self, DecodeError> {
        let start = cursor.pos();
        let mut blocks = MapBlocks::new(max_entries);
        let mut len: u64 = 0;
        while blocks.next_entry(cursor)? {
            read_entry(cursor, union)?;
            len = len.saturating_add(1);
        }
        Ok(Self {
            data: cursor.data(),
            start,
            len,
            union,
            max_entries,
        })
    }
}

impl<'b> IntoIterator for &PropertyMap<'b> {
    type Item = Result<(&'b str, PropertyValue<'b>), DecodeError>;
    type IntoIter = PropertyIter<'b>;

    fn into_iter(self) -> Self::IntoIter {
        self.iter()
    }
}

/// Iterates a [`PropertyMap`]. The map was checked when its record was decoded, so an error here
/// means a bug in the decoder, not bad input; it is still returned, not hidden.
#[derive(Debug, Clone)]
pub struct PropertyIter<'b> {
    cursor: Cursor<'b>,
    blocks: MapBlocks<'b>,
    union: &'static [ValueKind],
    failed: bool,
}

impl<'b> Iterator for PropertyIter<'b> {
    type Item = Result<(&'b str, PropertyValue<'b>), DecodeError>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.failed {
            return None;
        }
        let entry = match self.blocks.next_entry(&mut self.cursor) {
            Ok(false) => return None,
            Ok(true) => read_entry(&mut self.cursor, self.union),
            Err(error) => Err(error),
        };
        self.failed = entry.is_err();
        Some(entry)
    }
}

fn read_entry<'b>(
    cursor: &mut Cursor<'b>,
    union: &'static [ValueKind],
) -> Result<(&'b str, PropertyValue<'b>), DecodeError> {
    let key = cursor.read_str("property key")?;
    let value = match cursor.read_union(union, "property value union")? {
        ValueKind::Long => PropertyValue::Long(cursor.read_long("long property")?),
        ValueKind::Double => PropertyValue::Double(cursor.read_double("double property")?),
        ValueKind::String => PropertyValue::String(cursor.read_str("string property")?),
        ValueKind::Bytes => PropertyValue::Bytes(cursor.read_bytes("bytes property")?),
        ValueKind::Null => PropertyValue::Null,
    };
    Ok((key, value))
}

/// Decodes one record at the cursor. // HOT: once per record.
pub(crate) fn read_record<'b>(
    cursor: &mut Cursor<'b>,
    form: SchemaForm,
    max_map_entries: u64,
) -> Result<CaptureRecord<'b>, DecodeError> {
    let sequence_number = cursor.read_long("SequenceNumber")?;
    let offset = cursor.read_str("Offset")?;
    let enqueued_time_utc = cursor.read_str("EnqueuedTimeUtc")?;
    let system_properties =
        PropertyMap::read(cursor, form.system_properties_union(), max_map_entries)?;
    let properties = PropertyMap::read(cursor, form.properties_union(), max_map_entries)?;
    let body = if cursor.read_union(BODY_UNION, "Body union")? {
        Some(cursor.read_bytes("Body")?)
    } else {
        None
    };
    Ok(CaptureRecord {
        sequence_number,
        offset,
        enqueued_time_utc,
        system_properties,
        properties,
        body,
    })
}
