using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>A file as the listing of a partition gives it, with its bytes.</summary>
/// <param name="Name">The blob's name, cleared of secrets.</param>
/// <param name="Bytes">All of its bytes. Empty if they cannot be had.</param>
internal sealed record ListedFile(string Name, ReadOnlyMemory<byte> Bytes)
{
    /// <summary>A file of which no bytes can be had.</summary>
    public ListedFile(string name, Unavailable why)
        : this(name, ReadOnlyMemory<byte>.Empty)
    {
        Why = why;
    }

    /// <summary>Why none of its bytes can be had, or null if they are there.</summary>
    public Unavailable? Why { get; }

    /// <summary>
    /// Reads the header. The read goes on with <paramref name="state"/>. Null if the file cannot be had: <see cref="Why"/>.
    /// </summary>
    /// <exception cref="CaptureFormatException">The header cannot be read.</exception>
    public CaptureFileReader? Open(CaptureLimits limits, ReadState state) =>
        Why is null ? new CaptureFileReader(Bytes, limits, state) : null;
}
