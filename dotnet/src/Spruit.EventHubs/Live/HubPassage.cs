using System.Buffers;
using System.Runtime.CompilerServices;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Transport;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// One direction of a connection: the reads that the AMQP library asks for, or the writes. There is one at a time, and the memory for it is the
/// library's.
/// </summary>
/// <remarks>
/// The library uses that memory again as soon as it hears that a read or a write is over. So it hears so only of one that has ended. If that is
/// not certain, the connection is ended, and the library isn't told: whoever uses the connection goes by its end, which keeps the reason. If the read or the write
/// ends well after all, the library can still hear of that, and it is true then. The callback is made here, before the first begins.
/// </remarks>
internal abstract class HubPassage
{
    private readonly Action<Exception?, bool> _hasBroken;
    private readonly Action _isOver;

    /// <summary>What the library has given for the one that is under way, or null.</summary>
    private TransportAsyncCallbackArgs? _args;

    /// <summary>Nothing is under way yet.</summary>
    /// <param name="hasBroken">Ends the connection, and closes its stream. It gets what has failed, or null, and whether that is a lack of memory.</param>
    protected HubPassage(Action<Exception?, bool> hasBroken)
    {
        _hasBroken = hasBroken;
        _isOver = TellLater;
    }

    /// <summary>Begins to read or to write.</summary>
    /// <returns>
    /// False if it is done already. Then the library looks at <paramref name="args"/>, and nobody calls it. Otherwise it is called once it is
    /// done, or never if the connection has been ended here.
    /// </returns>
    public bool Begin(TransportAsyncCallbackArgs args)
    {
#pragma warning disable Ex0100 // Only for a type that it does not know. It knows each class.
        if (Interlocked.CompareExchange(ref _args, args, null) is not null)
#pragma warning restore Ex0100
        {
            // The library never does this. The one that is under way still uses its memory, and these can be the same arguments.
            Break(failure: null, lacksMemory: false);
            return true;
        }
        try
        {
            Start(args);
        }
#pragma warning disable CA1031 // The library waits for this, and hears of a failure in no other way.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            if (LackOfMemory.IsIn(failure))
            {
                // It may have begun.
                Break(failure, lacksMemory: true);
                return true;
            }
            args.CompletedSynchronously = true;
            return !HasEnded(args, failure);
        }
        try
        {
            if (IsToldAtOnce())
            {
                args.CompletedSynchronously = true;
                return !HasEnded(args, null);
            }
            args.CompletedSynchronously = false;
            CallWhenDone(_isOver);
        }
#pragma warning disable CA1031 // It has begun, so the library must not hear of a failure from this call.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            Break(failure, LackOfMemory.IsIn(failure));
        }
        return true;
    }

    /// <summary>Begins one.</summary>
    /// <exception cref="IOException">The connection is broken.</exception>
    /// <exception cref="ObjectDisposedException">It was closed.</exception>
    /// <exception cref="OperationCanceledException">Never: nobody can give it up.</exception>
    /// <exception cref="NotSupportedException">Never: the stream can be read and written to.</exception>
    protected abstract void Start(TransportAsyncCallbackArgs args);

    /// <summary>Whether the one that has begun is done, and the library may hear of it in the same call.</summary>
    protected abstract bool IsToldAtOnce();

    /// <summary>Has this called when the one that has begun is done. If it is done already, that comes from another thread.</summary>
    protected abstract void CallWhenDone(Action isOver);

    /// <summary>How many bytes it was. It throws what the read or the write has failed with.</summary>
    /// <exception cref="IOException">The connection is broken.</exception>
    /// <exception cref="ObjectDisposedException">It was closed.</exception>
    /// <exception cref="OperationCanceledException">Never: nobody can give it up.</exception>
    /// <exception cref="NotSupportedException">Never: the stream can be read and written to.</exception>
    protected abstract int Result(TransportAsyncCallbackArgs args);

    /// <summary>Lets go of what was needed for the one that has ended.</summary>
    protected abstract void LetGo();

    private void TellLater()
    {
        if (_args is { } args && HasEnded(args, null))
        {
            args.CompletedCallback(args);
        }
    }

    /// <summary>Writes into the arguments what has come of it, and makes room for the next one.</summary>
    /// <param name="args">What the library has given.</param>
    /// <param name="failure">Why it could not begin, or null if it has.</param>
    /// <returns>False if it is not certain that it has ended. Then the connection is over.</returns>
    private bool HasEnded(TransportAsyncCallbackArgs args, Exception? failure)
    {
        int count = 0;
        bool lacksMemory = false;
        try
        {
            try
            {
                count = failure is null ? Result(args) : 0;
            }
#pragma warning disable CA1031 // As in the call that begins it.
            catch (Exception found) when (!(lacksMemory = LackOfMemory.IsIn(found)))
#pragma warning restore CA1031
            {
                failure = found;
            }
            LetGo();
        }
#pragma warning disable CA1031 // Nobody stands above this but the library or a thread of the pool.
        catch (Exception found)
#pragma warning restore CA1031
        {
            // A lack of memory doesn't show that the stream is done with the memory. So an array isn't given back either: nobody else gets it, and it is collected.
            Break(found, lacksMemory || LackOfMemory.IsIn(found));
            return false;
        }
        // The library uses the arguments again, so what the last time has left can still be there.
        args.BytesTransfered = count;
        args.Exception = failure;
        // The library begins the next one from its callback.
        Volatile.Write(ref _args, null);
        return true;
    }

    private void Break(Exception? failure, bool lacksMemory)
    {
        try
        {
            _hasBroken(failure, lacksMemory);
        }
#pragma warning disable CA1031 // The top of a call from the library or from a thread of the pool. Nobody is left to tell.
        catch (Exception)
#pragma warning restore CA1031
        {
            // The connection has been ended as far as that was possible.
        }
    }
}

/// <summary>The reads of a connection. Each gives what is there, up to what the library has room for.</summary>
/// <param name="stream">The connection.</param>
/// <param name="silence">Hears of each byte that comes.</param>
/// <param name="hasBroken">Ends the connection, and closes its stream. It gets what has failed, or null, and whether that is a lack of memory.</param>
internal sealed class HubReads(Stream stream, HubSilence silence, Action<Exception?, bool> hasBroken)
    : HubPassage(hasBroken)
{
    private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _read;
    private int _atOnce;

    /// <inheritdoc/>
    protected override void Start(TransportAsyncCallbackArgs args) =>
#pragma warning disable CA2012 // It is asked for its result once, when it is done, and let go of before the next one.
        _read = stream.ReadAsync(args.Buffer.AsMemory(args.Offset, args.Count)).ConfigureAwait(false).GetAwaiter();
#pragma warning restore CA2012

    /// <inheritdoc/>
    protected override bool IsToldAtOnce()
    {
        if (_read.IsCompleted && _atOnce < HubTransport.MostAtOnce)
        {
            _atOnce++;
            return true;
        }
        _atOnce = 0;
        return false;
    }

    /// <inheritdoc/>
    protected override void CallWhenDone(Action isOver)
    {
        // The next read can begin on another thread before this call is back, and then the field is that one's.
        ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter read = _read;
        read.UnsafeOnCompleted(isOver);
    }

    /// <inheritdoc/>
    protected override int Result(TransportAsyncCallbackArgs args)
    {
#pragma warning disable VSTHRD002 // It is done, so nobody waits.
        int read = _read.GetResult();
#pragma warning restore VSTHRD002
        if (read > 0 && !silence.Heard())
        {
            // Otherwise they could still give the connection another end than its silence.
            throw new IOException("The connection was silent for too long.");
        }
        return read;
    }

    /// <inheritdoc/>
    protected override void LetGo() => _read = default;
}

/// <summary>The writes of a connection. Several pieces are written at once, so that the encryption does not make a small record of each.</summary>
/// <param name="stream">The connection.</param>
/// <param name="hasBroken">Ends the connection, and closes its stream. It gets what has failed, or null, and whether that is a lack of memory.</param>
internal sealed class HubWrites(Stream stream, Action<Exception?, bool> hasBroken) : HubPassage(hasBroken)
{
    private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _write;

    /// <summary>The pieces of a write in one array from the pool, or null.</summary>
    private byte[]? _together;

    /// <inheritdoc/>
    protected override void Start(TransportAsyncCallbackArgs args)
    {
        ReadOnlyMemory<byte> bytes = args.ByteBufferList is { } pieces
            ? Together(pieces, args.Count)
            : args.Buffer.AsMemory(args.Offset, args.Count);
#pragma warning disable CA2012 // As for a read.
        _write = stream.WriteAsync(bytes).ConfigureAwait(false).GetAwaiter();
#pragma warning restore CA2012
    }

    private ReadOnlyMemory<byte> Together(IList<ByteBuffer> pieces, int count)
    {
        byte[] together = ArrayPool<byte>.Shared.Rent(count);
        _together = together;
        int at = 0;
        // By number: to go through them as a sequence can need memory, and then the array would be lost.
        for (int i = 0; i < pieces.Count; i++)
        {
            ByteBuffer piece = pieces[i];
            piece.Buffer.AsSpan(piece.Offset, piece.Length).CopyTo(together.AsSpan(at));
            at += piece.Length;
        }
        return together.AsMemory(0, count);
    }

    /// <inheritdoc/>
    protected override bool IsToldAtOnce() => _write.IsCompleted;

    /// <inheritdoc/>
    protected override void CallWhenDone(Action isOver)
    {
        // As for a read.
        ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter write = _write;
        write.UnsafeOnCompleted(isOver);
    }

    /// <inheritdoc/>
    protected override int Result(TransportAsyncCallbackArgs args)
    {
#pragma warning disable VSTHRD002 // It is done, so nobody waits.
        _write.GetResult();
#pragma warning restore VSTHRD002
        return args.Count;
    }

    /// <inheritdoc/>
    protected override void LetGo()
    {
        _write = default;
        if (_together is { } together)
        {
            _together = null;
            // A token can be among them, and the next user of the array must not find it.
            ArrayPool<byte>.Shared.Return(together, clearArray: true);
        }
    }
}
