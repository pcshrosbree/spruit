using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>What a program's own function throws in a test.</summary>
public sealed class ProgramException : Exception
{
    /// <summary>Makes one without a text.</summary>
    public ProgramException() { }

    /// <summary>Makes one with a text.</summary>
    /// <param name="message">The text.</param>
    public ProgramException(string message)
        : base(message) { }

    /// <summary>Makes one with a text and a cause.</summary>
    /// <param name="message">The text.</param>
    /// <param name="innerException">The cause.</param>
    public ProgramException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>The properties that an event got, for a test to look at.</summary>
internal sealed class Sent
{
    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);

    internal Sent(WrittenEnvelope envelope)
    {
        foreach ((string name, string text) in envelope)
        {
            _texts.Add(name["cloudEvents:".Length..], text);
        }
    }

    internal string? this[string field] => _texts.GetValueOrDefault(field);

    /// <summary>What a reader makes of the event.</summary>
    internal Envelope Read(string? contentType = null) =>
        Envelope.Read(_texts, contentType, static (texts, name) =>
            name.StartsWith("cloudEvents:", StringComparison.Ordinal)
            && texts.TryGetValue(name["cloudEvents:".Length..], out string? text)
                ? EnvelopeProperty.FromText(text)
                : EnvelopeProperty.Absent
        );
}
