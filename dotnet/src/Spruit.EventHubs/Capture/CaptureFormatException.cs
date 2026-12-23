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
    private CaptureFormatException(CaptureError error, long? offset, string message)
        : base(message)
    {
        Error = error;
        Offset = offset;
    }

    /// <summary>What is wrong.</summary>
    public CaptureError Error { get; }

    /// <summary>
    /// Where the faulty value starts in the bytes being read (the file, for its header). For a map block that ends before its
    /// size, where its entries ended. Null for a fault that has no place, such as a missing schema.
    /// </summary>
    public long? Offset { get; }

    /// <summary>Throws the exception. It is made here and not by the callers, which keeps their own code small and fast.</summary>
    [DoesNotReturn]
    public static void Throw(CaptureError error, long? offset, string message) =>
        throw new CaptureFormatException(error, offset, message);
}
