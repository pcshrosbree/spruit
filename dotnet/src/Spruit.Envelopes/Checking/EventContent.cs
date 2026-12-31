namespace Spruit.Envelopes.Checking;

/// <summary>What whoever read an event says of values that the reader dropped from it (EVENT-14).</summary>
internal enum DroppedValues
{
    /// <summary>Nobody has said it. Then the event can't be compared. It is also what a forgotten word comes to.</summary>
    NotKnown,

    /// <summary>The reader says that it dropped none.</summary>
    None,

    /// <summary>The reader dropped at least one, so nobody knows whether two events were equal there.</summary>
    Some,
}

/// <summary>
/// The parts of one event that count when two events are compared (CHECK-14). It borrows them all, and they have to stay as they are until the check has
/// taken the event.
/// </summary>
/// <remarks>Each part is required, so that a caller who leaves one out doesn't build: two events that differ only there would look the same.</remarks>
internal readonly ref struct EventContent
{
    /// <summary>The partition key of the common view, or null if there is none.</summary>
    internal required string? PartitionKey { get; init; }

    /// <summary>The fields of the properties section that are there, under their hyphenated names, each once and in any order.</summary>
    internal required ReadOnlySpan<NamedValue> Fields { get; init; }

    /// <summary>All application properties, each name once and in any order.</summary>
    internal required ReadOnlySpan<NamedValue> Properties { get; init; }

    /// <summary>All annotations that the common view has, each name once and in any order.</summary>
    internal required ReadOnlySpan<NamedValue> Annotations { get; init; }

    /// <summary>
    /// Whether there is a body. No body isn't an empty one. It stands apart from the bytes, since C# quietly makes empty memory of a null where it
    /// expects an array.
    /// </summary>
    internal required bool HasBody { get; init; }

    /// <summary>The bytes of the body, if there is one.</summary>
    internal required ReadOnlySpan<byte> Body { get; init; }

    /// <summary>Whether a value was dropped.</summary>
    internal required DroppedValues Dropped { get; init; }
}
