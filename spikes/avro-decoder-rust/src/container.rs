//! The specialised reader: a whole container file in memory, read block by block.

use crate::blocks::BlockFraming;
use crate::cursor::Cursor;
use crate::error::DecodeError;
use crate::header::{Codec, Header};
use crate::limits::Limits;
use crate::record::{CaptureRecord, read_record};
use crate::schema::{SchemaForm, parse_schema};

/// The fewest bytes one record can take: one each for the sequence number, the two string
/// lengths, the two maps' end markers and the body's union index.
const MIN_RECORD_BYTES: usize = 6;

/// Reads a container file whose writer schema is one of the expected Capture schemas.
///
/// # Validation
///
/// [`ContainerReader::next_block`] checks a block's framing: its count, size, sync marker and
/// decompression, and that a block of no records has no data. A block's records are checked only
/// as [`Records`] reads them. The last record of a block comes back as an error if bytes follow
/// it, so a caller that reads exactly [`Block::count`] records has checked the whole block. A
/// caller that reads fewer, or none, has not.
#[derive(Debug)]
pub struct ContainerReader<'f> {
    framing: BlockFraming<'f>,
    form: SchemaForm,
}

impl<'f> ContainerReader<'f> {
    /// Reads and checks the header.
    ///
    /// # Errors
    ///
    /// [`DecodeError::UnexpectedSchema`] if the header is valid but its writer schema is not an
    /// expected Capture schema; any other variant if the header is malformed.
    pub fn open(input: &'f [u8], limits: Limits) -> Result<Self, DecodeError> {
        let header = Header::read(input, &limits)?;
        let schema = parse_schema(header.schema_json)?;
        let form = SchemaForm::of(&schema).ok_or(DecodeError::UnexpectedSchema)?;
        Ok(Self::new(input, &header, form, limits))
    }

    pub(crate) fn new(
        input: &'f [u8],
        header: &Header<'f>,
        form: SchemaForm,
        limits: Limits,
    ) -> Self {
        Self {
            framing: BlockFraming::new(input, header, limits),
            form,
        }
    }

    /// The expected schema the file was written with.
    #[must_use]
    pub fn form(&self) -> SchemaForm {
        self.form
    }

    /// The file's codec.
    #[must_use]
    pub fn codec(&self) -> Codec {
        self.framing.codec()
    }

    /// Reads the next block, or `None` at the end of the file. With the `null` codec the
    /// block's records borrow from the file's buffer; with `deflate`, from a buffer this reader
    /// reuses for every block. The block's records are not checked until they are read (see
    /// "Validation" on [`ContainerReader`]).
    ///
    /// # Errors
    ///
    /// Any [`DecodeError`] for a malformed block. After an error, the reader's position is
    /// unspecified and it should not be read further.
    pub fn next_block(&mut self) -> Result<Option<Block<'_>>, DecodeError> {
        let Some(info) = self.framing.next(MIN_RECORD_BYTES)? else {
            return Ok(None);
        };
        let max_map_entries = self.framing.limits().max_map_entries;
        Ok(Some(Block {
            records: Records {
                cursor: Cursor::new(self.framing.data()),
                left: info.count,
                index: 0,
                form: self.form,
                max_map_entries,
                block_offset: info.offset,
                done: false,
            },
        }))
    }
}

/// One block of records.
#[derive(Debug)]
pub struct Block<'b> {
    records: Records<'b>,
}

impl<'b> Block<'b> {
    /// The number of records the block claims.
    #[must_use]
    pub fn count(&self) -> u64 {
        self.records.left
    }

    /// The block's records. If bytes follow the last record, the iterator returns an error in
    /// its place.
    #[must_use]
    pub fn records(self) -> Records<'b> {
        self.records
    }
}

/// Iterates the records of a [`Block`]. It yields up to [`Block::count`] items and stops after
/// the first error, so a record that does not decode ends it early. If every record decodes, it
/// yields exactly [`Block::count`] items, the last of which is an error if bytes follow the last
/// record.
#[derive(Debug)]
pub struct Records<'b> {
    cursor: Cursor<'b>,
    left: u64,
    index: u64,
    form: SchemaForm,
    max_map_entries: u64,
    block_offset: usize,
    done: bool,
}

impl<'b> Iterator for Records<'b> {
    type Item = Result<CaptureRecord<'b>, DecodeError>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.done || self.left == 0 {
            return None;
        }
        let record = read_record(&mut self.cursor, self.form, self.max_map_entries);
        self.left = self.left.saturating_sub(1);
        let index = self.index;
        self.index = self.index.saturating_add(1);
        let record = match record {
            Ok(record) => record,
            Err(error) => {
                self.done = true;
                return Some(Err(DecodeError::InRecord {
                    block_offset: self.block_offset,
                    record: index,
                    source: Box::new(error),
                }));
            }
        };
        if self.left == 0 {
            self.done = true;
            let extra = self.cursor.remaining();
            // guard: block-trailing-bytes
            if extra > 0 {
                return Some(Err(DecodeError::BlockTrailingBytes {
                    offset: self.block_offset,
                    extra,
                }));
            }
        }
        Some(Ok(record))
    }
}
