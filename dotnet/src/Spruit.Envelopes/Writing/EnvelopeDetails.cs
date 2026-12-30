namespace Spruit.Envelopes.Writing;

/// <summary>What a program says of an event that is to get a number.</summary>
/// <remarks>It is no record: the text of a record holds all its public values, and a key can name a person.</remarks>
internal readonly struct EnvelopeDetails
{
    /// <summary>What kind of event it is, such as <c>com.example.reading</c>.</summary>
    internal required string Type { get; init; }

    /// <summary>Where it comes from: a URI reference, such as <c>/plant-7/line-2</c>.</summary>
    internal required string Source { get; init; }

    /// <summary>The event's identifier. Without one, the writer makes it from the run and the number.</summary>
    internal string? Id { get; init; }

    /// <summary>What the program chose the partition by.</summary>
    internal string? PartitionKey { get; init; }

    /// <summary>The content type that the program gives the message. The writer looks at it, and doesn't set it.</summary>
    internal string? ContentType { get; init; }

    /// <summary>Further attributes of CloudEvents, such as <c>subject</c> and <c>time</c>, without a prefix.</summary>
    internal IReadOnlyDictionary<string, string>? Attributes { get; init; }
}
