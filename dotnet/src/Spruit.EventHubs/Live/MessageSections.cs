using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Live;

/// <summary>What the body of a message is made of.</summary>
internal enum MessageBodyKind
{
    /// <summary>The message has no body section, which is not the same as an empty body (EVENT-6).</summary>
    None,

    /// <summary>One or more sections of bytes.</summary>
    Data,

    /// <summary>One or more lists.</summary>
    Sequence,

    /// <summary>One value of any type.</summary>
    Value,
}

/// <summary>
/// The sections of a message that an event is made of (part 3 of the standard, "Message Format"). Every one of them can be missing. It is
/// valid as long as the message's bytes are.
/// </summary>
/// <remarks>
/// The header, the delivery annotations and the footer are read to their end and then left out, because the common view of an event has
/// nothing of them. The native view (EVENT-1) needs them, and has to read them from the message itself. What is in the three sections that
/// are kept is for the caller to read, and can still be refused then.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal ref struct MessageSections
{
    /// <summary>The sections in the order that a message has to have them in. Their descriptors begin with the first number.</summary>
    private const ulong FirstCode = 0x70;
    private const int MessageAnnotationsPlace = 2;
    private const int PropertiesPlace = 3;
    private const int ApplicationPropertiesPlace = 4;
    private const int DataPlace = 5;
    private const int SequencePlace = 6;
    private const int ValuePlace = 7;
    private const int FooterPlace = 8;

    /// <summary>Whether the message has annotations.</summary>
    public bool HasMessageAnnotations { get; private set; }

    /// <summary>The annotations, a map, if there are any.</summary>
    public AmqpValue MessageAnnotations { get; private set; }

    /// <summary>Whether the message has the section of the standard's own properties.</summary>
    public bool HasProperties { get; private set; }

    /// <summary>The standard's own properties, a list, if there are any.</summary>
    public AmqpValue Properties { get; private set; }

    /// <summary>Whether the message has properties of the program that sent it.</summary>
    public bool HasApplicationProperties { get; private set; }

    /// <summary>The properties of the program that sent it, a map, if there are any.</summary>
    public AmqpValue ApplicationProperties { get; private set; }

    /// <summary>What the body is made of.</summary>
    public MessageBodyKind BodyKind { get; private set; }

    /// <summary>How many sections the body has.</summary>
    public int BodyCount { get; private set; }

    /// <summary>The body's sections as they are in the message, descriptors included. They follow each other without anything between them.</summary>
    public ReadOnlySpan<byte> Body { get; private set; }

    /// <summary>The value of the body's first section. For <see cref="MessageBodyKind.Data"/>, its bytes.</summary>
    public AmqpValue FirstBodyValue { get; private set; }

    /// <summary>Splits a whole message.</summary>
    /// <exception cref="MessageFormatException">The bytes are not a message of AMQP 1.0.</exception>
    public static MessageSections Split(ReadOnlySpan<byte> message)
    {
        MessageSections sections = default;
        AmqpCursor cursor = new(message);
        int last = -1;
        int bodyStart = 0;
        while (!cursor.AtEnd)
        {
            int start = cursor.Position;
            int place = ReadNextPlace(ref cursor, last);
            last = place;
            // A body stays as it is, so nobody looks into its lists, not even at their counts. Only the type has to be right.
            bool isList = cursor.IsAtList;
            AmqpValue value = cursor.Read();
            if (place is SequencePlace && !isList)
            {
                ThrowWrongType(value.Position, MessageError.WrongType);
            }
            if (place is < DataPlace or FooterPlace)
            {
                sections.Keep(place, value);
                continue;
            }
            if (sections.BodyCount == 0)
            {
                bodyStart = start;
            }
            sections.KeepBody(place, value);
            sections.Body = message[bodyStart..cursor.Position];
        }
        return sections;
    }

    /// <summary>
    /// The annotations of a message that cannot be read, as far as they stand before its fault. None, if the message has none. They come from
    /// their start again, and the fault can be among them.
    /// </summary>
    /// <exception cref="MessageFormatException">The fault is before the annotations.</exception>
    public static AmqpItems FindAnnotations(ReadOnlySpan<byte> message)
    {
        AmqpCursor cursor = new(message);
        int last = -1;
        while (!cursor.AtEnd)
        {
            last = ReadNextPlace(ref cursor, last);
            if (last >= MessageAnnotationsPlace)
            {
                return last == MessageAnnotationsPlace ? cursor.OpenMap() : default;
            }
            ReadToEnd(last, cursor.Read());
        }
        return default;
    }

    /// <summary>Reads the descriptor of the next section, and gives the section's place in the order.</summary>
    /// <exception cref="MessageFormatException">It is no descriptor of a section, or that section cannot come here.</exception>
    private static int ReadNextPlace(ref AmqpCursor cursor, int last)
    {
        int start = cursor.Position;
        int place = ReadPlace(ref cursor, start);
        if (!CanFollow(last, place))
        {
            MessageFormatException.Throw(
                MessageError.SectionOutOfOrder,
                start,
                "a section comes twice, or after one that it has to come before"
            );
        }
        return place;
    }

    /// <summary>
    /// Whether a section can come after the one before it. A message has one kind of body, and only data and lists can come more than once.
    /// </summary>
    private static bool CanFollow(int last, int place) =>
        last is DataPlace or SequencePlace && place is DataPlace or SequencePlace or ValuePlace
            ? place == last
            : place > last;

    /// <summary>Reads the descriptor of a section, a <c>ulong</c> or a name, and gives the section's place in the order.</summary>
    /// <exception cref="MessageFormatException">It is no descriptor of a section.</exception>
    private static int ReadPlace(ref AmqpCursor cursor, int start)
    {
        if (cursor.TryReadDescriptor())
        {
            AmqpValue descriptor = cursor.Read();
            int place = descriptor.Kind switch
            {
                AmqpKind.ULong => PlaceOf((ulong)descriptor.Bits),
                AmqpKind.Symbol => PlaceOf(descriptor.Bytes),
                _ => -1,
            };
            if (place >= 0)
            {
                return place;
            }
        }
        MessageFormatException.Throw(MessageError.UnknownSection, start, "no section of a message begins like this");
        return -1;
    }

    private static int PlaceOf(ulong code) => code - FirstCode <= FooterPlace ? (int)(code - FirstCode) : -1;

    private static int PlaceOf(ReadOnlySpan<byte> name)
    {
        ReadOnlySpan<byte> prefix = "amqp:"u8;
        if (!name.StartsWith(prefix))
        {
            return -1;
        }
        name = name[prefix.Length..];
        return name.SequenceEqual("header:list"u8) ? 0
            : name.SequenceEqual("delivery-annotations:map"u8) ? 1
            : name.SequenceEqual("message-annotations:map"u8) ? MessageAnnotationsPlace
            : name.SequenceEqual("properties:list"u8) ? PropertiesPlace
            : name.SequenceEqual("application-properties:map"u8) ? ApplicationPropertiesPlace
            : name.SequenceEqual("data:binary"u8) ? DataPlace
            : name.SequenceEqual("amqp-sequence:list"u8) ? SequencePlace
            : name.SequenceEqual("amqp-value:*"u8) ? ValuePlace
            : name.SequenceEqual("footer:map"u8) ? FooterPlace
            : -1;
    }

    /// <summary>Keeps a section that is not the body, if an event is made of it.</summary>
    /// <exception cref="MessageFormatException">The value is of a type that the section cannot have.</exception>
    private void Keep(int place, in AmqpValue value)
    {
        if (place is not (MessageAnnotationsPlace or PropertiesPlace or ApplicationPropertiesPlace))
        {
            ReadToEnd(place, value);
            return;
        }
        Require(value, place is PropertiesPlace ? AmqpKind.List : AmqpKind.Map);
        switch (place)
        {
            case MessageAnnotationsPlace:
                HasMessageAnnotations = true;
                MessageAnnotations = value;
                break;
            case PropertiesPlace:
                HasProperties = true;
                Properties = value;
                break;
            default:
                HasApplicationProperties = true;
                ApplicationProperties = value;
                break;
        }
    }

    /// <summary>Reads a section that no event has anything of.</summary>
    /// <exception cref="MessageFormatException">It is of a type that the section cannot have, or cannot be read.</exception>
    private static void ReadToEnd(int place, in AmqpValue value)
    {
        Require(value, place is 0 ? AmqpKind.List : AmqpKind.Map);
        AmqpItems items = new(value);
        while (items.TryRead(out _))
        {
            // Only whether it can be told where each value ends counts. Wrong contents harm nobody here, since no event has them.
        }
    }

    /// <exception cref="MessageFormatException">The value is of a type that the section cannot have.</exception>
    private void KeepBody(int place, in AmqpValue value)
    {
        switch (place)
        {
            case DataPlace:
                Require(value, AmqpKind.Binary);
                BodyKind = MessageBodyKind.Data;
                break;
            case SequencePlace:
                BodyKind = MessageBodyKind.Sequence;
                break;
            default:
                BodyKind = MessageBodyKind.Value;
                break;
        }
        if (BodyCount == 0)
        {
            FirstBodyValue = value;
        }
        BodyCount++;
    }

    /// <exception cref="MessageFormatException">It is of another type.</exception>
    private static void Require(in AmqpValue value, AmqpKind kind)
    {
        if (value.Kind != kind)
        {
            ThrowWrongType(value.Position, value.Kind is AmqpKind.Invalid ? value.Fault : MessageError.WrongType);
        }
    }

    /// <exception cref="MessageFormatException">Always.</exception>
    [DoesNotReturn]
    private static void ThrowWrongType(int position, MessageError error) =>
        MessageFormatException.Throw(error, position, "a section has a value that it cannot have");
}
