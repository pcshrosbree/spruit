//! The generic fallback of decision 0012, for valid files with any other writer schema.
//!
//! The generic reader reads the header and the block framing with this crate's own checks and
//! [`Limits`], exactly as the specialised reader does, and asks `apache-avro` only to decode each
//! record's datum from the block's bounded data. Inside a datum, only the library's own
//! allocation limit applies; bounds of this crate's own on a generic datum are deferred.

use apache_avro::Schema;
use apache_avro::reader::datum::GenericDatumReader;
use apache_avro::schema::{InnerDecimalSchema, UuidSchema};
use apache_avro::types::Value;

use crate::blocks::BlockFraming;
use crate::container::ContainerReader;
use crate::error::DecodeError;
use crate::header::Header;
use crate::limits::Limits;
use crate::schema::{SchemaForm, parse_schema};

/// A file opened by [`read_file`]: by the specialised reader when its writer schema is an
/// expected Capture schema, and by the generic reader otherwise.
#[derive(Debug)]
#[expect(
    clippy::large_enum_variant,
    reason = "there is one for each open file, and it is moved once"
)]
pub enum FileReader<'f> {
    /// The specialised reader.
    Capture(ContainerReader<'f>),
    /// The generic reader, yielding one generic value per record. Boxed because it is larger
    /// than the other variant; it is one allocation per file, on a path that allocates for every
    /// value anyway.
    Generic(Box<GenericReader<'f>>),
}

/// Opens a container file held in memory, with the `null` or `deflate` codec.
///
/// The header and every block's framing and decompression are read and checked by this crate,
/// under `limits`, whichever reader the schema selects. For a writer schema other than the
/// expected Capture schemas, `apache-avro` decodes each record from the block's data; inside a
/// record it applies only its own allocation limit, and [`Limits::max_map_entries`] does not
/// apply. A block's record count is bounded by [`Limits::max_block_records`] for both readers,
/// which is what bounds a block of records that take no bytes.
///
/// # Errors
///
/// Any [`DecodeError`] for a malformed header, an unsupported codec included.
pub fn read_file(input: &[u8], limits: Limits) -> Result<FileReader<'_>, DecodeError> {
    let header = Header::read(input, &limits)?;
    let schema = parse_schema(header.schema_json)?;
    Ok(match SchemaForm::of(&schema) {
        Some(form) => FileReader::Capture(ContainerReader::new(input, &header, form, limits)),
        None => FileReader::Generic(Box::new(GenericReader::new(input, &header, schema, limits))),
    })
}

/// Reads a file of any writer schema, one generic [`Value`] per record, with `apache-avro`
/// decoding each record from the block data this crate has framed and decompressed.
///
/// It yields every record of every block, then `None`. As for the specialised reader, a block's
/// last record comes back as an error if bytes follow it, and the reader stops after the first
/// error, so an error ends it before the records it has not reached.
pub struct GenericReader<'f> {
    framing: BlockFraming<'f>,
    schema: Schema,
    min_record_bytes: usize,
    block: Option<BlockState>,
    done: bool,
}

/// Where the generic reader is in the current block.
#[derive(Debug, Clone, Copy)]
struct BlockState {
    offset: usize,
    left: u64,
    index: u64,
    pos: usize,
}

impl std::fmt::Debug for GenericReader<'_> {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("GenericReader")
            .field("min_record_bytes", &self.min_record_bytes)
            .field("block", &self.block)
            .field("done", &self.done)
            .finish_non_exhaustive()
    }
}

impl<'f> GenericReader<'f> {
    /// Reads and checks the header, under `limits`, for a file of any writer schema.
    ///
    /// # Errors
    ///
    /// Any [`DecodeError`] for a malformed header, an unsupported codec included.
    pub fn open(input: &'f [u8], limits: Limits) -> Result<Self, DecodeError> {
        let header = Header::read(input, &limits)?;
        let schema = parse_schema(header.schema_json)?;
        Ok(Self::new(input, &header, schema, limits))
    }

    fn new(input: &'f [u8], header: &Header<'f>, schema: Schema, limits: Limits) -> Self {
        Self {
            framing: BlockFraming::new(input, header, limits),
            min_record_bytes: min_datum_bytes(&schema),
            schema,
            block: None,
            done: false,
        }
    }

    /// The file's writer schema.
    #[must_use]
    pub fn writer_schema(&self) -> &Schema {
        &self.schema
    }

    /// Decodes the next record of the current block.
    fn read_record(&self, block: &mut BlockState) -> Result<Value, DecodeError> {
        let data = self.framing.data();
        let mut rest = data.get(block.pos..).unwrap_or_default();
        let before = rest.len();
        // A record allocates here anyway; the reader built for it is small beside its value.
        let value = GenericDatumReader::builder(&self.schema)
            .build()
            .and_then(|reader| reader.read_value(&mut rest))
            .map_err(|error| DecodeError::InRecord {
                block_offset: block.offset,
                record: block.index,
                source: Box::new(generic(&error)),
            })?;
        block.pos = block.pos.saturating_add(before.saturating_sub(rest.len()));
        block.left = block.left.saturating_sub(1);
        block.index = block.index.saturating_add(1);
        // guard: generic-block-trailing-bytes
        if block.left == 0 && !rest.is_empty() {
            return Err(DecodeError::BlockTrailingBytes {
                offset: block.offset,
                extra: rest.len(),
            });
        }
        Ok(value)
    }
}

impl Iterator for GenericReader<'_> {
    type Item = Result<Value, DecodeError>;

    fn next(&mut self) -> Option<Self::Item> {
        while !self.done {
            let mut block = match self.block {
                Some(block) if block.left > 0 => block,
                _ => match self.framing.next(self.min_record_bytes) {
                    Ok(Some(info)) => {
                        self.block = Some(BlockState {
                            offset: info.offset,
                            left: info.count,
                            index: 0,
                            pos: 0,
                        });
                        continue;
                    }
                    Ok(None) => {
                        self.done = true;
                        return None;
                    }
                    Err(error) => {
                        self.done = true;
                        return Some(Err(error));
                    }
                },
            };
            let record = self.read_record(&mut block);
            self.block = Some(block);
            self.done = record.is_err();
            return Some(record);
        }
        None
    }
}

fn generic(error: &apache_avro::Error) -> DecodeError {
    DecodeError::Generic {
        message: error.to_string(),
    }
}

/// The fewest bytes a datum of `schema` can take, for the block count check. A lower bound: a
/// named reference counts as 0, since it is not followed.
fn min_datum_bytes(schema: &Schema) -> usize {
    match schema {
        Schema::Null | Schema::Ref { .. } => 0,
        Schema::Fixed(fixed) | Schema::Duration(fixed) => fixed.size,
        Schema::Decimal(decimal) => match &decimal.inner {
            InnerDecimalSchema::Fixed(fixed) => fixed.size,
            InnerDecimalSchema::Bytes => 1,
        },
        Schema::Uuid(UuidSchema::Fixed(fixed)) => fixed.size,
        Schema::Float => 4,
        Schema::Double => 8,
        Schema::Record(record) => record
            .fields
            .iter()
            .map(|field| min_datum_bytes(&field.schema))
            .fold(0, usize::saturating_add),
        // The branch index, then the smallest branch.
        Schema::Union(union) => union
            .variants()
            .iter()
            .map(min_datum_bytes)
            .min()
            .unwrap_or(0)
            .saturating_add(1),
        // A length, count, index or variable-length integer: at least one byte.
        Schema::Boolean
        | Schema::Int
        | Schema::Long
        | Schema::Bytes
        | Schema::String
        | Schema::Array(_)
        | Schema::Map(_)
        | Schema::Enum(_)
        | Schema::BigDecimal
        | Schema::Uuid(_)
        | Schema::Date
        | Schema::TimeMillis
        | Schema::TimeMicros
        | Schema::TimestampMillis
        | Schema::TimestampMicros
        | Schema::TimestampNanos
        | Schema::LocalTimestampMillis
        | Schema::LocalTimestampMicros
        | Schema::LocalTimestampNanos => 1,
    }
}
