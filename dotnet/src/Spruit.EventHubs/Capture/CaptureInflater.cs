using System.IO.Compression;

namespace Spruit.EventHubs.Capture;

/// <summary>What became of a raw deflate stream.</summary>
internal enum InflateResult
{
    /// <summary>All of it was decompressed, within the limit, and nothing follows it.</summary>
    Done,

    /// <summary>The bytes are not valid deflate, or end before the stream does.</summary>
    Corrupt,

    /// <summary>Bytes follow the stream's end.</summary>
    TrailingData,

    /// <summary>The stream holds more than the limit.</summary>
    OverLimit,
}

/// <summary>
/// Raw deflate decompression into a buffer that is used again, under a size limit. For one caller at a time.
/// </summary>
/// <remarks>
/// <c>DeflateStream</c> does not say whether a stream was cut short, or whether bytes follow it. What it asks its
/// source for tells both. It cannot be used again for another stream, so each block costs a new one, with its virtual
/// calls: .NET 10 has no decompressor that can be reset. Everything else here is used again.
/// </remarks>
#pragma warning disable CA1001 // Types that own disposable fields should be disposable. The source holds nothing to release.
internal sealed class CaptureInflater
#pragma warning restore CA1001
{
    /// <summary>The buffer's first size. It doubles from there, up to the limit.</summary>
    private const int FirstBufferBytes = 64 * 1024;

    /// <summary>
    /// The buffer always stays if no stream has held more than this. It can have up to twice as much room, since it doubles when
    /// it is full, also if the stream ends there.
    /// </summary>
    public const int AlwaysKeptBytes = 1024 * 1024;

    private readonly Source _source = new();
    private byte[] _buffer = [];
    private SpareRoom _spare = new(AlwaysKeptBytes);
    private bool _isTooMuch;

    /// <summary>
    /// Decompresses <paramref name="input"/>, which must be one whole raw deflate stream, into at most
    /// <paramref name="limit"/> bytes. <paramref name="data"/> is in this decompressor's buffer until its next call. If the
    /// stream goes over the limit, it is what was decompressed until that showed.
    /// </summary>
    /// <remarks>
    /// A stream that is not valid can also go over the limit. Then either result is right (CAP-32): the exception that
    /// <c>DeflateStream</c> throws does not say how much it had written.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The limit is negative, or more than <see cref="CaptureLimits.HighestDecompressedBlockBytes"/>.
    /// </exception>
    public InflateResult Inflate(ReadOnlyMemory<byte> input, int limit, out ReadOnlySpan<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, CaptureLimits.HighestDecompressedBlockBytes);
        // One byte more than the limit, so that a stream that writes it is known to be over. The buffer can be larger than
        // that from an earlier block, and must not raise this block's limit.
        int ceiling = limit + 1;
        if (_isTooMuch)
        {
            Release();
        }
        _source.Start(input);
        try
        {
            InflateResult result = Read(ceiling, out int written);
            _isTooMuch = _spare.IsTooMuchAfter(written);
            data = result is InflateResult.Done or InflateResult.OverLimit ? _buffer.AsSpan(0, written) : default;
            return result;
        }
        finally
        {
            // This decompressor can outlive the file that the stream is in.
            _source.Start(default);
        }
    }

    /// <summary>Gives the buffer back. The data that came last is no longer valid.</summary>
    public void Release()
    {
        _spare.StartAgain();
        _buffer = [];
    }

    /// <summary>Decompresses what the source holds into the buffer, up to <paramref name="ceiling"/>.</summary>
    private InflateResult Read(int ceiling, out int written)
    {
        written = 0;
#pragma warning disable RS0030 // This is the decompressor with the limit: Read stops at `ceiling` bytes.
        using DeflateStream stream = new(_source, CompressionMode.Decompress, leaveOpen: true);
#pragma warning restore RS0030
        try
        {
            while (true)
            {
                if (written == _buffer.Length)
                {
                    Grow(ceiling);
                }
                int end = Math.Min(_buffer.Length, ceiling);
#pragma warning disable RS0030 // As above: `end` is never past `ceiling`.
                int read = stream.Read(_buffer.AsSpan(written, end - written));
#pragma warning restore RS0030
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
            return InflateResult.Corrupt;
        }
        if (_source.RanOut)
        {
            return InflateResult.Corrupt;
        }
        return _source.IsUsedUp ? InflateResult.Done : InflateResult.TrailingData;
    }

    /// <summary>Doubles the buffer, up to <paramref name="ceiling"/> bytes, and keeps what it holds.</summary>
    private void Grow(int ceiling)
    {
        int size = (int)Math.Min(Math.Max(2L * _buffer.Length, FirstBufferBytes), ceiling);
        // SAFETY: the array can hold old memory, and none of it is handed out. Read grows the buffer only when this stream has
        // filled it, so the copy below takes only bytes of this stream. Inflate returns only the first `written` bytes, each of
        // which the stream has written.
#pragma warning disable RS0030 // Shown to be safe above.
        byte[] larger = GC.AllocateUninitializedArray<byte>(size);
#pragma warning restore RS0030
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

        /// <summary>Whether more was asked for than there is.</summary>
        public bool RanOut { get; private set; }

        /// <summary>Whether every byte was handed out.</summary>
        public bool IsUsedUp => _position == _input.Length;

        /// <summary>Starts again with these bytes.</summary>
        public void Start(ReadOnlyMemory<byte> input)
        {
            _input = input;
            _position = 0;
            RanOut = false;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        /// <inheritdoc/>
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc/>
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
            int count = Math.Min(buffer.Length, Math.Max(left - 1, 1));
            _input.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        /// <exception cref="ArgumentOutOfRangeException">The offset or count is negative, or the range goes past the buffer's end.</exception>
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush() { }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
