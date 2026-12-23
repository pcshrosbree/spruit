//! Why a Capture file could not be decoded.

/// The first fault met in a file. An offset is a position in the bytes being read: the file, for its header and the
/// framing of its blocks, or a block's decompressed data, for a record. No variant holds an event's contents.
#[derive(Debug, PartialEq, Eq, thiserror::Error)]
pub(crate) enum DecodeError {
    /// The file does not start, at byte 0, with `Obj` and the version byte 1.
    #[error("not an Avro object container file: bad magic bytes at byte 0")]
    BadMagic,
    /// A value runs past the end of its input: the file, a block's data, or the declared
    /// end of a sized map block.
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
    #[error("header metadata key {key} appears again at byte {offset}")]
    DuplicateMetadataKey {
        /// Where the second key's bytes start, after its length.
        offset: usize,
        /// The repeated key.
        key: &'static str,
    },
    /// The header has no `avro.schema`.
    #[error("header has no avro.schema")]
    MissingSchema,
    /// The header names a codec other than `null` or `deflate`.
    #[error("unsupported codec \"{name}\" at byte {offset}")]
    UnsupportedCodec {
        /// Where the name's bytes start, after its length.
        offset: usize,
        /// The start of the name, with every byte that is not printable ASCII escaped.
        name: String,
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
    /// A block's record count is negative.
    #[error("negative record count {count} at byte {offset}")]
    NegativeBlockCount {
        /// Where the block, and with it the count, starts.
        offset: usize,
        /// The count read.
        count: i64,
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
    /// A block is longer than the limit, as stored.
    #[error("block data at byte {offset} is {size} bytes, over the limit of {limit}")]
    BlockTooLarge {
        /// Where its size starts.
        offset: usize,
        /// The size read.
        size: usize,
        /// The limit.
        limit: usize,
    },
    /// The bytes after a block's data are not the file's sync marker.
    #[error("the block ending at byte {offset} is not followed by the file's sync marker")]
    BadSyncMarker {
        /// Where the marker starts.
        offset: usize,
    },
    /// A block's data is not valid deflate.
    #[error("the deflate stream at byte {offset} is corrupt")]
    DeflateCorrupt {
        /// Where the stream starts.
        offset: usize,
    },
    /// A block's data ends before its deflate stream does.
    #[error("the deflate stream at byte {offset} is cut short")]
    DeflateTruncated {
        /// Where the stream starts.
        offset: usize,
    },
    /// Bytes follow the end of a block's deflate stream.
    #[error("the deflate stream at byte {offset} is followed by other bytes in its block")]
    DeflateTrailingData {
        /// Where the stream starts. Not every decompressor can say where it ends.
        offset: usize,
    },
    /// A block is longer than the limit once it is decompressed.
    #[error("the deflate stream at byte {offset} holds more than the limit of {limit} bytes")]
    DecompressedBlockTooLarge {
        /// Where the stream starts.
        offset: usize,
        /// The limit.
        limit: usize,
    },
    /// A block grows by more than the limit when it is decompressed.
    #[error("the deflate stream at byte {offset} grows to more than {limit} times its size")]
    CompressionRatioExceeded {
        /// Where the stream starts.
        offset: usize,
        /// The limit.
        limit: usize,
    },
    /// A file's blocks are longer than the limit once they are decompressed.
    #[error(
        "the deflate stream at byte {offset} takes its file over the limit of {limit} decompressed bytes"
    )]
    DecompressedFileTooLarge {
        /// Where the stream that goes over the limit starts.
        offset: usize,
        /// The limit.
        limit: u64,
    },
    /// A block claims more records than its data can hold.
    #[error("block at byte {offset} claims {count} records in {available} bytes")]
    BlockCountExceedsData {
        /// Where the block starts.
        offset: usize,
        /// The count read.
        count: u64,
        /// The bytes of its data, decompressed.
        available: usize,
    },
    /// Bytes follow a block's last record.
    #[error("{extra} bytes follow the last record of the block at byte {offset}")]
    BlockTrailingBytes {
        /// Where the block starts.
        offset: usize,
        /// How many there are.
        extra: usize,
    },
    /// A block's events are more than one batch may hold.
    #[error("the record at byte {offset} takes its batch over the limit of {limit} bytes")]
    BatchTooLarge {
        /// Where the record starts.
        offset: usize,
        /// The limit.
        limit: usize,
    },
    /// There is no memory for a block's data or its events.
    #[error("no memory for {bytes} bytes, needed at byte {offset}")]
    AllocationFailed {
        /// Where the deflate stream or the record starts.
        offset: usize,
        /// The bytes asked for.
        bytes: usize,
    },
}

/// Why a block could not be read.
#[derive(Debug, PartialEq, Eq, thiserror::Error)]
pub(crate) enum BlockError {
    /// The fault is in the file itself: in the block's framing or its compression, or bytes that no record uses.
    #[error(transparent)]
    File(#[from] DecodeError),
    /// The fault is in a record.
    #[error("record {record} of the block at byte {block_offset}: {fault}")]
    Record {
        /// Where the block starts in the file.
        block_offset: usize,
        /// Which record of the block, counted from 0.
        record: u64,
        /// What is wrong. Its offset is a position in the block's decompressed data.
        fault: DecodeError,
    },
}
