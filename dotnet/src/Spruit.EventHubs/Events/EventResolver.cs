using System.Text;
using System.Text.Unicode;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Events;

/// <summary>
/// Works out what the values of the events mean, block after block and file after file, and message after message from the hub, in one read.
/// For one caller at a time.
/// </summary>
/// <remarks>
/// Its input comes from bytes that others wrote. A value that cannot be kept is dropped and named (EVENT-14), and an event
/// without a usable number, time or offset is a fault.
/// </remarks>
internal sealed class EventResolver
{
    private const string EnqueuedTime = "x-opt-enqueued-time";
    private const string PartitionKey = "x-opt-partition-key";
    private const string KafkaKey = "x-opt-kafka-key";

    /// <summary>The name under which a dropped partition key is reported (EVENT-17).</summary>
    private const string PartitionKeyField = "partition-key";

    // Lists that are used again for each event. They keep the memory they have until Release.
    private readonly List<StoredProperty> _kept = [];
    private readonly List<DroppedKey> _dropped = [];

    private readonly KeyOrder _order = new();

    /// <summary>The greatest enqueued time so far in this read (MERGE-2).</summary>
    private DateTimeOffset? _mergeTime;

    /// <summary>
    /// The time of the event that has no usable offset. It is kept here and not returned, so that a good event costs nothing for
    /// it.
    /// </summary>
    private DateTimeOffset _timeWithoutOffset;

    /// <summary>Whether <see cref="Last"/> has come out of a block. Otherwise the read only starts after it.</summary>
    private bool _given;

    /// <summary>
    /// Where the event is with which the next one is compared: the last one that was found good, or the one after which the read
    /// starts. The number of the next one has to exceed its number (CAP-3).
    /// </summary>
    public EventPosition? Last { get; private set; }

    /// <summary>The number of the last event that was found good. The program may not have had it yet.</summary>
    public long? LastGiven => _given ? Last?.SequenceNumber : null;

    /// <summary>Starts the read after this event, which does not come out and gives no merge time (MERGE-3).</summary>
    public void GoOnAfter(EventPosition position)
    {
        Last = position;
        _given = false;
    }

    /// <summary>Starts with the merge time of a checkpoint (MERGE-3).</summary>
    public void StartAtMergeTime(DateTimeOffset mergeTime) => _mergeTime = mergeTime;

    /// <summary>Lets go of an event that the read has only started after.</summary>
    public void ForgetWhatWasNotGiven() => Last = _given ? Last : null;

    /// <summary>
    /// The enqueued time of an event that is only looked at, by the rule of EVENT-4. Null if it cannot be used.
    /// </summary>
    public static DateTimeOffset? EnqueuedTimeOf(StoredEvent stored)
    {
        DateTimeOffset? time = null;
        bool found = false;
        foreach (ref readonly StoredProperty entry in stored.SystemProperties.Span)
        {
            if (!string.Equals(entry.Key, EnqueuedTime, StringComparison.Ordinal))
            {
                continue;
            }
            if (found)
            {
                return null;
            }
            found = true;
            time = entry.Kind is PropertyKind.Long ? UtcTime.FromMilliseconds(entry.Long) : null;
        }
        return time;
    }

    /// <summary>
    /// Puts the events of a block into <paramref name="events"/>, in place of what was there, from the one at
    /// <paramref name="first"/> on. It ends at an event that stops the
    /// read. The list then has the good events before that one, which the program still gets (CAP-3).
    /// </summary>
    /// <remarks>
    /// The read is over after a fault, and no more events may come out. The caller can still use the resolver to judge the event
    /// at which a new read could start. Nothing here refuses more.
    /// </remarks>
    /// <returns>What is wrong and with which event, or null.</returns>
    public EventError? ResolveBlock(List<StoredEvent> block, List<EventHubsEvent> events, int first = 0)
    {
        events.Clear();
        try
        {
            return ResolveUpToFault(block, events, first);
        }
        finally
        {
            // Cleared after the last event too: a resolver that waits for the next block must not keep its values in memory.
            _dropped.Clear();
            _kept.Clear();
        }
    }

    /// <summary>Makes one event, such as the one that a message of the hub is.</summary>
    /// <returns>What is wrong with it, or null. The state is then as before.</returns>
    public EventFault? ResolveOne(StoredEvent stored, out EventHubsEvent? result)
    {
        try
        {
            return Resolve(stored, out result);
        }
        finally
        {
            _dropped.Clear();
            _kept.Clear();
        }
    }

    /// <summary>
    /// Gives back all memory that would be used again. The merge time and the last event's position stay. Allocates nothing, since nothing
    /// is in the lists between blocks.
    /// </summary>
    public void Release()
    {
        _dropped.TrimExcess();
        _kept.TrimExcess();
        _order.Release();
    }

    private EventError? ResolveUpToFault(List<StoredEvent> block, List<EventHubsEvent> events, int first)
    {
        for (int place = first; place < block.Count; place++)
        {
            StoredEvent stored = block[place];
            EventFault? fault = Resolve(stored, out EventHubsEvent? result);
            if (result is null)
            {
                DateTimeOffset? time = fault is EventFault.OffsetUnusable ? _timeWithoutOffset : null;
                return new EventError(fault.GetValueOrDefault(), place, stored.SequenceNumber, time);
            }
            events.Add(result);
        }
        return null;
    }

    /// <summary>
    /// Makes the event that a program gets. The faults are looked for in the order that CAP-3 gives: the number, the time, the
    /// offset.
    /// </summary>
    private EventFault? Resolve(StoredEvent stored, out EventHubsEvent? result)
    {
        result = null;
        if (stored.SequenceNumber <= Last?.SequenceNumber)
        {
            return EventFault.SequenceNumberNotRising;
        }
        _dropped.Clear();
        SystemValues system = ResolveSystemProperties(stored);
        if (system.EnqueuedTime is not DateTimeOffset enqueuedTime)
        {
            return EventFault.EnqueuedTimeUnusable;
        }
        if (stored.Offset.Length == 0)
        {
            _timeWithoutOffset = enqueuedTime;
            return EventFault.OffsetUnusable;
        }
        string? partitionKey = ChoosePartitionKey(ref system);
        StoredProperty[] properties = ResolveProperties(stored.Properties);
        if (stored.HasUnusablePropertyKey)
        {
            _dropped.Add(new DroppedKey(DroppedPlace.Property, null));
        }
        DateTimeOffset mergeTime = _mergeTime is DateTimeOffset before && before > enqueuedTime ? before : enqueuedTime;
        _mergeTime = mergeTime;
        Last = new EventPosition(stored.SequenceNumber, enqueuedTime);
        _given = true;
        result = new EventHubsEvent
        {
            SequenceNumber = stored.SequenceNumber,
            Offset = stored.Offset,
            StoredBody = stored.Body,
            EnqueuedTime = enqueuedTime,
            MergeTime = mergeTime,
            PartitionKey = partitionKey,
            Properties = new EventProperties(properties),
            Annotations = new EventProperties(system.Annotations),
            Fields = system.Fields ?? MessageFields.None,
            Dropped = _dropped.Count == 0 ? [] : Array.AsReadOnly(_dropped.ToArray()),
        };
        return null;
    }

    /// <summary>What the pass over the fields and the annotations finds.</summary>
    private struct SystemValues
    {
        /// <summary>Set only if the entry is there once, and is a time in range.</summary>
        public DateTimeOffset? EnqueuedTime;

        /// <summary>An entry that is there once, with bytes.</summary>
        public ReadOnlyMemory<byte>? KafkaKey;

        /// <summary>An entry that is there once and is not null.</summary>
        public StoredProperty? PartitionKey;
        public bool PartitionKeyRepeated;

        /// <summary>Null until the first field is set.</summary>
        public MessageFields? Fields;
        public StoredProperty[] Annotations;
    }

    /// <summary>Goes through the message's own fields, and then through <c>SystemProperties</c> (EVENT-10, EVENT-12, EVENT-15).</summary>
    private SystemValues ResolveSystemProperties(StoredEvent stored)
    {
        SystemValues values = default;
        ReadOnlySpan<StoredProperty> own = stored.Fields.Span;
        foreach (ref readonly StoredProperty field in own)
        {
            if (!MessageFields.TrySet(ref values.Fields, field))
            {
                _dropped.Add(new DroppedKey(DroppedPlace.Field, field.Key));
            }
        }
        _kept.Clear();
        ReadOnlySpan<StoredProperty> entries = stored.SystemProperties.Span;
        ReadOnlySpan<int> order = _order.Of(entries);
        for (int start = 0, end; start < entries.Length; start = end)
        {
            end = EndOfSameKey(entries, order, start);
            ref readonly StoredProperty entry = ref entries[order[start]];
            bool repeated = end - start > 1;
            switch (entry.Key)
            {
                case EnqueuedTime:
                    values.EnqueuedTime =
                        !repeated && entry.Kind is PropertyKind.Long ? UtcTime.FromMilliseconds(entry.Long) : null;
                    break;
                case PartitionKey:
                    values.PartitionKeyRepeated = repeated;
                    values.PartitionKey = !repeated && entry.Kind is not PropertyKind.Null ? entry : null;
                    break;
                // The hub's own, which a record has elsewhere or only live has. They are left out unchecked (EVENT-12).
                case "x-opt-sequence-number" or "x-opt-offset" or "x-opt-sequence-number-epoch":
                    break;
                // The message's own value of a field wins, also over a repeated annotation, and also if it was dropped.
                case string key when own.Length > 0 && IsIn(own, key):
                    break;
                default:
                    ResolveAnnotation(entry, repeated, ref values);
                    break;
            }
        }
        if (stored.HasUnusableAnnotationKey)
        {
            _dropped.Add(new DroppedKey(DroppedPlace.Annotation, null));
        }
        values.Annotations = _kept.Count == 0 ? [] : [.. _kept];
        return values;
    }

    /// <summary>Whether one of the message's own fields has this name. There are few, and none in a record.</summary>
    private static bool IsIn(ReadOnlySpan<StoredProperty> fields, string key)
    {
        foreach (ref readonly StoredProperty field in fields)
        {
            if (string.Equals(field.Key, key, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>An entry that is not the hub's own: a field, or an annotation.</summary>
    private void ResolveAnnotation(in StoredProperty entry, bool repeated, ref SystemValues values)
    {
        bool isField = MessageFields.Has(entry.Key);
        if (repeated)
        {
            _dropped.Add(new DroppedKey(isField ? DroppedPlace.Field : DroppedPlace.Annotation, entry.Key));
            return;
        }
        if (entry.Kind is PropertyKind.Null)
        {
            return;
        }
        if (isField)
        {
            if (!MessageFields.TrySet(ref values.Fields, entry))
            {
                _dropped.Add(new DroppedKey(DroppedPlace.Field, entry.Key));
            }
            return;
        }
        if (entry.IsUnusable || (entry.Kind is PropertyKind.String && LostValue.IsIn(entry.Text)))
        {
            _dropped.Add(new DroppedKey(DroppedPlace.Annotation, entry.Key));
            return;
        }
        if (entry is { Key: KafkaKey, Kind: PropertyKind.Bytes })
        {
            values.KafkaKey = entry.Bytes;
        }
        _kept.Add(LostValue.Replaced(entry));
    }

    /// <summary>Chooses the partition key (EVENT-17). A Kafka key decides alone, also if it is no text.</summary>
    private string? ChoosePartitionKey(ref SystemValues values)
    {
        if (values.KafkaKey is ReadOnlyMemory<byte> kafkaKey)
        {
            // Checked first: a key that is no text is usual, and must not cost an exception.
            return Utf8.IsValid(kafkaKey.Span) ? Encoding.UTF8.GetString(kafkaKey.Span) : null;
        }
        if (values.PartitionKey is { Kind: PropertyKind.String } text)
        {
            return text.Text;
        }
        if (values.PartitionKeyRepeated || values.PartitionKey is not null)
        {
            _dropped.Add(new DroppedKey(DroppedPlace.Field, PartitionKeyField));
        }
        return null;
    }

    /// <summary>
    /// Goes through <c>Properties</c> (EVENT-9, EVENT-15). Gives <paramref name="entries"/> itself if all are kept.
    /// </summary>
    private StoredProperty[] ResolveProperties(StoredProperty[] entries)
    {
        _kept.Clear();
        ReadOnlySpan<int> order = _order.Of(entries);
        for (int start = 0, end; start < entries.Length; start = end)
        {
            end = EndOfSameKey(entries, order, start);
            ref readonly StoredProperty entry = ref entries[order[start]];
            if (end - start > 1 || LostValue.DropsProperty(entry))
            {
                _dropped.Add(new DroppedKey(DroppedPlace.Property, entry.Key));
            }
            else
            {
                _kept.Add(entry);
            }
        }
        return _kept.Count == entries.Length ? entries : [.. _kept];
    }

    /// <summary>Where, in the sorted order, the entries end that have the same key as the one at <paramref name="start"/>.</summary>
    private static int EndOfSameKey(ReadOnlySpan<StoredProperty> entries, ReadOnlySpan<int> order, int start)
    {
        string key = entries[order[start]].Key;
        int end = start + 1;
        while (end < order.Length && string.Equals(entries[order[end]].Key, key, StringComparison.Ordinal))
        {
            end++;
        }
        return end;
    }
}
