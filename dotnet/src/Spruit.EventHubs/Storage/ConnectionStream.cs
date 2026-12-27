namespace Spruit.EventHubs.Storage;

/// <summary>
/// The bytes of a connection to storage, as HTTP writes and reads them. It tells the try of each piece that comes, also in the middle of
/// the headers.
/// </summary>
/// <remarks>
/// It also stops .NET's client from sending a request again by itself. The client does that if a connection that it has used before
/// breaks before a byte of the answer, and no setting turns it off. Every further try is for Spruit's rule to decide (decision 0072,
/// point 3).
/// </remarks>
/// <param name="inner">The connection, behind the encryption.</param>
internal sealed class ConnectionStream(Stream inner) : Stream
{
    /// <summary>Whose request has gone out last. A connection carries one at a time.</summary>
    private StorageTry? _current;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => true;

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always.</exception>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always.</exception>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (read > 0)
        {
            _current?.Hears();
        }
        return read;
    }

    /// <inheritdoc/>
    /// <exception cref="IOException">The connection has broken.</exception>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    /// <exception cref="IOException">The request belongs to no try, or has begun to go out over another connection.</exception>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (StorageTry.OnItsWay is not { } current || !current.MayUse(this))
        {
            throw new IOException("Only Spruit's own rule sends a request again.");
        }
        _current = current;
        return inner.WriteAsync(buffer, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="IOException">The request belongs to no try, or has begun to go out over another connection.</exception>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override void Flush() => throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always.</exception>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always.</exception>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
#pragma warning disable IDISP007 // The client has given it away for this one.
            inner.Dispose();
#pragma warning restore IDISP007
        }
        base.Dispose(disposing);
    }
}
