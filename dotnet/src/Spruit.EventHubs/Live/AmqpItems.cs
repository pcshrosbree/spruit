using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Live;

/// <summary>Goes through the values of a list, or the keys and values of a map in turn, in the order of the message.</summary>
/// <remarks>A key that is there twice comes twice.</remarks>
[StructLayout(LayoutKind.Auto)]
internal ref struct AmqpItems
{
    private AmqpCursor _cursor;
    private uint _left;

    /// <summary>Starts before the first value of <paramref name="compound"/>, which is a list or a map.</summary>
    public AmqpItems(in AmqpValue compound)
    {
        Debug.Assert(compound.Kind is AmqpKind.List or AmqpKind.Map, "Only a list and a map have values.");
        _cursor = new AmqpCursor(compound.Bytes, compound.BytesPosition);
        _left = compound.Count;
    }

    /// <summary>
    /// Starts before the first value of a map that says it has <paramref name="count"/> keys and values. Neither that nor the map's length
    /// has been checked.
    /// </summary>
    public AmqpItems(ReadOnlySpan<byte> inside, int position, uint count)
    {
        _cursor = new AmqpCursor(inside, position);
        _left = count;
    }

    /// <summary>Reads the next value. False after the last one.</summary>
    /// <exception cref="MessageFormatException">The bytes are not a value of AMQP 1.0, or some are left after the last value.</exception>
    public bool TryRead(out AmqpValue value)
    {
        if (_left > 0)
        {
            _left--;
            value = _cursor.Read();
            return true;
        }
        if (!_cursor.AtEnd)
        {
            MessageFormatException.Throw(
                MessageError.BytesLeftOver,
                _cursor.Position,
                "a list or a map has bytes after its last value"
            );
        }
        value = default;
        return false;
    }
}
