using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Transport;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Gives the AMQP library a stream that is open already. So the library looks up no name, opens no socket and judges no certificate:
/// <see cref="HubStream"/> does all that.
/// </summary>
/// <param name="stream">The connection. It is closed with this.</param>
/// <param name="silence">Hears of each byte that comes.</param>
/// <param name="hasBroken">
/// Ends the connection, and closes its stream. It is called if nobody can say whether a read or a write is over. It gets what has failed, or null, and whether
/// that is a lack of memory.
/// </param>
internal sealed class HubTransport(Stream stream, HubSilence silence, Action<Exception?, bool> hasBroken)
    : TransportBase("hub")
{
    /// <summary>
    /// After so many reads in a row that did not have to wait, the next one is told as if it had. The library reads on the thread that it
    /// happens to have for as long as bytes are there, and that can be the one on which somebody opens the connection.
    /// </summary>
    public const int MostAtOnce = 64;

    private readonly HubReads _reads = new(stream, silence, hasBroken);
    private readonly HubWrites _writes = new(stream, hasBroken);

    /// <summary>The library writes it into its own trace. Spruit gives it no address.</summary>
    public override string LocalEndPoint => "";

    /// <inheritdoc cref="LocalEndPoint"/>
    public override string RemoteEndPoint => "";

    /// <summary>For the library's own count of bytes, which Spruit does not use.</summary>
    public override void SetMonitor(ITransportMonitor usageMeter) { }

    /// <summary>Writes what the library has given.</summary>
    /// <returns>As for <see cref="HubPassage.Begin"/>.</returns>
    public override bool WriteAsync(TransportAsyncCallbackArgs args) => _writes.Begin(args);

    /// <summary>Reads what is there, up to what the library has room for.</summary>
    /// <returns>As for <see cref="HubPassage.Begin"/>.</returns>
    public override bool ReadAsync(TransportAsyncCallbackArgs args) => _reads.Begin(args);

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
