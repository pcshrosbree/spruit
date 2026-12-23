//! Why a Capture file could not be decoded.

/// The first fault met in a file. An offset is a position in the bytes being read: the file, for its
/// header. No variant holds an event's contents.
#[derive(Debug, PartialEq, Eq, thiserror::Error)]
pub(crate) enum DecodeError {
    /// The file does not start, at byte 0, with `Obj` and the version byte 1.
    #[error("not an Avro object container file: bad magic bytes at byte 0")]
    BadMagic,
    /// A value runs past the end of its input: the file, or the declared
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
}
