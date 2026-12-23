using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>How far a file has been read.</summary>
/// <param name="Offset">Where the next block starts.</param>
/// <param name="Decompressed">What the blocks before it took decompressed, in a file whose codec is <c>deflate</c>.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CapturePosition(int Offset, long Decompressed);

/// <summary>One block whose framing is sound.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly ref struct CaptureBlock
{
    /// <summary>Where the block starts in the file.</summary>
    public required int Offset { get; init; }

    /// <summary>The number of records it claims.</summary>
    public required long Count { get; init; }

    /// <summary>
    /// Its records, decompressed: in the file's own bytes, which belong to whoever opened the file, or in the buffer of the
    /// <see cref="CaptureBlocks"/> that read it. Valid until the next block is read.
    /// </summary>
    public required ReadOnlySpan<byte> Data { get; init; }

    /// <summary>The position after it, for <see cref="CaptureBlocks.Pass"/>.</summary>
    public required CapturePosition After { get; init; }
}

/// <summary>
/// The framing of a file's blocks (CAP-16 to CAP-21): each one's record count, size, data and sync marker, and its
/// decompression. For one caller at a time.
/// </summary>
internal sealed class CaptureBlocks
{
    /// <summary>The fewest bytes a record takes with either expected schema: one for each of its six fields.</summary>
    private const int MinRecordBytes = 6;

    private readonly ReadOnlyMemory<byte> _file;
    private readonly CaptureHeader _header;
    private readonly CaptureLimits _limits;
    private CapturePosition _at;

    /// <summary>Made for the first <c>deflate</c> block, since most files have none.</summary>
    private CaptureInflater? _inflater;

    /// <summary>The blocks of <paramref name="file"/>, whose header has been read.</summary>
    public CaptureBlocks(ReadOnlyMemory<byte> file, CaptureHeader header, CaptureLimits limits)
    {
        _file = file;
        _header = header;
        _limits = limits;
        _at = new CapturePosition(header.End, 0);
    }

    /// <summary>
    /// Reads the next block, or returns false at the end of the file. It does not move on: until <see cref="Pass"/> is
    /// called, it gives the same block or the same error again.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block's framing or compression is damaged, or it goes over a limit.</exception>
    public bool TryRead(out CaptureBlock block)
    {
        block = default;
        int offset = _at.Offset;
        ReadOnlySpan<byte> file = _file.Span;
        // A file has at least one block. Where the first one is missing, the read below fails.
        if (offset >= file.Length && offset != _header.End)
        {
            return false;
        }
        AvroCursor cursor = new(file, offset);
        long count = ReadCount(ref cursor);
        int size = ReadSize(ref cursor);
        int dataOffset = cursor.Position;
        ReadOnlySpan<byte> data = cursor.Take(size, "block's data");
        int syncOffset = cursor.Position;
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
            data = Inflate(dataOffset, size);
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

    /// <summary>Moves on to <paramref name="after"/>, the position after the block that was read last.</summary>
    public void Pass(CapturePosition after) => _at = after;

    private long ReadCount(ref AvroCursor cursor)
    {
        int start = cursor.Position;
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
            CaptureFormatException.Throw(
                CaptureError.BlockTooManyRecords,
                start,
                $"The block at byte {start} claims {count} records, over the limit of {_limits.MaxBlockRecords}."
            );
        }
        return count;
    }

    private int ReadSize(ref AvroCursor cursor)
    {
        int start = cursor.Position;
        int size = cursor.ReadLength("block's data");
        if (size > _limits.MaxBlockBytes)
        {
            CaptureFormatException.Throw(
                CaptureError.BlockTooLarge,
                start,
                $"The block's data at byte {start} is {size} bytes, over the limit of {_limits.MaxBlockBytes}."
            );
        }
        return size;
    }

    /// <summary>
    /// Decompresses the stored bytes at <paramref name="offset"/>. The smallest limit that applies names the error, and of
    /// equal ones the first: the block's own, its ratio, what the whole file has left.
    /// </summary>
    private ReadOnlySpan<byte> Inflate(int offset, int size)
    {
        long limit = _limits.MaxDecompressedBlockBytes;
        CaptureError over = CaptureError.DecompressedBlockTooLarge;
        long grown = (long)size * _limits.MaxCompressionRatio;
        if (grown < limit)
        {
            limit = grown;
            over = CaptureError.CompressionRatioExceeded;
        }
        long left = _limits.MaxDecompressedFileBytes - _at.Decompressed;
        if (left < limit)
        {
            limit = left;
            over = CaptureError.DecompressedFileTooLarge;
        }
        _inflater ??= new CaptureInflater();
        ReadOnlyMemory<byte> stored = _file.Slice(offset, size);
        // The limit is at most the block's own, which is an int.
        InflateResult result = _inflater.Inflate(stored, (int)limit, out ReadOnlySpan<byte> data);
        if (result != InflateResult.Done)
        {
            ThrowNotInflated(result, offset, over);
        }
        return data;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void ThrowNotInflated(InflateResult result, int offset, CaptureError over)
    {
        CaptureError error = result switch
        {
            InflateResult.Corrupt => CaptureError.DeflateCorrupt,
            InflateResult.Truncated => CaptureError.DeflateTruncated,
            InflateResult.TrailingData => CaptureError.DeflateTrailingData,
            _ => over,
        };
        string what = error switch
        {
            CaptureError.DeflateCorrupt => "is corrupt",
            CaptureError.DeflateTruncated => "is cut short",
            CaptureError.DeflateTrailingData => "is followed by other bytes in its block",
            CaptureError.CompressionRatioExceeded => $"grows to more than {_limits.MaxCompressionRatio} times its size",
            CaptureError.DecompressedFileTooLarge =>
                $"takes its file over the limit of {_limits.MaxDecompressedFileBytes} decompressed bytes",
            _ => $"holds more than the limit of {_limits.MaxDecompressedBlockBytes} bytes",
        };
        CaptureFormatException.Throw(error, offset, $"The deflate stream at byte {offset} {what}.");
    }

    /// <summary>Checks the record count of the block at <paramref name="offset"/> against its decompressed data.</summary>
    private static void CheckCount(long count, int available, int offset)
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
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void ThrowTrailingBytes(int offset, int extra) =>
        CaptureFormatException.Throw(
            CaptureError.BlockTrailingBytes,
            offset,
            $"{extra} bytes follow the last record of the block at byte {offset}."
        );
}
