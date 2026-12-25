//! The kinds of [`CaptureFormatError`](super::format_error::CaptureFormatError).

/// Why a Capture file is refused. There can be more values later.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum CaptureErrorKind {
    /// The file does not start with `Obj` and the version byte 1.
    BadMagic,
    /// The magic bytes, a number or a sync marker run past the end of their input.
    Truncated,
    /// A variable-length integer is longer than ten bytes, or does not fit in 64 bits.
    VarintOverflow,
    /// A length or size is negative.
    NegativeLength,
    /// A length or size runs past the end of its input.
    LengthExceedsInput,
    /// A string, a metadata key or the writer schema is not valid UTF-8.
    InvalidUtf8,
    /// `avro.schema` or `avro.codec` appears twice.
    DuplicateMetadataKey,
    /// The header has no `avro.schema`.
    MissingSchema,
    /// The writer schema is not valid JSON, or an object in it has the same key twice, an escape is half of a surrogate pair
    /// without the other half, objects and arrays are nested more than 64 deep, or its text starts with a byte order mark.
    InvalidSchema,
    /// The writer schema is not one of the two that Spruit knows from Event Hubs Capture. Those have the same six fields, and
    /// differ only in whether an application property can be null.
    UnexpectedSchema,
    /// The header names a codec other than `null` or `deflate`.
    UnsupportedCodec,
    /// The count of a map block is the lowest `i64`, whose absolute value does not fit in an `i64`.
    MapCountOverflow,
    /// A map block claims more entries than its bytes can hold.
    MapCountExceedsData,
    /// The entries of a map block end before the size that it gives.
    MapBlockSizeMismatch,
    /// A union index names no branch of its union.
    UnionIndexOutOfRange,
    /// A block's record count is negative.
    NegativeBlockCount,
    /// The bytes after a block's data are not the file's sync marker.
    BadSyncMarker,
    /// A block's data is not valid deflate, or ends before the stream does.
    DeflateCorrupt,
    /// Bytes follow the end of a block's deflate stream.
    DeflateTrailingData,
    /// A block claims more records than its data can hold.
    BlockCountExceedsData,
    /// Bytes follow a block's last record.
    BlockTrailingBytes,
    /// The file goes over one of the decoder's limits. It need not be damaged.
    /// [`CaptureFormatError::limit`](crate::CaptureFormatError::limit) says which one, and its value.
    LimitExceeded,
    /// The block could be decoded, but the sequence number of an event is not greater than that of the event before it in the
    /// file.
    SequenceNumberNotRising,
    /// The block could be decoded, but an event has no enqueued time, or none that can be used.
    EnqueuedTimeUnusable,
    /// The block could be decoded, but an event has an empty offset. That is the event's offset in Event Hubs, which Spruit needs
    /// for its checks. A program cannot get it from an event yet.
    OffsetUnusable,
}
