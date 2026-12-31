using System.Diagnostics;
using System.Text;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Live;

/// <summary>Makes the events of one read from the messages that the hub sends. For one caller at a time.</summary>
/// <remarks>
/// <para>
/// It brings a message into the form that a Capture file has, and the read's <see cref="EventResolver"/> makes the event from that. So one
/// set of rules decides for both origins. An event has memory of its own and keeps nothing of the message (decision 0036).
/// </para>
/// <para>
/// Whoever may send to the hub decides what is in a message. So nothing that is wrong in one gets out of here as an exception: it is a
/// value that is dropped, an event that cannot be read, or the end of the read. How long a message can be is for the link to limit.
/// </para>
/// </remarks>
/// <param name="resolver">The one that the read has for all its events, from files too.</param>
/// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
internal sealed class LiveEventReader(EventResolver resolver, int maxMapEntries)
{
    private const int MessageIdPlace = 0;
    private const int CorrelationIdPlace = 5;

    /// <summary>The fields of the properties section, in AMQP's order.</summary>
    private static readonly string[] s_fields =
    [
        "message-id",
        "user-id",
        "to",
        "subject",
        "reply-to",
        "correlation-id",
        "content-type",
        "content-encoding",
        "absolute-expiry-time",
        "creation-time",
        "group-id",
        "group-sequence",
        "reply-to-group-id",
    ];

    // Used again for each message, and empty between two.
    private readonly StoredEvent _stored = new();
    private readonly StoredProperty[] _fields = new StoredProperty[s_fields.Length];
    private StoredProperty[] _annotations = [];

    /// <summary>How many of <see cref="_annotations"/> this message has filled.</summary>
    private int _annotationCount;

    /// <summary>Reads a whole message. The event does not use the message's memory.</summary>
    public LiveReading Read(ReadOnlySpan<byte> message)
    {
        try
        {
            return ReadSound(message);
        }
        catch (MessageFormatException refused)
        {
            return ReadUnreadable(message, refused.Error);
        }
        finally
        {
            // A reader that waits for the next message must not keep this one's values in memory.
            _stored.Forget();
            _fields.AsSpan().Clear();
            _annotations.AsSpan(0, _annotationCount).Clear();
            _annotationCount = 0;
        }
    }

    /// <exception cref="MessageFormatException">The message cannot be read.</exception>
    private LiveReading ReadSound(ReadOnlySpan<byte> message)
    {
        MessageSections sections = MessageSections.Split(message);
        // Before anything is made for the entries (EVENT-22).
        if (sections.ApplicationProperties.Count / 2 > maxMapEntries || HasTooMany(sections.MessageAnnotations))
        {
            return ReadUnreadable(message, MessageError.TooManyEntries);
        }
        HubFields hub = default;
        if (sections.HasMessageAnnotations)
        {
            ReadAnnotations(sections.MessageAnnotations, ref hub);
        }
        if (sections.HasProperties)
        {
            ReadFields(sections.Properties);
        }
        if (sections.HasApplicationProperties)
        {
            ReadProperties(sections.ApplicationProperties);
        }
        // Only now, since a message that cannot be read is that first of all.
        if (hub.Fault is LiveFault fault)
        {
            return new LiveReading(new LiveError(fault, hub.SequenceNumber, hub.EnqueuedTime), hub.Offset);
        }
        _stored.SequenceNumber = hub.SequenceNumber.GetValueOrDefault();
        _stored.Offset = hub.Offset ?? "";
        _stored.Body = BodyOf(ref sections);
        // The time and the offset are there, so only the number can be wrong.
        _ = resolver.ResolveOne(_stored, out EventHubsEvent? found);
        return found is null
            ? new LiveReading(
                new LiveError(LiveFault.SequenceNumberNotRising, hub.SequenceNumber, hub.EnqueuedTime),
                hub.Offset
            )
            : new LiveReading(found);
    }

    /// <summary>
    /// Whether more annotations count than a message may have. The number and the offset do not count, and neither does one whose value is null:
    /// a Capture file has none of them among its annotations.
    /// </summary>
    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0.</exception>
    private bool HasTooMany(in AmqpValue annotations)
    {
        long counted = annotations.Count / 2;
        if (counted <= maxMapEntries)
        {
            return false;
        }
        AmqpItems items = new(annotations);
        while (items.TryRead(out AmqpValue key))
        {
            _ = items.TryRead(out AmqpValue value);
            if (value.Kind is AmqpKind.Null || (IsText(key) && HubFields.IsNumberOrOffset(key.Bytes)))
            {
                counted--;
            }
        }
        return counted > maxMapEntries;
    }

    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0.</exception>
    private void ReadAnnotations(in AmqpValue map, ref HubFields hub)
    {
        // A null is not kept, and no more of the others are there than the limit allows.
        int most = (int)Math.Min(map.Count / 2, (uint)maxMapEntries);
        if (_annotations.Length < most)
        {
            // Twice as long if the limit has room for it, so that messages that grow little by little don't need a new array each.
            _annotations = new StoredProperty[Math.Max(most, Math.Min(2 * _annotations.Length, maxMapEntries))];
        }
        AmqpItems items = new(map);
        while (items.TryRead(out AmqpValue key))
        {
            _ = items.TryRead(out AmqpValue value);
            // Capture stores nothing for a null, so it is as if it were not there, also for a key that comes twice (EVENT-12). Of the hub's
            // three, each has to be there once, and a null is one too many.
            if (value.Kind is AmqpKind.Null && !(IsText(key) && HubFields.IsOneOfThem(key.Bytes)))
            {
                continue;
            }
            if (!IsText(key))
            {
                _stored.HasUnusableAnnotationKey = true;
                continue;
            }
            string name = SystemKeys.ToText(key.Bytes);
            if (!hub.TryTake(name, value))
            {
                _annotations[_annotationCount++] = LiveValues.Convert(name, value, isProperty: false);
            }
        }
        if (hub.EnqueuedTime is DateTimeOffset time)
        {
            // Where a record has it. It counts toward the limit, so there is room for it.
            _annotations[_annotationCount++] = new StoredProperty(
                HubFields.EnqueuedTimeKey,
                BorrowedValue.OfLong(time.ToUnixTimeMilliseconds())
            );
        }
        _stored.SystemProperties = _annotations.AsMemory(0, _annotationCount);
    }

    /// <summary>Reads the properties section. If it has more fields than AMQP, nobody looks at the others: the section says where it ends.</summary>
    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0.</exception>
    private void ReadFields(in AmqpValue list)
    {
        int count = 0;
        AmqpItems items = new(list);
        bool hasMore = list.Count > s_fields.Length;
        for (int place = 0; !(hasMore && place == s_fields.Length) && items.TryRead(out AmqpValue value); place++)
        {
            if (value.Kind is AmqpKind.Null)
            {
                continue;
            }
            string name = s_fields[place];
            _fields[count++] = place is MessageIdPlace or CorrelationIdPlace
                ? LiveValues.ConvertId(name, value)
                : LiveValues.Convert(name, value, isProperty: false);
        }
        _stored.Fields = _fields.AsMemory(0, count);
    }

    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0.</exception>
    private void ReadProperties(in AmqpValue map)
    {
        // The event keeps this array.
        StoredProperty[] properties = map.Count == 0 ? [] : new StoredProperty[map.Count / 2];
        int count = 0;
        AmqpItems items = new(map);
        while (items.TryRead(out AmqpValue key))
        {
            _ = items.TryRead(out AmqpValue value);
            if (IsText(key))
            {
                properties[count++] = LiveValues.Convert(Encoding.UTF8.GetString(key.Bytes), value, isProperty: true);
            }
            else
            {
                _stored.HasUnusablePropertyKey = true;
            }
        }
        _stored.Properties = count == properties.Length ? properties : properties[..count];
    }

    /// <summary>Whether a key can be used. A string and a symbol both count as texts, and one with wrong contents is neither.</summary>
    private static bool IsText(in AmqpValue key) => key.Kind is AmqpKind.String or AmqpKind.Symbol;

    /// <summary>The body as Capture stores it (EVENT-6), in memory of its own.</summary>
    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0, which the split has shown not to be so.</exception>
    private static ReadOnlyMemory<byte>? BodyOf(ref MessageSections sections) =>
        sections.BodyKind switch
        {
            // With its type, since a null array would become an empty body here.
            MessageBodyKind.None => (ReadOnlyMemory<byte>?)null,
            MessageBodyKind.Data => sections.BodyCount == 1
                ? sections.FirstBodyValue.Bytes.ToArray()
                : JoinData(sections.Body),
            _ => sections.Body.ToArray(),
        };

    /// <summary>The bytes of several data sections, one after another.</summary>
    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0, which the split has shown not to be so.</exception>
    private static byte[] JoinData(ReadOnlySpan<byte> sections)
    {
        int length = 0;
        for (AmqpCursor cursor = new(sections); !cursor.AtEnd; )
        {
            length += NextData(ref cursor).Length;
        }
        byte[] joined = new byte[length];
        int end = 0;
        for (AmqpCursor cursor = new(sections); !cursor.AtEnd; )
        {
            ReadOnlySpan<byte> data = NextData(ref cursor);
            data.CopyTo(joined.AsSpan(end));
            end += data.Length;
        }
        return joined;
    }

    /// <exception cref="MessageFormatException">The bytes are not values of AMQP 1.0, which the split has shown not to be so.</exception>
    private static ReadOnlySpan<byte> NextData(scoped ref AmqpCursor cursor)
    {
        bool isSection = cursor.TryReadDescriptor();
        Debug.Assert(isSection, "The message has been split into sections.");
        _ = cursor.Read();
        return cursor.Read().Bytes;
    }

    /// <summary>What comes in the place of a message that cannot be read.</summary>
    private static LiveReading ReadUnreadable(ReadOnlySpan<byte> message, MessageError why)
    {
        HubFields hub = HubFieldsBeforeAFault(message);
        return hub.Fault is LiveFault fault
            ? new LiveReading(new LiveError(fault, hub.SequenceNumber, hub.EnqueuedTime), hub.Offset)
            : new LiveReading(
                new UnreadableEvent(
                    new EventPosition(hub.SequenceNumber.GetValueOrDefault(), hub.EnqueuedTime.GetValueOrDefault()),
                    hub.Offset ?? "",
                    why
                )
            );
    }

    /// <summary>
    /// The hub's three fields, as far as each was read whole before the message's fault, also if that is among the annotations.
    /// </summary>
    private static HubFields HubFieldsBeforeAFault(ReadOnlySpan<byte> message)
    {
        HubFields hub = default;
        try
        {
            AmqpItems annotations = MessageSections.FindAnnotations(message);
            while (annotations.TryRead(out AmqpValue key) && annotations.TryRead(out AmqpValue value))
            {
                // The message can have any number of others, and no text is made of their names.
                if (IsText(key) && HubFields.IsOneOfThem(key.Bytes))
                {
                    _ = hub.TryTake(SystemKeys.ToText(key.Bytes), value);
                }
            }
        }
        catch (MessageFormatException)
        {
            // This is the fault. What was read before it counts.
        }
        return hub;
    }
}
