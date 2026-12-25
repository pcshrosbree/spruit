using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Looks at the bytes that are there, to find out how many the decoder's next step needs. All places are places in the file.
/// </summary>
/// <remarks>
/// It refuses nothing by throwing. A method returns false if the look ends there, and <see cref="Needs"/> then says why. The parsing reads
/// the same bytes again, and gives the error if there is one.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal ref struct CaptureLook
{
    private readonly ReadOnlySpan<byte> _bytes;
    private readonly long _start;

    public CaptureLook(in CaptureWindow window)
    {
        _bytes = window.Bytes.Span;
        _start = window.Start;
        FileLength = window.FileLength;
    }

    public readonly long FileLength { get; }

    /// <summary>
    /// The file's bytes up to this place are needed first. It is behind the window's end, and at most the file's. Null if the
    /// decoder can go on with what is there: it needs no more, or it will refuse what it sees.
    /// </summary>
    public long? Needs { get; private set; }

    /// <summary>
    /// The <paramref name="length"/> bytes at <paramref name="place"/>, in an input that ends at <paramref name="end"/>. If it
    /// ends before them, the decoder has to see that end to refuse them. The place is not before the window, and not
    /// after the input's end. The length is not negative.
    /// </summary>
    public bool TryBytes(long place, long length, long end, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        // Not the sum of place and length, which can be too large for a long.
        long left = end - place;
        long to = place + Math.Min(length, left);
        if (to > _start + _bytes.Length)
        {
            Needs = to;
            return false;
        }
        if (length > left)
        {
            return false;
        }
        bytes = _bytes[(int)(place - _start)..(int)(to - _start)]; // Within the bytes, whose length is an int.
        return true;
    }

    /// <summary>
    /// The <c>long</c> at <paramref name="place"/>, in an input that ends at <paramref name="end"/>, and where it ends itself.
    /// It asks for one byte at a time, since only the byte says whether another one belongs to the number.
    /// </summary>
    public bool TryLong(long place, long end, out long value, out long after)
    {
        value = 0;
        after = place;
        ulong bits = 0;
        for (int index = 0; index < AvroCursor.MaxVarintBytes; index++)
        {
            if (!TryBytes(after, 1, end, out ReadOnlySpan<byte> next))
            {
                return false;
            }
            after++;
            // Nine bytes hold 63 bits, so the tenth has room for one.
            if (index == AvroCursor.MaxVarintBytes - 1 && next[0] > 1)
            {
                return false;
            }
            bits |= (ulong)(next[0] & 0x7F) << (7 * index);
            if (next[0] < 0x80)
            {
                value = (long)(bits >> 1) ^ -(long)(bits & 1);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The length at <paramref name="place"/>, in an input that ends at <paramref name="end"/>, and where its number ends. The
    /// bytes that it counts end with the input at most.
    /// </summary>
    public bool TryLength(long place, long end, out long length, out long after) =>
        TryLong(place, end, out length, out after) && length >= 0 && length <= end - after;
}
