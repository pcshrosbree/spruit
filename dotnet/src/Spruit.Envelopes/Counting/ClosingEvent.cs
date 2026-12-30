using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Counting;

/// <summary>The event that closes a run (ENV-7). The program sends it as it is, without a key.</summary>
/// <param name="envelope">The properties to set on it.</param>
internal readonly struct ClosingEvent(WrittenEnvelope envelope)
{
    /// <summary>The content type of <see cref="Body"/>.</summary>
    internal const string JsonContentType = "application/json";

    /// <summary>An empty object in JSON.</summary>
    internal static ReadOnlyMemory<byte> Body { get; } = "{}"u8.ToArray();

    /// <summary>The properties to set on it.</summary>
    internal WrittenEnvelope Envelope => envelope;
}
