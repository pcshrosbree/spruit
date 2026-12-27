using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Reads the values of AMQP 1.0 from a message's bytes (part 1 of the standard, "Types"). Each read first checks the bytes that are left. It
/// allocates nothing unless it refuses: text and bytes come back as slices of the message.
/// </summary>
/// <remarks>
/// <para>
/// An AMQP library makes maps of these bytes, and then nobody can see that a key was there twice. The event model has to see it (EVENT-15).
/// </para>
/// <para>
/// It refuses a message if it cannot tell where a value ends. If only a value's contents are wrong, that value is
/// <see cref="AmqpKind.Invalid"/>, and the next one can still be read. A character's number comes as sent, and what it means is left to
/// the event model (EVENT-9). Arrays and described values come without a check of their contents too.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal ref struct AmqpCursor
{
    /// <summary>The byte before a descriptor, which is before the value that it describes.</summary>
    public const byte Descriptor = 0x00;

    private const byte EmptyList = 0x45;
    private const byte ShortList = 0xC0;
    private const byte LongList = 0xD0;
    private const byte ShortMap = 0xC1;
    private const byte LongMap = 0xD1;

    private readonly ReadOnlySpan<byte> _data;

    /// <summary>The bytes of the message before the data.</summary>
    private readonly int _before;

    private int _next;

    /// <summary>Starts at the first byte of <paramref name="data"/>, which is at <paramref name="position"/> in the message.</summary>
    public AmqpCursor(ReadOnlySpan<byte> data, int position = 0)
    {
        _data = data;
        _before = position;
    }

    /// <summary>Where the next value starts, counted from the message's first byte.</summary>
    public readonly int Position => _before + _next;

    /// <summary>Whether all bytes have been read.</summary>
    public readonly bool AtEnd => _next == _data.Length;

    /// <summary>Whether a list comes next, by its first byte alone. Its count can still be wrong.</summary>
    public readonly bool IsAtList => !AtEnd && _data[_next] is EmptyList or ShortList or LongList;

    /// <summary>Whether a descriptor comes next. If so, the byte that says it has been read.</summary>
    public bool TryReadDescriptor()
    {
        if (AtEnd || _data[_next] != Descriptor)
        {
            return false;
        }
        _next++;
        return true;
    }

    /// <summary>Reads one value, with its descriptor if it has one. What is inside a described value is not checked, only where it ends.</summary>
    /// <exception cref="MessageFormatException">Where the value ends cannot be told.</exception>
    public AmqpValue Read()
    {
        int start = _next;
        byte code = Take(1, start)[0];
        if (code != Descriptor)
        {
            return Checked(ReadAfter(code, start));
        }
        // The descriptor, and the value that it describes. Either can be a described value itself. Counting what is still to come takes
        // no stack, however deep a message nests them, and each round reads a byte.
        for (long left = 2; left > 0; left--)
        {
            int inner = _next;
            code = Take(1, inner)[0];
            if (code == Descriptor)
            {
                left += 2;
            }
            else
            {
                _ = ReadAfter(code, inner);
            }
        }
        return InBytes(AmqpKind.Described, start, _data[start.._next]);
    }

    /// <summary>
    /// Goes into a map without a check of its length and its count, so that what stands before a fault in it can still be read. It cannot be
    /// used after this.
    /// </summary>
    /// <exception cref="MessageFormatException">What comes next is no map, or has no room for a count.</exception>
    public AmqpItems OpenMap()
    {
        int start = _next;
        byte code = Take(1, start)[0];
        if (code is not (ShortMap or LongMap))
        {
            MessageFormatException.Throw(MessageError.WrongType, _before + start, "a section has to be a map");
        }
        bool isShort = code == ShortMap;
        uint size = isShort ? Take(1, start)[0] : ReadUInt32(start);
        uint sizeOfCount = isShort ? 1u : sizeof(uint);
        if (size < sizeOfCount)
        {
            MessageFormatException.Throw(MessageError.InvalidCount, _before + start, "a map has no count");
        }
        uint count = isShort ? Take(1, start)[0] : ReadUInt32(start);
        int left = (int)Math.Min(size - sizeOfCount, (uint)(_data.Length - _next));
        return new AmqpItems(_data.Slice(_next, left), Position, count);
    }

    /// <summary>Gives the value, or an invalid one in its place if its contents break a rule of its type.</summary>
    /// <remarks>Nobody may rely on a count before this: each value has a byte at least, so a larger count is wrong.</remarks>
    private static AmqpValue Checked(scoped in AmqpValue value) =>
        value.Kind switch
        {
            AmqpKind.Boolean when value.Bits is not (0 or 1) => new(value, MessageError.InvalidValue),
            AmqpKind.String when !Utf8.IsValid(value.Bytes) => new(value, MessageError.InvalidValue),
            AmqpKind.Symbol when !Ascii.IsValid(value.Bytes) => new(value, MessageError.InvalidValue),
            AmqpKind.List or AmqpKind.Map when value.Count > (uint)value.Bytes.Length => new(
                value,
                MessageError.InvalidCount
            ),
            AmqpKind.Map when value.Count % 2 != 0 => new(value, MessageError.InvalidCount),
            _ => value,
        };

    /// <summary>Reads what follows the byte that gives a value's type and form, and does not check the contents.</summary>
    /// <exception cref="MessageFormatException">Where the value ends cannot be told.</exception>
    private AmqpValue ReadAfter(byte code, int start) =>
        code switch
        {
            0x40 => Fixed(AmqpKind.Null, start, 0),
            0x41 => Fixed(AmqpKind.Boolean, start, 1),
            0x42 => Fixed(AmqpKind.Boolean, start, 0),
            0x43 => Fixed(AmqpKind.Unsigned, start, 0),
            0x44 => Fixed(AmqpKind.ULong, start, 0),
            EmptyList => InBytes(AmqpKind.List, start, default),
            0x50 or 0x52 => Fixed(AmqpKind.Unsigned, start, Take(1, start)[0]),
            0x53 => Fixed(AmqpKind.ULong, start, Take(1, start)[0]),
            0x51 or 0x54 => Fixed(AmqpKind.Signed, start, (sbyte)Take(1, start)[0]),
            0x55 => Fixed(AmqpKind.Long, start, (sbyte)Take(1, start)[0]),
            0x56 => Fixed(AmqpKind.Boolean, start, Take(1, start)[0]),
            0x60 => Fixed(AmqpKind.Unsigned, start, BinaryPrimitives.ReadUInt16BigEndian(Take(2, start))),
            0x61 => Fixed(AmqpKind.Signed, start, BinaryPrimitives.ReadInt16BigEndian(Take(2, start))),
            0x70 => Fixed(AmqpKind.Unsigned, start, ReadUInt32(start)),
            0x71 => Fixed(AmqpKind.Signed, start, (int)ReadUInt32(start)),
            0x72 => Fixed(AmqpKind.Float, start, ReadUInt32(start)),
            0x73 => Fixed(AmqpKind.Char, start, ReadUInt32(start)),
            0x74 => InBytes(AmqpKind.Decimal, start, Take(4, start)),
            0x80 => Fixed(AmqpKind.ULong, start, ReadInt64(start)),
            0x81 => Fixed(AmqpKind.Long, start, ReadInt64(start)),
            0x82 => Fixed(AmqpKind.Double, start, ReadInt64(start)),
            0x83 => Fixed(AmqpKind.Timestamp, start, ReadInt64(start)),
            0x84 => InBytes(AmqpKind.Decimal, start, Take(8, start)),
            0x94 => InBytes(AmqpKind.Decimal, start, Take(16, start)),
            0x98 => InBytes(AmqpKind.Uuid, start, Take(16, start)),
            0xA0 => InBytes(AmqpKind.Binary, start, Take(Take(1, start)[0], start)),
            0xB0 => InBytes(AmqpKind.Binary, start, Take(ReadUInt32(start), start)),
            0xA1 => InBytes(AmqpKind.String, start, Take(Take(1, start)[0], start)),
            0xB1 => InBytes(AmqpKind.String, start, Take(ReadUInt32(start), start)),
            0xA3 => InBytes(AmqpKind.Symbol, start, Take(Take(1, start)[0], start)),
            0xB3 => InBytes(AmqpKind.Symbol, start, Take(ReadUInt32(start), start)),
            ShortList => ReadShortCompound(AmqpKind.List, start),
            LongList => ReadLongCompound(AmqpKind.List, start),
            ShortMap => ReadShortCompound(AmqpKind.Map, start),
            LongMap => ReadLongCompound(AmqpKind.Map, start),
            0xE0 => InBytes(AmqpKind.Array, start, Take(Take(1, start)[0], start)),
            0xF0 => InBytes(AmqpKind.Array, start, Take(ReadUInt32(start), start)),
            _ => Unknown(start),
        };

    /// <summary>A value whose <paramref name="bytes"/> are the last ones that were read.</summary>
    private readonly AmqpValue InBytes(AmqpKind kind, int start, ReadOnlySpan<byte> bytes, uint count = 0) =>
        new(kind, _before + start, Position - bytes.Length, bytes, count);

    private readonly AmqpValue Fixed(AmqpKind kind, int start, long bits) => new(kind, _before + start, bits);

    /// <summary>A list or a map whose size and count have one byte each. The size counts the count's own byte.</summary>
    /// <exception cref="MessageFormatException">Fewer bytes are left than the size says.</exception>
    private AmqpValue ReadShortCompound(AmqpKind kind, int start)
    {
        ReadOnlySpan<byte> inside = Take(Take(1, start)[0], start);
        return inside.IsEmpty ? WithoutCount(kind, start) : InBytes(kind, start, inside[1..], inside[0]);
    }

    /// <summary>A list or a map whose size and count have four bytes each. The size counts the count's own bytes.</summary>
    /// <exception cref="MessageFormatException">Fewer bytes are left than the size says.</exception>
    private AmqpValue ReadLongCompound(AmqpKind kind, int start)
    {
        ReadOnlySpan<byte> inside = Take(ReadUInt32(start), start);
        return inside.Length < sizeof(uint)
            ? WithoutCount(kind, start)
            : InBytes(kind, start, inside[sizeof(uint)..], BinaryPrimitives.ReadUInt32BigEndian(inside));
    }

    /// <summary>A list or a map whose size has no room for the count. It gets a count that no list can have, so that it is found invalid.</summary>
    private readonly AmqpValue WithoutCount(AmqpKind kind, int start) => InBytes(kind, start, default, uint.MaxValue);

    /// <exception cref="MessageFormatException">Fewer than four bytes are left.</exception>
    private uint ReadUInt32(int start) => BinaryPrimitives.ReadUInt32BigEndian(Take(sizeof(uint), start));

    /// <exception cref="MessageFormatException">Fewer than eight bytes are left.</exception>
    private long ReadInt64(int start) => BinaryPrimitives.ReadInt64BigEndian(Take(sizeof(long), start));

    /// <summary>Takes the next <paramref name="count"/> bytes for the value that began at <paramref name="start"/>.</summary>
    /// <exception cref="MessageFormatException">Fewer bytes are left.</exception>
    private ReadOnlySpan<byte> Take(uint count, int start)
    {
        if (count > (uint)(_data.Length - _next))
        {
            MessageFormatException.Throw(
                MessageError.Truncated,
                _before + start,
                "a value runs past the end of what it is in"
            );
        }
        ReadOnlySpan<byte> taken = _data.Slice(_next, (int)count);
        _next += (int)count;
        return taken;
    }

    /// <exception cref="MessageFormatException">Always.</exception>
    private readonly AmqpValue Unknown(int start)
    {
        MessageFormatException.Throw(MessageError.UnknownType, _before + start, "no type of AMQP 1.0 begins like this");
        return default;
    }
}
