using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>How far a file has been read.</summary>
/// <param name="Offset">Where the next block starts.</param>
/// <param name="Decompressed">What the blocks before it took decompressed, in a file whose codec is <c>deflate</c>.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CapturePosition(long Offset, long Decompressed);

/// <summary>One block whose framing is sound.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly ref struct CaptureBlock
{
    /// <summary>Where the block starts in the file.</summary>
    public required long Offset { get; init; }

    /// <summary>The number of records it claims.</summary>
    public required long Count { get; init; }

    /// <summary>
    /// Its records, decompressed: in the file's own bytes, which belong to whoever gave the window, or in the buffer of the
    /// decompressor. Valid until the next block is read, and no longer than the window.
    /// </summary>
    public required ReadOnlySpan<byte> Data { get; init; }

    /// <summary>The position after it, for <see cref="CaptureBlocks.Pass"/>.</summary>
    public required CapturePosition After { get; init; }
}

/// <summary>
/// The framing of a file's blocks (CAP-16 to CAP-21): each one's record count, size, data and sync marker, and its
/// decompression. It holds none of the file's bytes: it is given them for each block. For one caller at a time.
/// </summary>
internal sealed class CaptureBlocks
{
    /// <summary>The fewest bytes a record takes with either expected schema: one for each of its six fields.</summary>
    private const int MinRecordBytes = 6;

    private readonly CaptureHeader _header;
    private readonly CaptureLimits _limits;
    private readonly CaptureInflater _inflater;
    private CapturePosition _at;

    /// <summary>
    /// The blocks of the file with this header. The decompressor can be one that was used for another file before, and nothing
    /// else may use it meanwhile.
    /// </summary>
    public CaptureBlocks(CaptureHeader header, CaptureLimits limits, CaptureInflater inflater)
    {
        _inflater = inflater;
        _header = header;
        _limits = limits;
        _at = new CapturePosition(header.End, 0);
    }

    /// <summary>Where the next block starts, or the file ends. The bytes before it are not needed again.</summary>
    public long Offset => _at.Offset;

    /// <summary>
    /// Up to where the file's bytes are needed next, or null if <see cref="TryRead"/> can be called. The window has to start at
    /// the next block or before it.
    /// </summary>
    /// <remarks>
    /// It refuses nothing. If <see cref="TryRead"/> will refuse one of the block's two numbers, or finds the end of the file,
    /// the bytes are enough. So the block's data is asked for only after the checks of its size (CAP-35).
    /// </remarks>
    public long? Needs(in CaptureWindow file)
    {
        if (IsAtEnd(file))
        {
            return null;
        }
        CaptureLook look = new(file);
        long end = file.FileLength;
        if (
            look.TryLong(_at.Offset, end, out long count, out long sizeStart)
            && count >= 0
            && count <= _limits.MaxBlockRecords
            && look.TryLength(sizeStart, end, out long size, out long dataStart)
            && size <= _limits.MaxBlockBytes
        )
        {
            look.TryBytes(dataStart, size + CaptureHeader.SyncBytes, end, out _);
        }
        return look.Needs;
    }

    /// <summary>
    /// Reads the next block, or returns false at the end of the file. It does not move on: until <see cref="Pass"/> is
    /// called, it gives the same block or the same error again. If the window is not the whole file, it has to hold what
    /// <see cref="Needs"/> asked for.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block's framing or compression is damaged, or it goes over a limit.</exception>
    public bool TryRead(in CaptureWindow file, out CaptureBlock block)
    {
        block = default;
        long offset = _at.Offset;
        if (IsAtEnd(file))
        {
            return false;
        }
        AvroCursor cursor = new(file, offset);
        long count = ReadCount(ref cursor);
        int size = ReadSize(ref cursor);
        long dataOffset = cursor.Position;
        ReadOnlySpan<byte> data = cursor.Take(size, "block's data");
        long syncOffset = cursor.Position;
        ReadOnlySpan<byte> sync = cursor.Take(CaptureHeader.SyncBytes, "block's sync marker");
        if (BinaryPrimitives.ReadUInt128LittleEndian(sync) != _header.Sync)
        {
            CaptureFormatException.Throw(
                CaptureError.BadSyncMarker,
                syncOffset,
                $"The block that ends at byte {syncOffset} is not followed by the file's sync marker."
            );
        }
        long decompressed = _at.Decompressed;
        if (_header.Codec == CaptureCodec.Deflate)
        {
            data = Inflate(file.Bytes.Slice((int)(dataOffset - file.Start), size), dataOffset);
            decompressed += data.Length;
        }
        CheckCount(count, data.Length, offset);
        block = new CaptureBlock
        {
            Offset = offset,
            Count = count,
            Data = data,
            After = new CapturePosition(cursor.Position, decompressed),
        };
        return true;
    }

    /// <summary>
    /// Whether all blocks have been passed. A file has at least one, so where the first one is missing, this is not the end:
    /// reading it fails.
    /// </summary>
    private bool IsAtEnd(in CaptureWindow file) => _at.Offset >= file.FileLength && _at.Offset != _header.End;

    /// <summary>Moves on to <paramref name="after"/>, the position after the block that was read last.</summary>
    public void Pass(CapturePosition after) => _at = after;

    /// <exception cref="CaptureFormatException">The count is damaged, negative or over its limit.</exception>
    private long ReadCount(ref AvroCursor cursor)
    {
        long start = cursor.Position;
        long count = cursor.ReadLong("block's record count");
        if (count < 0)
        {
            CaptureFormatException.Throw(
                CaptureError.NegativeBlockCount,
                start,
                $"The block at byte {start} has the negative record count {count}."
            );
        }
        if (count > _limits.MaxBlockRecords)
        {
            CaptureFormatException.ThrowLimit(
                CaptureLimitName.BlockRecords,
                _limits.MaxBlockRecords,
                start,
                "The block's record count"
            );
        }
        return count;
    }

    /// <exception cref="CaptureFormatException">The size is damaged, negative, more than the bytes left or over its limit.</exception>
    private int ReadSize(ref AvroCursor cursor)
    {
        long start = cursor.Position;
        long size = cursor.ReadLength("block's data");
        if (size > _limits.MaxBlockBytes)
        {
            CaptureFormatException.ThrowLimit(
                CaptureLimitName.BlockBytes,
                _limits.MaxBlockBytes,
                start,
                "The block's size"
            );
        }
        return (int)size; // At most the limit, which is an int.
    }

    /// <summary>
    /// Decompresses a block's bytes, which start at <paramref name="offset"/>. The smaller of the two limits names the error: the block's
    /// own, or what the whole file has left. If they are equal, it is the block's.
    /// </summary>
    /// <exception cref="CaptureFormatException">The stream is damaged or goes over a limit, or other bytes follow it.</exception>
    private ReadOnlySpan<byte> Inflate(ReadOnlyMemory<byte> stored, long offset)
    {
        long limit = _limits.MaxDecompressedBlockBytes;
        CaptureLimitName over = CaptureLimitName.DecompressedBlockBytes;
        long value = limit;
        long left = _limits.MaxDecompressedFileBytes - _at.Decompressed;
        if (left < limit)
        {
            limit = left;
            over = CaptureLimitName.DecompressedFileBytes;
            value = _limits.MaxDecompressedFileBytes;
        }
        // The limit is at most the block's own, which is an int.
        InflateResult result = _inflater.Inflate(stored, (int)limit, out ReadOnlySpan<byte> data);
        if (result == InflateResult.OverLimit)
        {
            CaptureFormatException.ThrowLimit(over, value, offset, "The deflate stream");
        }
        if (result != InflateResult.Done)
        {
            ThrowNotInflated(result, offset);
        }
        return data;
    }

    /// <exception cref="CaptureFormatException">Always.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowNotInflated(InflateResult result, long offset)
    {
        (CaptureError error, string what) =
            result == InflateResult.TrailingData
                ? (CaptureError.DeflateTrailingData, "is followed by other bytes in its block")
                : (CaptureError.DeflateCorrupt, "is not valid, or ends too early");
        CaptureFormatException.Throw(error, offset, $"The deflate stream at byte {offset} {what}.");
    }

    /// <summary>Checks the record count of the block at <paramref name="offset"/> against its decompressed data.</summary>
    /// <exception cref="CaptureFormatException">The data is too short for the count, or there is data and no record.</exception>
    private static void CheckCount(long count, int available, long offset)
    {
        if (count > available / MinRecordBytes)
        {
            CaptureFormatException.Throw(
                CaptureError.BlockCountExceedsData,
                offset,
                $"The block at byte {offset} claims {count} records in {available} bytes."
            );
        }
        if (count == 0 && available > 0)
        {
            ThrowTrailingBytes(offset, available);
        }
    }

    /// <summary>Refuses the block at <paramref name="offset"/>, whose records leave bytes over.</summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void ThrowTrailingBytes(long offset, long extra) =>
        CaptureFormatException.Throw(
            CaptureError.BlockTrailingBytes,
            offset,
            $"{extra} bytes follow the last record of the block at byte {offset}."
        );
}
