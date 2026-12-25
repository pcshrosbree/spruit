namespace Spruit.EventHubs;

/// <summary>
/// Why a Capture file is refused. There can be more values later, so code that reads one has to cope with a value that it does
/// not know.
/// </summary>
public enum CaptureError
{
    /// <summary>The file does not start with <c>Obj</c> and the version byte 1.</summary>
    BadMagic,

    /// <summary>The magic bytes, a number or a sync marker run past the end of their input.</summary>
    Truncated,

    /// <summary>A variable-length integer is longer than ten bytes, or does not fit in 64 bits.</summary>
    VarintOverflow,

    /// <summary>A length or size is negative.</summary>
    NegativeLength,

    /// <summary>A length or size runs past the end of its input.</summary>
    LengthExceedsInput,

    /// <summary>A string, a metadata key or the writer schema is not valid UTF-8.</summary>
    InvalidUtf8,

    /// <summary><c>avro.schema</c> or <c>avro.codec</c> appears twice.</summary>
    DuplicateMetadataKey,

    /// <summary>The header has no <c>avro.schema</c>.</summary>
    MissingSchema,

    /// <summary>
    /// The writer schema is not valid JSON, or an object in it has the same key twice, an escape is half of a surrogate pair
    /// without the other half, objects and arrays are nested more than 64 deep, or its text starts with a byte order mark.
    /// </summary>
    InvalidSchema,

    /// <summary>
    /// The writer schema is not one of the two that Spruit knows from Event Hubs Capture. Those have the same six fields, and
    /// differ only in whether an application property can be null.
    /// </summary>
    UnexpectedSchema,

    /// <summary>The header names a codec other than <c>null</c> or <c>deflate</c>.</summary>
    UnsupportedCodec,

    /// <summary>The count of a map block is the lowest <c>long</c>, whose absolute value does not fit in a <c>long</c>.</summary>
    MapCountOverflow,

    /// <summary>A map block claims more entries than its bytes can hold.</summary>
    MapCountExceedsData,

    /// <summary>The entries of a map block end before the size that it gives.</summary>
    MapBlockSizeMismatch,

    /// <summary>A union index names no branch of its union.</summary>
    UnionIndexOutOfRange,

    /// <summary>A block's record count is negative.</summary>
    NegativeBlockCount,

    /// <summary>The bytes after a block's data are not the file's sync marker.</summary>
    BadSyncMarker,

    /// <summary>A block's data is not valid deflate, or ends before the stream does.</summary>
    DeflateCorrupt,

    /// <summary>Bytes follow the end of a block's deflate stream.</summary>
    DeflateTrailingData,

    /// <summary>A block claims more records than its data can hold.</summary>
    BlockCountExceedsData,

    /// <summary>Bytes follow a block's last record.</summary>
    BlockTrailingBytes,

    /// <summary>
    /// The file goes over one of the decoder's limits. It need not be damaged. <see cref="CaptureFormatException.Limit"/> says
    /// which one, and <see cref="CaptureFormatException.LimitValue"/> gives its value.
    /// </summary>
    LimitExceeded,

    /// <summary>
    /// The block could be decoded, but the sequence number of an event is not greater than that of the event before it in the
    /// file.
    /// </summary>
    SequenceNumberNotRising,

    /// <summary>The block could be decoded, but an event has no enqueued time, or none that can be used.</summary>
    EnqueuedTimeUnusable,

    /// <summary>
    /// The block could be decoded, but an event has an empty offset. That is the event's offset in Event Hubs, which Spruit needs
    /// for its checks. A program cannot get it from an event yet.
    /// </summary>
    OffsetUnusable,
}
