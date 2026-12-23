using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Walks the blocks of an Avro map (CAP-26 and CAP-27), so that the caller reads only keys and values. The header's
/// metadata is such a map, and so are an event's two sets of properties.
/// </summary>
/// <remarks>
/// A block is a <c>long</c> count and that many entries, and a count of zero ends the map. A negative count means its
/// absolute value, and the block's size in bytes follows it. Inside such a block the cursor's input ends where the
/// size says. So no entry can be read from the bytes after the block, which has to end exactly there.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal struct AvroMapBlocks
{
    /// <summary>The fewest bytes of an entry: one for the key's length, one for a value's length or union index.</summary>
    private const int MinEntryBytes = 2;

    private readonly CaptureLimitName _limit;
    private readonly long _maxEntries;
    private long _leftInBlock;
    private long _total;
    private int _declaredEnd;
    private int _outerEnd;
    private bool _sized;
    private bool _finished;

    /// <summary>
    /// A map of at most <paramref name="maxEntries"/> entries, counted over all its blocks. <paramref name="limit"/> is the
    /// name of that limit.
    /// </summary>
    public AvroMapBlocks(CaptureLimitName limit, long maxEntries)
    {
        _limit = limit;
        _maxEntries = maxEntries;
    }

    /// <summary>
    /// Moves to the next entry. True means that an entry follows at the cursor; false means that the map has ended and
    /// the cursor is past it.
    /// </summary>
    /// <exception cref="CaptureFormatException">
    /// A block's count is damaged, is <c>long.MinValue</c> or is more than the bytes left can hold. Its size is
    /// damaged, negative or more than the bytes left. The block before did not end where its size said. Or the map goes over
    /// its limit.
    /// </exception>
    public bool NextEntry(ref AvroCursor cursor)
    {
        if (_finished)
        {
            return false;
        }
        if (_leftInBlock == 0)
        {
            EndSizedBlock(ref cursor);
            _leftInBlock = ReadBlockHeader(ref cursor);
            if (_leftInBlock == 0)
            {
                _finished = true;
                return false;
            }
        }
        _leftInBlock--;
        return true;
    }

    /// <summary>Checks that a block with a size ended where it said, and gives the cursor its outer input back.</summary>
    /// <exception cref="CaptureFormatException">The block did not end where its size said.</exception>
    private void EndSizedBlock(ref AvroCursor cursor)
    {
        if (!_sized)
        {
            return;
        }
        if (cursor.Position != _declaredEnd)
        {
            CaptureFormatException.Throw(
                CaptureError.MapBlockSizeMismatch,
                cursor.Position,
                $"The map block that ends at byte {cursor.Position} was to end at byte {_declaredEnd}."
            );
        }
        _sized = false;
        cursor.Widen(_outerEnd);
    }

    /// <summary>Reads a block's count, and its size if it has one. Returns the count, zero at the end of the map.</summary>
    /// <exception cref="CaptureFormatException">
    /// The count is damaged, is <c>long.MinValue</c> or is more than the bytes left can hold. The size is damaged,
    /// negative or more than the bytes left. Or the map goes over its limit.
    /// </exception>
    private long ReadBlockHeader(ref AvroCursor cursor)
    {
        int start = cursor.Position;
        long count = cursor.ReadLong("map block count");
        if (count < 0)
        {
            if (count == long.MinValue)
            {
                CaptureFormatException.Throw(
                    CaptureError.MapCountOverflow,
                    start,
                    $"The absolute value of the map block count at byte {start} does not fit in 64 bits."
                );
            }
            count = -count;
            int size = cursor.ReadLength("map block size");
            _declaredEnd = checked(cursor.Position + size);
            _outerEnd = cursor.Narrow(_declaredEnd);
            _sized = true;
        }
        // The total so far is within the limit, so this difference is not negative, and the sum below cannot overflow.
        if (count > _maxEntries - _total)
        {
            CaptureFormatException.ThrowLimit(_limit, _maxEntries, start, "The map block");
        }
        _total += count;
        if (count > cursor.Remaining / MinEntryBytes)
        {
            CaptureFormatException.Throw(
                CaptureError.MapCountExceedsData,
                start,
                $"The map block at byte {start} claims {count} entries in {cursor.Remaining} bytes."
            );
        }
        return count;
    }
}
