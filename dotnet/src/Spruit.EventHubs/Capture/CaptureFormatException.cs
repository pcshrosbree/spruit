using System.Diagnostics.CodeAnalysis;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// The first fault met in a Capture file, which ends the reading of that file. A file
/// also ends that way if it is sound but goes over a limit or uses another codec. The message holds no event's contents.
/// </summary>
#pragma warning disable CA1064 // Exceptions should be public. This one is internal, as the whole decoder is.
internal sealed class CaptureFormatException : Exception
#pragma warning restore CA1064
{
    private CaptureFormatException(CaptureError error, long? offset, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        Offset = offset;
    }

    /// <summary>What is wrong.</summary>
    public CaptureError Error { get; }

    /// <summary>
    /// Where the fault is, as a position in the file: where the faulty value starts or, for a fault in a record, where
    /// its block starts. For a map block of the header that ends before its size, where its entries ended. Null for a fault
    /// that has no place, such as a missing schema.
    /// </summary>
    /// <remarks>
    /// A fault in a record has an inner exception, the one thrown while the record was read. Its position is in the block's
    /// decompressed data: <see cref="DataOffset"/> of the outer one.
    /// </remarks>
    public long? Offset { get; }

    /// <summary>
    /// For a fault in a record, where the faulty value starts in the block's decompressed data; otherwise null. For a map
    /// block that ends before its size, where its entries ended.
    /// </summary>
    public long? DataOffset { get; private init; }

    /// <summary>For a fault in a record, which one of its block it is, counted from 0; otherwise null.</summary>
    public long? Record { get; private init; }

    /// <summary>For <see cref="CaptureError.LimitExceeded"/>, which limit; otherwise null.</summary>
    public CaptureLimitName? Limit { get; private init; }

    /// <summary>For <see cref="CaptureError.LimitExceeded"/>, the limit's value; otherwise null.</summary>
    public long? LimitValue { get; private init; }

    /// <summary>The same fault, met in this record of the block that starts at <paramref name="blockOffset"/>.</summary>
    public CaptureFormatException InRecord(long blockOffset, long record) =>
        new(Error, blockOffset, $"Record {record} of the block at byte {blockOffset}: {Message}", this)
        {
            DataOffset = Offset,
            Record = record,
            Limit = Limit,
            LimitValue = LimitValue,
        };

    /// <summary>Throws the exception. It is made here and not by the callers, which keeps their own code small and fast.</summary>
    [DoesNotReturn]
    public static void Throw(CaptureError error, long? offset, string message) =>
        throw new CaptureFormatException(error, offset, message);

    /// <summary>
    /// Throws the exception for a limit. <paramref name="what"/> is what goes over it, and <paramref name="offset"/> is where
    /// that starts, not where the count goes over.
    /// </summary>
    [DoesNotReturn]
    public static void ThrowLimit(CaptureLimitName limit, long value, long offset, string what) =>
        throw new CaptureFormatException(
            CaptureError.LimitExceeded,
            offset,
            $"{what} at byte {offset} goes over the limit {limit} of {value}."
        )
        {
            Limit = limit,
            LimitValue = value,
        };
}
