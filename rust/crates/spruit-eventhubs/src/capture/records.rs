//! The records of one block, read into a [`Batch`].

use super::batch::{Batch, BatchError};
use super::cursor::Cursor;
use super::error::DecodeError;
use super::limits::{self, CaptureLimitName};
use super::map_blocks::MapBlocks;
use super::property_value::PropertyValue;

/// A type that has a value of its own, such as a member of a property map's union.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ValueKind {
    Long,
    Double,
    String,
    Bytes,
    Null,
}

impl ValueKind {
    /// The name that Avro gives the type.
    pub(crate) fn avro_name(self) -> &'static str {
        match self {
            Self::Long => "long",
            Self::Double => "double",
            Self::String => "string",
            Self::Bytes => "bytes",
            Self::Null => "null",
        }
    }
}

const DOCUMENTED_UNION: &[ValueKind] = &[
    ValueKind::Long,
    ValueKind::Double,
    ValueKind::String,
    ValueKind::Bytes,
];
const OBSERVED_UNION: &[ValueKind] = &[
    ValueKind::Long,
    ValueKind::Double,
    ValueKind::String,
    ValueKind::Bytes,
    ValueKind::Null,
];
/// The members of the `Body` union: whether each one has bytes.
const BODY_UNION: &[bool] = &[false, true];

/// Which of the two expected schemas a file has (CAP-10).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum CaptureSchema {
    /// The one that Microsoft documents.
    Documented,
    /// The one in real files, with `null` as a fifth member of the `Properties` union.
    Observed,
}

impl CaptureSchema {
    /// The union of the values in `SystemProperties`, the same in both schemas.
    pub(crate) const SYSTEM_PROPERTIES_UNION: &'static [ValueKind] = DOCUMENTED_UNION;

    /// The union of the values in `Properties`.
    pub(crate) fn properties_union(self) -> &'static [ValueKind] {
        match self {
            Self::Documented => DOCUMENTED_UNION,
            Self::Observed => OBSERVED_UNION,
        }
    }
}

/// The fault that ended the reading of a block's records.
#[derive(Debug)]
pub(crate) struct RecordFault {
    /// Which record of the block, counted from 0.
    pub(crate) record: u64,
    /// What is wrong. Its offset is a position in the block's data.
    pub(crate) fault: DecodeError,
}

/// Reads `count` records from the start of `data`, adds them to `batch`, and returns how many bytes they took.
/// After a fault, the batch has the records before it.
pub(crate) fn read_records(
    data: &[u8],
    count: u64,
    schema: CaptureSchema,
    max_map_entries: u64,
    batch: &mut Batch,
) -> Result<usize, RecordFault> {
    let mut cursor = Cursor::new(data);
    for record in 0..count {
        read_record(&mut cursor, schema, max_map_entries, batch)
            .map_err(|fault| RecordFault { record, fault })?;
    }
    Ok(cursor.pos())
}

/// Reads one record at the cursor into a new last event of `batch`. // HOT: once per record.
fn read_record(
    cursor: &mut Cursor<'_>,
    schema: CaptureSchema,
    max_map_entries: u64,
    batch: &mut Batch,
) -> Result<(), DecodeError> {
    let start = cursor.pos();
    let full = |error| match error {
        BatchError::TooLarge(limit) => DecodeError::LimitExceeded {
            offset: start,
            limit: CaptureLimitName::BatchBytes,
            value: limits::to_u64(limit),
        },
        BatchError::Allocation(bytes) => DecodeError::AllocationFailed {
            offset: start,
            bytes,
        },
    };
    let sequence_number = cursor.read_long("SequenceNumber")?;
    let offset = cursor.read_str("Offset")?;
    let enqueued_time_utc = cursor.read_str("EnqueuedTimeUtc")?;
    let mut event = batch
        .start_event(sequence_number, offset, enqueued_time_utc)
        .map_err(full)?;
    let mut entries = MapBlocks::new(CaptureLimitName::MapEntries, max_map_entries);
    while entries.next_entry(cursor)? {
        let (key, value) = read_entry(cursor, CaptureSchema::SYSTEM_PROPERTIES_UNION)?;
        event.system_property(key, value).map_err(full)?;
    }
    let mut entries = MapBlocks::new(CaptureLimitName::MapEntries, max_map_entries);
    while entries.next_entry(cursor)? {
        let (key, value) = read_entry(cursor, schema.properties_union())?;
        event.property(key, value).map_err(full)?;
    }
    let body = if cursor.read_union(BODY_UNION, "Body union")? {
        Some(cursor.read_bytes("Body")?)
    } else {
        None
    };
    event.end(body).map_err(full)
}

/// Reads a property's key and value. // HOT: once per property.
fn read_entry<'d>(
    cursor: &mut Cursor<'d>,
    union: &[ValueKind],
) -> Result<(&'d str, PropertyValue<'d>), DecodeError> {
    let key = cursor.read_str("property key")?;
    let value = match cursor.read_union(union, "property union")? {
        ValueKind::Long => PropertyValue::Long(cursor.read_long("long property")?),
        ValueKind::Double => PropertyValue::Double(cursor.read_double("double property")?),
        ValueKind::String => PropertyValue::String(cursor.read_str("string property")?),
        ValueKind::Bytes => PropertyValue::Bytes(cursor.read_bytes("bytes property")?),
        ValueKind::Null => PropertyValue::Null,
    };
    Ok((key, value))
}
