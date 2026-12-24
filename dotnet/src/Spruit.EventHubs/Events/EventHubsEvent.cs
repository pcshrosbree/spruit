using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Events;

/// <summary>
/// An event as a program gets it, by the rules in <c>spec/event-model.md</c>. It has memory of its own: whoever has it can
/// keep it (decision 0036). It takes over the values that it keeps from the stored event, and not the stored event itself:
/// that would keep the dropped values in memory too.
/// </summary>
internal sealed class EventHubsEvent
{
    /// <summary>The event's place in its partition.</summary>
    public required long SequenceNumber { get; init; }

    /// <summary>When the hub took the event, in whole milliseconds, in UTC.</summary>
    public required DateTimeOffset EnqueuedTime { get; init; }

    /// <summary>
    /// The greatest enqueued time so far in this read (MERGE-2). It travels with the event and is not a part of it (EVENT-3).
    /// </summary>
    public required DateTimeOffset MergeTime { get; init; }

    /// <summary>
    /// The offset, never empty. The reader needs it for its checks, also when the program did not ask for it (EVENT-5).
    /// </summary>
    public required string Offset { get; init; }

    /// <summary>The partition key, or null if the event has none (EVENT-17).</summary>
    public required string? PartitionKey { get; init; }

    /// <summary>
    /// The body. Null is no body, which is not the same as an empty one (EVENT-6). It can be an encoded AMQP section, and
    /// nothing in the file says so (EVENT-7).
    /// </summary>
    public required ReadOnlyMemory<byte>? Body { get; init; }

    /// <summary>The application properties, each key once, in no promised order.</summary>
    public required StoredProperty[] Properties { get; init; }

    /// <summary>The annotations, each key once, in no promised order. None has a null value.</summary>
    public required StoredProperty[] Annotations { get; init; }

    /// <summary>The fields of the properties section, or null if none is set (EVENT-10).</summary>
    public required MessageFields? Fields { get; init; }

    /// <summary>
    /// The keys whose values were dropped, in no promised order. Each pair of place and key is there once (EVENT-14).
    /// </summary>
    public required DroppedKey[] Dropped { get; init; }
}
