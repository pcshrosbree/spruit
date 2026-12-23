//! The decoder's error type.

/// Why a file could not be decoded. Offsets are byte offsets: into the file for the header and
/// the block framing, and into the block's decoded data for a record, which
/// [`DecodeError::InRecord`] wraps with the block's file offset.
#[derive(Debug, thiserror::Error)]
#[non_exhaustive]
pub enum DecodeError {
    /// The file does not start with `Obj` and the version byte 1.
    #[error("not an Avro object container file: bad magic bytes")]
    BadMagic,
    /// A value runs past the end of its input: the file for the header and the block framing,
    /// the block's decoded data for a record, or the declared end of a sized map block.
    #[error("{what} at byte {offset} runs past the end of its input at byte {end}")]
    Truncated {
        /// Where the value starts.
        offset: usize,
        /// Where the input ends.
        end: usize,
        /// The value being read.
        what: &'static str,
    },
    /// A variable-length integer is longer than ten bytes or does not fit in 64 bits.
    #[error("variable-length integer at byte {offset} overflows 64 bits")]
    VarintOverflow {
        /// Where the integer starts.
        offset: usize,
    },
    /// A length or size is negative.
    #[error("negative length {value} for {what} at byte {offset}")]
    NegativeLength {
        /// Where the length starts.
        offset: usize,
        /// The value read.
        value: i64,
        /// What it is the length of.
        what: &'static str,
    },
    /// A length or size runs past the end of the input.
    #[error("{what} at byte {offset} claims {length} bytes, but {available} remain")]
    LengthExceedsInput {
        /// Where the length starts.
        offset: usize,
        /// The length read.
        length: u64,
        /// The bytes left in the input.
        available: usize,
        /// What it is the length of.
        what: &'static str,
    },
    /// A string, a header metadata key or the writer schema is not valid UTF-8.
    #[error("{what} at byte {offset} is not valid UTF-8")]
    InvalidUtf8 {
        /// Where the string's bytes start, after its length.
        offset: usize,
        /// Which string.
        what: &'static str,
    },
    /// A metadata key or value is longer than the limit.
    #[error("header metadata entry at byte {offset} is {length} bytes, over the limit of {limit}")]
    MetadataEntryTooLarge {
        /// Where its length starts.
        offset: usize,
        /// The length read.
        length: u64,
        /// The limit.
        limit: usize,
    },
    /// `avro.schema` or `avro.codec` appears twice in the header.
    #[error("header metadata key {key} appears twice")]
    DuplicateMetadataKey {
        /// The repeated key.
        key: &'static str,
    },
    /// The header has no `avro.schema`.
    #[error("header has no avro.schema")]
    MissingSchema,
    /// The header names a codec other than `null` or `deflate`.
    #[error("unsupported codec {name:?}")]
    UnsupportedCodec {
        /// The codec named, lossily converted to UTF-8.
        name: String,
    },
    /// The writer schema is not a valid Avro schema.
    #[error("the writer schema is not a valid Avro schema: {message}")]
    InvalidSchema {
        /// The parser's message.
        message: String,
    },
    /// The writer schema is valid but is not one the specialised decoder handles.
    /// [`ContainerReader::open`](crate::ContainerReader::open) and
    /// [`BatchReader::open`](crate::BatchReader::open) return this; [`read_file`](crate::read_file)
    /// opens the generic reader instead.
    #[error("the writer schema is not an expected Capture schema")]
    UnexpectedSchema,
    /// A block's record count is negative.
    #[error("negative record count {count} in the block at byte {offset}")]
    NegativeBlockCount {
        /// Where the block starts.
        offset: usize,
        /// The count read.
        count: i64,
    },
    /// A block's size is over the limit.
    #[error("block at byte {offset} is {size} bytes, over the limit of {limit}")]
    BlockTooLarge {
        /// Where the block starts.
        offset: usize,
        /// The size read.
        size: u64,
        /// The limit.
        limit: usize,
    },
    /// A block claims more records than the limit.
    #[error("block at byte {offset} claims {count} records, over the limit of {limit}")]
    BlockTooManyRecords {
        /// Where the block starts.
        offset: usize,
        /// The count read.
        count: u64,
        /// The limit.
        limit: u64,
    },
    /// A block claims more records than its data could hold.
    #[error("block at byte {offset} claims {count} records in {data_bytes} bytes")]
    BlockCountExceedsData {
        /// Where the block starts.
        offset: usize,
        /// The count read.
        count: u64,
        /// The size of the block's decoded data.
        data_bytes: usize,
    },
    /// The 16 bytes after a block are not the header's sync marker.
    #[error("bad sync marker after the block at byte {offset}")]
    BadSyncMarker {
        /// Where the block starts.
        offset: usize,
    },
    /// A deflate block's data is not a valid raw deflate stream.
    #[error("deflate data of the block at byte {offset} is corrupt")]
    DeflateCorrupt {
        /// Where the block starts.
        offset: usize,
    },
    /// A deflate block's stream ends before its final block.
    #[error("deflate data of the block at byte {offset} is truncated")]
    DeflateTruncated {
        /// Where the block starts.
        offset: usize,
    },
    /// Bytes follow the end of a deflate block's stream.
    #[error("{extra} bytes follow the deflate stream of the block at byte {offset}")]
    DeflateTrailingData {
        /// Where the block starts.
        offset: usize,
        /// How many bytes follow.
        extra: usize,
    },
    /// A deflate block decompresses to more than the per-block limit.
    #[error("block at byte {offset} decompresses to more than {limit} bytes")]
    DecompressedTooLarge {
        /// Where the block starts.
        offset: usize,
        /// The limit.
        limit: usize,
    },
    /// A deflate block expands by more than the ratio limit.
    #[error("block at byte {offset} expands by more than {ratio} times")]
    CompressionRatioExceeded {
        /// Where the block starts.
        offset: usize,
        /// The ratio limit.
        ratio: usize,
    },
    /// The file's deflate blocks together decompress to more than the file's budget.
    #[error("block at byte {offset} takes the file over its decompression budget of {limit} bytes")]
    FileBudgetExceeded {
        /// Where the block starts.
        offset: usize,
        /// The budget.
        limit: u64,
    },
    /// The buffer for a deflate block's decompressed data, or a [`Batch`](crate::Batch), could not
    /// be grown.
    #[error("could not allocate {bytes} bytes for the block at byte {offset}")]
    AllocationFailed {
        /// Where the block starts.
        offset: usize,
        /// The whole size asked for, for decompression; the bytes to add, for a batch.
        bytes: usize,
    },
    /// A map's block count cannot be negated (it is `i64::MIN`).
    #[error("map block count at byte {offset} overflows")]
    MapCountOverflow {
        /// Where the count starts.
        offset: usize,
    },
    /// A map has more entries than the limit.
    #[error("map at byte {offset} has more than {limit} entries")]
    MapTooLarge {
        /// Where the offending map block starts.
        offset: usize,
        /// The limit.
        limit: u64,
    },
    /// A map block claims more entries than its bytes could hold: the bytes left in its input,
    /// or its declared size for a block that has one.
    #[error("map block at byte {offset} claims {count} entries in {available} bytes")]
    MapCountExceedsData {
        /// Where the map block starts.
        offset: usize,
        /// The count read.
        count: u64,
        /// The bytes the block can use.
        available: usize,
    },
    /// A map block with a byte size did not end where its size said.
    #[error("map block ending at byte {offset} was declared to end at byte {declared_end}")]
    MapBlockSizeMismatch {
        /// Where the block's entries ended.
        offset: usize,
        /// Where its size said they end.
        declared_end: usize,
    },
    /// A union branch index is outside the union.
    #[error("union index {index} for {what} at byte {offset} is outside 0..{branches}")]
    UnionIndexOutOfRange {
        /// Where the index starts.
        offset: usize,
        /// The index read.
        index: i64,
        /// The number of branches.
        branches: usize,
        /// Which union.
        what: &'static str,
    },
    /// A block's data has bytes left after its last record, or a block of no records has data.
    /// It is reported in place of the block's last record, or by `next_block` for a block of no
    /// records.
    #[error("{extra} bytes follow the last record of the block at byte {offset}")]
    BlockTrailingBytes {
        /// Where the block starts.
        offset: usize,
        /// How many bytes are left.
        extra: usize,
    },
    /// A record could not be decoded.
    #[error("record {record} of the block at byte {block_offset}: {source}")]
    InRecord {
        /// Where the block starts in the file.
        block_offset: usize,
        /// The record's index in the block.
        record: u64,
        /// What went wrong; its offset is into the block's decoded data.
        source: Box<DecodeError>,
    },
    /// `apache-avro` could not decode a record for the generic reader. The generic reader wraps
    /// it in [`DecodeError::InRecord`].
    #[error("generic Avro reader: {message}")]
    Generic {
        /// The library's message.
        message: String,
    },
}

impl DecodeError {
    /// The error itself, with any [`DecodeError::InRecord`] context removed.
    #[must_use]
    pub fn root(&self) -> &Self {
        match self {
            Self::InRecord { source, .. } => source.root(),
            other => other,
        }
    }
}
