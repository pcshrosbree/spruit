using System.Buffers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Transport;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Gives the AMQP library a stream that is open already. So the library looks up no name, opens no socket and judges no certificate:
/// <see cref="HubStream"/> does all that.
/// </summary>
/// <param name="stream">The connection. It is closed with this.</param>
/// <param name="silence">Hears of each byte that comes.</param>
internal sealed class HubTransport(Stream stream, HubSilence silence) : TransportBase("hub")
{
    /// <summary>
    /// After so many reads in a row that did not have to wait, the next one is told as if it had. The library reads on the thread that it
    /// happens to have for as long as bytes are there, and that can be the one on which somebody opens the connection.
    /// </summary>
    public const int MostAtOnce = 64;

    private int _atOnce;

    /// <summary>The library writes it into its own trace. Spruit gives it no address.</summary>
    public override string LocalEndPoint => "";

    /// <inheritdoc cref="LocalEndPoint"/>
    public override string RemoteEndPoint => "";

    /// <summary>For the library's own count of bytes, which Spruit does not use.</summary>
    public override void SetMonitor(ITransportMonitor usageMeter) { }

    /// <summary>Writes what the library has given.</summary>
    /// <returns>False if it is done already. Then the library looks at <paramref name="args"/>, and nobody calls it.</returns>
    public override bool WriteAsync(TransportAsyncCallbackArgs args)
    {
        Task work = WriteAllAsync(args);
        return work.IsCompleted ? IsDone(args) : IsToldLater(work, args);
    }

    /// <summary>Reads what is there, up to what the library has room for.</summary>
    /// <returns>As for <see cref="WriteAsync"/>.</returns>
    public override bool ReadAsync(TransportAsyncCallbackArgs args)
    {
        Task work = ReadSomeAsync(args);
        if (work.IsCompleted && _atOnce < MostAtOnce)
        {
            _atOnce++;
            return IsDone(args);
        }
        _atOnce = 0;
        return IsToldLater(work, args);
    }

    private static bool IsDone(TransportAsyncCallbackArgs args)
    {
        args.CompletedSynchronously = true;
        return false;
    }

    private static bool IsToldLater(Task work, TransportAsyncCallbackArgs args)
    {
        args.CompletedSynchronously = false;
        // The work does not fail: what went wrong is in the arguments. If it is done already, this still calls from another thread.
        work.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => args.CompletedCallback(args));
        return true;
    }

    private async Task ReadSomeAsync(TransportAsyncCallbackArgs args)
    {
        try
        {
            int read = await stream.ReadAsync(args.Buffer.AsMemory(args.Offset, args.Count)).ConfigureAwait(false);
            if (read > 0 && !silence.Heard())
            {
                // Otherwise they could still give the connection another end than its silence.
                throw new IOException("The connection was silent for too long.");
            }
            args.BytesTransfered = read;
        }
#pragma warning disable CA1031 // The library waits for this, and hears of a failure in no other way.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The library uses the arguments again, so the number of the last time can still be there.
            args.BytesTransfered = 0;
            args.Exception = exception;
        }
    }

    private async Task WriteAllAsync(TransportAsyncCallbackArgs args)
    {
        try
        {
            if (args.ByteBufferList is { } pieces)
            {
                await WriteTogetherAsync(pieces, args.Count).ConfigureAwait(false);
            }
            else
            {
                await stream.WriteAsync(args.Buffer.AsMemory(args.Offset, args.Count)).ConfigureAwait(false);
            }
            args.BytesTransfered = args.Count;
        }
#pragma warning disable CA1031 // The library waits for this, and hears of a failure in no other way.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The library uses the arguments again, so the number of the last time can still be there.
            args.BytesTransfered = 0;
            args.Exception = exception;
        }
    }

    /// <summary>Writes several pieces at once, so that the encryption does not make a small record of each.</summary>
    /// <exception cref="IOException">The connection is broken.</exception>
    /// <exception cref="ObjectDisposedException">It was closed.</exception>
    /// <exception cref="OperationCanceledException">Never: nobody can give it up.</exception>
    /// <exception cref="NotSupportedException">Never: the stream can be written to.</exception>
    private async Task WriteTogetherAsync(IList<ByteBuffer> pieces, int count)
    {
        byte[] together = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            int at = 0;
            foreach (ByteBuffer piece in pieces)
            {
                piece.Buffer.AsSpan(piece.Offset, piece.Length).CopyTo(together.AsSpan(at));
                at += piece.Length;
            }
            await stream.WriteAsync(together.AsMemory(0, count)).ConfigureAwait(false);
        }
        finally
        {
            // A token can be among them, and the next user of the array must not find it.
            ArrayPool<byte>.Shared.Return(together, clearArray: true);
        }
    }

    /// <inheritdoc/>
    protected override bool CloseInternal()
    {
        Close(stream);
        return true;
    }

    /// <inheritdoc/>
    protected override void AbortInternal() => Close(stream);

    /// <summary>
    /// Closes the stream of a connection that is over. If that fails, there is nothing that anybody could do, and it must not hide why the
    /// connection ended.
    /// </summary>
    /// <remarks>
    /// A lack of memory does not come out either: a timer calls this after two silent minutes, and an exception on its thread would end the whole
    /// program. Whoever goes on afterwards needs memory too, and hears of the lack then.
    /// </remarks>
    public static void Close(Stream stream)
    {
        try
        {
#pragma warning disable IDISP007 // The connection's stream ends with it, whichever side ends it.
            stream.Dispose();
#pragma warning restore IDISP007
        }
#pragma warning disable CA1031 // The end of a connection. See above.
        catch (Exception)
#pragma warning restore CA1031
        {
            // It is not used any more in any case.
        }
    }
}

/// <summary>Where the library would say how to connect. Here it says that the connection is there.</summary>
internal sealed class HubTransportSettings(HubTransport transport) : TransportSettings
{
    /// <inheritdoc/>
    public override TransportInitiator CreateInitiator() => new Ready(transport);

    /// <summary>Spruit never waits for others to connect to it.</summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    public override TransportListener CreateListener() => throw new NotSupportedException();

    private sealed class Ready(HubTransport transport) : TransportInitiator
    {
        /// <inheritdoc/>
        public override bool ConnectAsync(TimeSpan timeout, TransportAsyncCallbackArgs callbackArgs)
        {
            transport.Open();
            callbackArgs.Transport = transport;
            callbackArgs.CompletedSynchronously = true;
            return false;
        }
    }
}
