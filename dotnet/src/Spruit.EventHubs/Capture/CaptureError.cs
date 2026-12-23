namespace Spruit.EventHubs.Capture;

/// <summary>
/// Why a Capture file is refused. Each value is an error of <c>spec/capture-file.md</c> (CAP-33), except the two
/// limits, whose names are still open there.
/// </summary>
internal enum CaptureError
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

    /// <summary>A metadata key or value is longer than its limit.</summary>
    MetadataEntryTooLarge,

    /// <summary><c>avro.schema</c> or <c>avro.codec</c> appears twice.</summary>
    DuplicateMetadataKey,

    /// <summary>The header has no <c>avro.schema</c>.</summary>
    MissingSchema,

    /// <summary>The header names a codec other than <c>null</c> or <c>deflate</c>.</summary>
    UnsupportedCodec,

    /// <summary>The count of a map block is the lowest <c>long</c>, whose absolute value does not fit in a <c>long</c>.</summary>
    MapCountOverflow,

    /// <summary>A map has more entries than its limit.</summary>
    MapTooLarge,

    /// <summary>A map block claims more entries than its bytes can hold.</summary>
    MapCountExceedsData,

    /// <summary>The entries of a map block end before the size that it gives.</summary>
    MapBlockSizeMismatch,

    /// <summary>A union index names no branch of its union.</summary>
    UnionIndexOutOfRange,
}
