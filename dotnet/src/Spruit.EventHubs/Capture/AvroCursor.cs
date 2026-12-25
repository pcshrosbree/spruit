using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Unicode;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Reads Avro's basic values from a span (CAP-22 to CAP-25). Every read first checks the bytes that are left, and
/// a read that succeeds allocates nothing: a string or byte string comes back as a slice of the input. The caller owns
/// the input, and a slice is valid until the caller releases that memory or uses it again.
/// </summary>
/// <remarks>
/// Usually the span is the whole input. In a file that arrives in pieces, it is one part. Places and the bytes left are those
/// of the whole input all the same, so that an error does not depend on the pieces.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal ref struct AvroCursor
{
    /// <summary>The longest encoding of a 64-bit variable-length integer.</summary>
    public const int MaxVarintBytes = 10;

    private readonly ReadOnlySpan<byte> _data;

    /// <summary>The bytes of the input before the data.</summary>
    private readonly long _before;

    /// <summary>The place in the data.</summary>
    private int _position;

    /// <summary>The place in the data where it ends, or the input, if that ends first.</summary>
    private int _end;

    /// <summary>The bytes of the input after that place.</summary>
    private long _behind;

    /// <summary>Starts at the first byte of a whole input.</summary>
    public AvroCursor(ReadOnlySpan<byte> data)
    {
        _data = data;
        _end = data.Length;
    }

    /// <summary>Starts at <paramref name="position"/> in a file. That byte has to be in the window, or be its end.</summary>
    public AvroCursor(in CaptureWindow file, long position)
    {
        _data = file.Bytes.Span;
        _before = file.Start;
        _position = checked((int)(position - file.Start));
        Widen(file.FileLength);
    }

    /// <summary>Where the next read starts, counted from the start of the input.</summary>
    public readonly long Position => _before + _position;

    /// <summary>The bytes left before the input's end, whether they are there or not.</summary>
    public readonly long Remaining => _end - _position + _behind;

    /// <summary>Where the input ends, counted from its start.</summary>
    private readonly long InputEnd => _before + _end + _behind;

    /// <summary>
    /// Ends the input at <paramref name="end"/>, which the caller has checked is between the position and the current
    /// end. Returns the current end, for <see cref="Widen"/>. Offsets do not change.
    /// </summary>
    public long Narrow(long end)
    {
        long outer = InputEnd;
        Widen(end);
        return outer;
    }

    /// <summary>Restores the end that <see cref="Narrow"/> returned.</summary>
    public void Widen(long outer)
    {
        long end = outer - _before;
        _end = (int)Math.Min(end, _data.Length);
        _behind = end - _end;
    }

    /// <summary>Takes the next <paramref name="count"/> bytes.</summary>
    /// <exception cref="CaptureFormatException">The count is negative, or more than the bytes left.</exception>
    public ReadOnlySpan<byte> Take(int count, string what)
    {
        // The unsigned comparison refuses a negative count too.
        if ((uint)count > (uint)(_end - _position))
        {
            ThrowTruncated(Position, what);
        }
        ReadOnlySpan<byte> taken = _data.Slice(_position, count);
        _position = checked(_position + count);
        return taken;
    }

    /// <summary>Bytes that were taken before, by their place in the input.</summary>
    public readonly ReadOnlySpan<byte> TakenAt(long place, int length) => _data.Slice((int)(place - _before), length);

    /// <summary>Reads a zigzag-encoded variable-length <c>long</c>.</summary>
    /// <exception cref="CaptureFormatException">The value is cut short, or does not fit in 64 bits.</exception>
    public long ReadLong(string what)
    {
        int start = _position;
        ulong value = 0;
        for (int index = 0; index < MaxVarintBytes; index++)
        {
            if (_position >= _end)
            {
                ThrowTruncated(_before + start, what);
            }
            byte next = _data[_position];
            _position++;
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
            _before + start,
            $"The {what} at byte {_before + start} does not fit in 64 bits."
        );
        return 0;
    }

    /// <summary>Reads a length: a <c>long</c> that is not negative and no more than the bytes left.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left.</exception>
    public long ReadLength(string what)
    {
        int start = _position;
        long length = ReadLong(what);
        // The unsigned comparison finds a negative length too.
        if ((ulong)length > (ulong)(_end - _position))
        {
            CheckLength(length, _before + start, what);
        }
        return length;
    }

    /// <summary>Reads Avro <c>bytes</c>.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left.</exception>
    public ReadOnlySpan<byte> ReadBytes(string what) => Take(checked((int)ReadLength(what)), what);

    /// <summary>Reads an Avro <c>string</c> and returns its bytes, which are checked to be UTF-8.</summary>
    /// <exception cref="CaptureFormatException">The length is damaged, negative or more than the bytes left, or the text is not UTF-8.</exception>
    public ReadOnlySpan<byte> ReadString(string what)
    {
        int length = checked((int)ReadLength(what));
        int start = _position;
        ReadOnlySpan<byte> text = Take(length, what);
        if (!Utf8.IsValid(text))
        {
            ThrowNotUtf8(_before + start, what);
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
        int start = _position;
        long index = ReadLong(what);
        // The check is on all 64 bits, before the index is made smaller.
        if (index < 0 || index >= branches)
        {
            CaptureFormatException.Throw(
                CaptureError.UnionIndexOutOfRange,
                _before + start,
                $"The index {index} of the {what} at byte {_before + start} names none of its {branches} branches."
            );
        }
        return (int)index;
    }

    /// <summary>
    /// Refuses a length that is negative or more than the bytes left. The caller has found that it is one, or more than the
    /// bytes that are there. The second is right if the rest of the input has not arrived yet.
    /// </summary>
    /// <exception cref="CaptureFormatException">The length is negative or more than the bytes left.</exception>
    private readonly void CheckLength(long length, long start, string what)
    {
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
    }

    /// <summary>Refuses text that is not UTF-8 and whose bytes start at <paramref name="start"/>.</summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void ThrowNotUtf8(long start, string what) =>
        CaptureFormatException.Throw(
            CaptureError.InvalidUtf8,
            start,
            $"The {what} at byte {start} is not valid UTF-8."
        );

    /// <summary>
    /// Refuses an input that ends too early. If it goes on after the bytes that are there, whoever drives the decoder has not
    /// brought what it asked for, and that must not look like a fault of the file.
    /// </summary>
    /// <exception cref="CaptureFormatException">The input ends too early.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private readonly void ThrowTruncated(long start, string what)
    {
        if (_behind > 0)
        {
            throw new UnreachableException("The decoder was not given the bytes that it asked for.");
        }
        CaptureFormatException.Throw(
            CaptureError.Truncated,
            start,
            $"The {what} at byte {start} runs past the end of its input at byte {InputEnd}."
        );
    }
}
