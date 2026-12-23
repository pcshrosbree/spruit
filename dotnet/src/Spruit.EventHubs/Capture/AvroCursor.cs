using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Unicode;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Reads Avro's basic values from a span (CAP-22 to CAP-25). Every read first checks the bytes that are left, and
/// a read that succeeds allocates nothing: a string or byte string comes back as a slice of the input. The caller owns
/// the input, and a slice is valid until the caller releases that memory or uses it again.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal ref struct AvroCursor
{
    /// <summary>The longest encoding of a 64-bit variable-length integer.</summary>
    private const int MaxVarintBytes = 10;

    private readonly ReadOnlySpan<byte> _data;
    private int _end;

    /// <summary>Starts at <paramref name="position"/>, and counts its offsets from the start of <paramref name="data"/>.</summary>
    public AvroCursor(ReadOnlySpan<byte> data, int position = 0)
    {
        _data = data;
        _end = data.Length;
        Position = position;
    }

    /// <summary>Where the next read starts, counted from the start of the data.</summary>
    public int Position { get; private set; }

    /// <summary>The bytes left before the input's end.</summary>
    public readonly int Remaining => _end - Position;

    /// <summary>
    /// Ends the input at <paramref name="end"/>, which the caller has checked is between the position and the current
    /// end. Returns the current end, for <see cref="Widen"/>. Offsets do not change.
    /// </summary>
    public int Narrow(int end)
    {
        int outer = _end;
        _end = end;
        return outer;
    }

    /// <summary>Restores the end that <see cref="Narrow"/> returned.</summary>
    public void Widen(int outer) => _end = outer;

    /// <summary>Takes the next <paramref name="count"/> bytes.</summary>
    /// <exception cref="CaptureFormatException">The count is negative, or more than the bytes left.</exception>
    public ReadOnlySpan<byte> Take(int count, string what)
    {
        // The unsigned comparison refuses a negative count too.
        if ((uint)count > (uint)Remaining)
        {
            ThrowTruncated(Position, what);
        }
        ReadOnlySpan<byte> taken = _data.Slice(Position, count);
        Position = checked(Position + count);
        return taken;
    }

    /// <summary>Reads a zigzag-encoded variable-length <c>long</c>.</summary>
    /// <exception cref="CaptureFormatException">The value is cut short, or does not fit in 64 bits.</exception>
    public long ReadLong(string what)
    {
        int start = Position;
        ulong value = 0;
        for (int index = 0; index < MaxVarintBytes; index++)
        {
            if (Position >= _end)
            {
                ThrowTruncated(start, what);
            }
            byte next = _data[Position];
            Position++;
            // Nine bytes hold 63 bits, so the tenth has room for one.
            if (index == MaxVarintBytes - 1 && next > 1)
            {
                break;
            }
            value |= (ulong)(next & 0x7F) << (7 * index);
            if (next < 0x80)
            {
                return (long)(value >> 1) ^ -(long)(value & 1);
            }
        }
        CaptureFormatException.Throw(
            CaptureError.VarintOverflow,
            start,
            $"The {what} at byte {start} does not fit in 64 bits."
        );
        return 0;
    }

    /// <summary>Reads a length: a <c>long</c> that is not negative and no more than the bytes left.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left.</exception>
    public int ReadLength(string what)
    {
        int start = Position;
        long length = ReadLong(what);
        if (length < 0)
        {
            CaptureFormatException.Throw(
                CaptureError.NegativeLength,
                start,
                $"The {what} at byte {start} has the negative length {length}."
            );
        }
        if (length > Remaining)
        {
            CaptureFormatException.Throw(
                CaptureError.LengthExceedsInput,
                start,
                $"The {what} at byte {start} claims {length} bytes, but {Remaining} are left."
            );
        }
        return (int)length; // From 0 to Remaining, which is an int.
    }

    /// <summary>Reads Avro <c>bytes</c>.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left.</exception>
    public ReadOnlySpan<byte> ReadBytes(string what) => Take(ReadLength(what), what);

    /// <summary>Reads an Avro <c>string</c> and returns its bytes, which are checked to be UTF-8.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left, or the text is not UTF-8.</exception>
    public ReadOnlySpan<byte> ReadString(string what)
    {
        int length = ReadLength(what);
        int start = Position;
        ReadOnlySpan<byte> text = Take(length, what);
        if (!Utf8.IsValid(text))
        {
            ThrowNotUtf8(start, what);
        }
        return text;
    }

    /// <summary>Reads an Avro <c>double</c>: eight bytes, the least significant first.</summary>
    /// <exception cref="CaptureFormatException">Fewer than eight bytes are left.</exception>
    public double ReadDouble(string what) => BinaryPrimitives.ReadDoubleLittleEndian(Take(sizeof(double), what));

    /// <summary>Reads the index of a union's branch, which must be one of <paramref name="branches"/>.</summary>
    /// <exception cref="CaptureFormatException">The index is damaged, or names none of the branches.</exception>
    public int ReadUnionIndex(int branches, string what)
    {
        int start = Position;
        long index = ReadLong(what);
        // The check is on all 64 bits, before the index is made smaller.
        if (index < 0 || index >= branches)
        {
            CaptureFormatException.Throw(
                CaptureError.UnionIndexOutOfRange,
                start,
                $"The index {index} of the {what} at byte {start} names none of its {branches} branches."
            );
        }
        return (int)index;
    }

    /// <summary>Refuses text that is not UTF-8 and whose bytes start at <paramref name="start"/>.</summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void ThrowNotUtf8(int start, string what) =>
        CaptureFormatException.Throw(
            CaptureError.InvalidUtf8,
            start,
            $"The {what} at byte {start} is not valid UTF-8."
        );

    /// <exception cref="CaptureFormatException">Always.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private readonly void ThrowTruncated(int start, string what) =>
        CaptureFormatException.Throw(
            CaptureError.Truncated,
            start,
            $"The {what} at byte {start} runs past the end of its input at byte {_end}."
        );
}
