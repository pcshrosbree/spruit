using System.Diagnostics.CodeAnalysis;

namespace Spruit.Envelopes;

/// <summary>The event that closes a run (ENV-7). Send it as it is, to the partition of its <see cref="EventNumbering"/>, without a key.</summary>
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "Nobody compares two of them: it is sent and forgotten."
)]
public readonly struct ClosingEvent
{
    private static readonly byte[] s_emptyObject = [.. "{}"u8];

    internal ClosingEvent(WrittenEnvelope envelope) => Envelope = envelope;

    internal const string JsonContentType = "application/json";

    /// <summary>The content type to set on it.</summary>
#pragma warning disable CA1822 // It is a part of this event, as the body is, and a program takes all three from it.
    public string ContentType => JsonContentType;

    /// <summary>Its body: an empty object in JSON.</summary>
    public ReadOnlyMemory<byte> Body => s_emptyObject;
#pragma warning restore CA1822

    /// <summary>The properties to set on it.</summary>
    public WrittenEnvelope Envelope { get; }
}
