namespace Spruit.EventHubs;

/// <summary>
/// An event of an Event Hubs partition, with the values of the common view, which a Capture file and the hub both have.
/// It has memory of its own, so a program can keep it as long as it likes.
/// </summary>
/// <remarks>The event's offset in Event Hubs is not among the values yet.</remarks>
// It takes over the values that it keeps from the stored event, and not the stored event itself: that would keep the dropped
// values in memory too (decision 0036).
public sealed class EventHubsEvent
{
    internal EventHubsEvent() { }

    /// <summary>
    /// The event's place in its partition. Numbers rise, with holes: never expect the last one plus 1, and never count events by
    /// subtracting.
    /// </summary>
    public long SequenceNumber { get; internal init; }

    /// <summary>When the hub took the event, in whole milliseconds, in UTC. It can go backwards within a partition.</summary>
    public DateTimeOffset EnqueuedTime { get; internal init; }

    /// <summary>
    /// The greatest enqueued time so far in this read (MERGE-2). It travels with the event and is not a part of it (EVENT-3).
    /// </summary>
    internal DateTimeOffset MergeTime { get; init; }

    /// <summary>
    /// The offset, never empty. The reader needs it for its checks. A program gets it only if it asks for it (EVENT-5).
    /// </summary>
    internal string Offset { get; init; } = "";

    /// <summary>
    /// The partition key, or null if the event has none. For an event sent through Kafka's endpoint with a key, it is that key
    /// read as UTF-8, or null if the key is not text. The key's bytes are among the <see cref="Annotations"/>.
    /// </summary>
    public string? PartitionKey { get; internal init; }

    /// <summary>
    /// The body. It is empty if the event has an empty body, and also if it has none: those are different events, and
    /// <see cref="HasBody"/> tells them apart. If the sender used another kind of AMQP body than plain data, the bytes can be an
    /// encoded AMQP section, and nothing in a Capture file says so.
    /// </summary>
    public ReadOnlyMemory<byte> Body => StoredBody.GetValueOrDefault();

    /// <summary>
    /// Whether the event has a body. An event with an empty body has one. An event without a body is another event than that, and
    /// is rare.
    /// </summary>
    public bool HasBody => StoredBody.HasValue;

    /// <summary>The body as stored, or null for none. The two members above come from it, so that they always agree.</summary>
    internal ReadOnlyMemory<byte>? StoredBody { get; init; }

    /// <summary>The application properties, which the sender gave the event.</summary>
    public EventProperties Properties { get; internal init; }

    /// <summary>The message annotations that are not the hub's own. None has a null value.</summary>
    public EventProperties Annotations { get; internal init; }

    /// <summary>The fields of the message, such as its id. If the event has none, each of them is null.</summary>
    public MessageFields Fields { get; internal init; } = MessageFields.None;

    /// <summary>
    /// The keys whose values the event has lost, each pair of place and key once, in no promised order. A key that cannot be used itself is
    /// null there. It is empty for almost every event.
    /// </summary>
    public IReadOnlyList<DroppedKey> Dropped { get; internal init; } = NothingDropped;

    /// <summary>The one list that the reader gives every event from which nothing was dropped. <see cref="FindProperty"/> tells it by its reference.</summary>
    internal static IReadOnlyList<DroppedKey> NothingDropped { get; } = [];

    /// <summary>Looks for an application property, and tells one that the event does not have from one whose value Spruit dropped.</summary>
    /// <remarks>
    /// <para>
    /// Use <see cref="EventProperties.TryGetValue"/> if a dropped value may count as none. Annotations and fields that were dropped do not
    /// count here.
    /// </para>
    /// <para>
    /// If a property's name could not be used, <see cref="Dropped"/> has an entry without a key, and that fits no name. A 64-bit number
    /// without a sign, from 2^63 on, comes out of a Capture file as a negative one, and counts as present.
    /// </para>
    /// </remarks>
    /// <param name="name">The property's name. It is compared exactly.</param>
    /// <param name="value">
    /// The value, which can be a null that the sender gave. If the property is absent or was dropped, this is a null value too.
    /// </param>
    /// <returns>Whether the property is there, is absent, or was dropped.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    public PropertyPresence FindProperty(string name, out PropertyValue value)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Properties.TryGetValue(name, out value))
        {
            return PropertyPresence.Present;
        }
        // Almost every event ends here, without a call through the interface.
        if (ReferenceEquals(Dropped, NothingDropped))
        {
            return PropertyPresence.Absent;
        }
        // Cold: of the reader's events, only one that lost something comes here. By index, since a foreach over the interface allocates.
        for (int i = 0; i < Dropped.Count; i++)
        {
            DroppedKey dropped = Dropped[i];
            if (dropped.Place is DroppedPlace.Property && string.Equals(dropped.Key, name, StringComparison.Ordinal))
            {
                return PropertyPresence.Dropped;
            }
        }
        return PropertyPresence.Absent;
    }
}
