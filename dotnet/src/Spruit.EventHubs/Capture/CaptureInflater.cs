using System.IO.Compression;

namespace Spruit.EventHubs.Capture;

/// <summary>What became of a raw deflate stream.</summary>
internal enum InflateResult
{
    /// <summary>All of it was decompressed, within the limit, and nothing follows it.</summary>
    Done,

    /// <summary>The bytes are not valid deflate.</summary>
    Corrupt,

    /// <summary>The bytes end before the stream does.</summary>
    Truncated,

    /// <summary>Bytes follow the stream's end.</summary>
    TrailingData,

    /// <summary>The stream holds more than the limit.</summary>
    OverLimit,
}

/// <summary>
/// Raw deflate decompression into a buffer that is used again, under a size limit. For one caller at a time.
/// </summary>
/// <remarks>
/// <see cref="DeflateStream"/> does not say whether a stream was cut short, or whether bytes follow it. What it asks its
/// source for tells both. It cannot be used again for another stream, so each block costs a new one, with its virtual
/// calls: .NET 10 has no decompressor that can be reset. Everything else here is used again.
/// </remarks>
#pragma warning disable CA1001 // Types that own disposable fields should be disposable. The source holds nothing to release.
internal sealed class CaptureInflater
#pragma warning restore CA1001
{
    /// <summary>The buffer's first size. It doubles from there, up to the limit.</summary>
    private const int FirstBufferBytes = 64 * 1024;

    private readonly Source _source = new();
    private byte[] _buffer = [];

    /// <summary>
    /// Decompresses <paramref name="input"/>, which must be one whole raw deflate stream, into at most
    /// <paramref name="limit"/> bytes. <paramref name="data"/> is in this decompressor's buffer until its next call. If the
    /// stream goes over the limit, it is what was decompressed until that showed.
    /// </summary>
    public InflateResult Inflate(ReadOnlyMemory<byte> input, int limit, out ReadOnlySpan<byte> data)
    {
        // One byte more than the limit, so that a stream that writes it is known to be over. The buffer can be larger than
        // that from an earlier block, and must not raise this block's limit.
        int ceiling = (int)Math.Min(limit + 1L, Array.MaxLength);
        _source.Start(input, int.MaxValue);
        InflateResult result = Read(ceiling, out int written, out int end);
        if (result == InflateResult.Corrupt && end == ceiling)
        {
            // The exception does not say how much that last read wrote, and it could have written the byte over the limit,
            // which would come first. Byte by byte, that byte comes back before what follows it is read. Only if one byte of
            // the stream holds the end of the one and all of the other fault does the stream still count as corrupt.
            _source.Start(input, 1);
            result = Read(ceiling, out written, out _);
        }
        data = result is InflateResult.Done or InflateResult.OverLimit ? _buffer.AsSpan(0, written) : default;
        return result;
    }

    /// <summary>
    /// Decompresses what the source holds into the buffer, up to <paramref name="ceiling"/>. <paramref name="end"/> is how
    /// far the last read could write.
    /// </summary>
    private InflateResult Read(int ceiling, out int written, out int end)
    {
        written = 0;
        end = 0;
        using DeflateStream stream = new(_source, CompressionMode.Decompress, leaveOpen: true);
        try
        {
            while (true)
            {
                if (written == _buffer.Length)
                {
                    Grow(ceiling);
                }
                end = Math.Min(_buffer.Length, ceiling);
                int read = stream.Read(_buffer.AsSpan(written, end - written));
                written += read;
                if (written == ceiling)
                {
                    return InflateResult.OverLimit;
                }
                if (read == 0)
                {
                    break;
                }
            }
        }
        catch (InvalidDataException)
        {
            return _source.RanOut ? InflateResult.Truncated : InflateResult.Corrupt;
        }
        if (_source.RanOut)
        {
            return InflateResult.Truncated;
        }
        return _source.IsUsedUp ? InflateResult.Done : InflateResult.TrailingData;
    }

    /// <summary>Doubles the buffer, up to <paramref name="ceiling"/> bytes, and keeps what it holds.</summary>
    private void Grow(int ceiling)
    {
        int size = (int)Math.Min(Math.Max(2L * _buffer.Length, FirstBufferBytes), ceiling);
        byte[] larger = GC.AllocateUninitializedArray<byte>(size);
        _buffer.CopyTo(larger, 0);
        _buffer = larger;
    }

    /// <summary>
    /// Hands out all bytes but the last, and then the last one by itself. So a whole stream is one for which that byte was
    /// asked for and nothing more: a stream that ends earlier leaves it, and one that is cut short asks again.
    /// </summary>
    private sealed class Source : Stream
    {
        private ReadOnlyMemory<byte> _input;
        private int _position;
        private int _step;

        /// <summary>Starts again with these bytes, and hands out at most <paramref name="step"/> of them at a time.</summary>
        public void Start(ReadOnlyMemory<byte> input, int step)
        {
            _step = step;
            _input = input;
            _position = 0;
            RanOut = false;
        }

        /// <summary>Whether more was asked for than there is.</summary>
        public bool RanOut { get; private set; }

        /// <summary>Whether every byte was handed out.</summary>
        public bool IsUsedUp => _position == _input.Length;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            if (IsUsedUp)
            {
                RanOut |= !buffer.IsEmpty;
                return 0;
            }
            int left = _input.Length - _position;
            int count = Math.Min(Math.Min(buffer.Length, _step), Math.Max(left - 1, 1));
            _input.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
