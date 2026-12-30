using System.Diagnostics.CodeAnalysis;

namespace Spruit.Envelopes;

/// <summary>What you say of an event that is to get a number. The rules are ENV-7 and ENV-8 of the format.</summary>
// It is no record: the text of a record holds all its public values, and a key can name a person.
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "It is what a call is given. Two with equal attributes in two dictionaries would not be equal."
)]
public readonly struct EnvelopeDetails
{
    /// <summary>What kind of event it is, such as <c>com.example.reading</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Where it comes from: a URI reference, such as <c>/plant-7/line-2</c>.</summary>
    public required string Source { get; init; }

    /// <summary>The event's identifier. Without one, Spruit makes it from the run and the number.</summary>
    public string? Id { get; init; }

    /// <summary>The key by which you chose the partition, if you did.</summary>
    public string? PartitionKey { get; init; }

    /// <summary>The content type that you give the message. Spruit looks at it, and doesn't set it.</summary>
    public string? ContentType { get; init; }

    /// <summary>Further attributes of CloudEvents, such as <c>subject</c> and <c>time</c>, without a prefix.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}
