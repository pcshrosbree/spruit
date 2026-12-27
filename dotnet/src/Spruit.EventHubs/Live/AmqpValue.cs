using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Live;

/// <summary>The types of AMQP 1.0, as far as the event model tells them apart (EVENT-9).</summary>
internal enum AmqpKind
{
    /// <summary>A null.</summary>
    Null,

    /// <summary>A boolean. <see cref="AmqpValue.Bits"/> is 1 or 0.</summary>
    Boolean,

    /// <summary>A signed integer narrower than a <c>long</c>. <see cref="AmqpValue.Bits"/> is the number.</summary>
    Signed,

    /// <summary>
    /// A <c>long</c>, in either of its forms. <see cref="AmqpValue.Bits"/> is the number. It has a kind of its own because the hub's
    /// sequence number has to be one (EVENT-5).
    /// </summary>
    Long,

    /// <summary>An unsigned integer narrower than a <c>ulong</c>. <see cref="AmqpValue.Bits"/> is the number.</summary>
    Unsigned,

    /// <summary>
    /// A <c>ulong</c>, in any of its forms. <see cref="AmqpValue.Bits"/> has its bits. It has a kind of its own because the number of a
    /// section has to be one.
    /// </summary>
    ULong,

    /// <summary>A <c>float</c>. <see cref="AmqpValue.Bits"/> has its 32 bits.</summary>
    Float,

    /// <summary>A <c>double</c>. <see cref="AmqpValue.Bits"/> has its 64 bits.</summary>
    Double,

    /// <summary>A decimal number of any width.</summary>
    Decimal,

    /// <summary>
    /// One character. <see cref="AmqpValue.Bits"/> is its number as sent. It can be one that Unicode has no character for: whoever converts
    /// the value has to look at it.
    /// </summary>
    Char,

    /// <summary>A time. <see cref="AmqpValue.Bits"/> has the milliseconds since the start of 1970.</summary>
    Timestamp,

    /// <summary>A UUID. <see cref="AmqpValue.Bytes"/> has its 16 bytes, in the order of its text.</summary>
    Uuid,

    /// <summary>Bytes.</summary>
    Binary,

    /// <summary>Text. <see cref="AmqpValue.Bytes"/> has been checked to be UTF-8.</summary>
    String,

    /// <summary>A name. <see cref="AmqpValue.Bytes"/> has been checked to be ASCII.</summary>
    Symbol,

    /// <summary>A list. <see cref="AmqpItems"/> goes through it.</summary>
    List,

    /// <summary>A map. <see cref="AmqpItems"/> goes through its keys and values, in turn.</summary>
    Map,

    /// <summary>An array. Nothing looks inside, since no array gets into an event.</summary>
    Array,

    /// <summary>A value with a descriptor before it. <see cref="AmqpValue.Bytes"/> has both, as they are in the message, unchecked.</summary>
    Described,

    /// <summary>A value whose contents break a rule of its type. <see cref="AmqpValue.Fault"/> says which.</summary>
    Invalid,
}

/// <summary>A value of a message, in memory that somebody else owns. It is valid as long as the message's bytes are.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly ref struct AmqpValue
{
    /// <summary>A value that has no bytes of its own.</summary>
    public AmqpValue(AmqpKind kind, int position, long bits)
    {
        Kind = kind;
        Position = position;
        Bits = bits;
    }

    /// <summary>
    /// A value that is in the message's bytes, from <paramref name="bytesPosition"/> on. <paramref name="count"/> is for a list and a map.
    /// </summary>
    public AmqpValue(AmqpKind kind, int position, int bytesPosition, ReadOnlySpan<byte> bytes, uint count)
    {
        Kind = kind;
        Position = position;
        BytesPosition = bytesPosition;
        Bytes = bytes;
        Count = count;
    }

    /// <summary>What <paramref name="value"/> becomes if its contents are wrong: it keeps its place and its bytes.</summary>
    public AmqpValue(scoped in AmqpValue value, MessageError fault)
        : this(AmqpKind.Invalid, value.Position, value.BytesPosition, value.Bytes, 0)
    {
        Bits = (long)fault;
    }

    /// <summary>The value's type, which says which of the properties below to read.</summary>
    public AmqpKind Kind { get; }

    /// <summary>Where the value starts, counted from the message's first byte.</summary>
    public int Position { get; }

    /// <summary>Where <see cref="Bytes"/> starts, counted in the same way.</summary>
    public int BytesPosition { get; }

    /// <summary>A value of up to 64 bits.</summary>
    public long Bits { get; }

    /// <summary>What is wrong with an <see cref="AmqpKind.Invalid"/> value.</summary>
    public MessageError Fault => (MessageError)Bits;

    /// <summary>Text or bytes, or the values inside a list or a map as they are in the message.</summary>
    public ReadOnlySpan<byte> Bytes { get; }

    /// <summary>For a list, how many values it has. For a map, how many keys and values together. It is no more than its bytes.</summary>
    public uint Count { get; }
}
