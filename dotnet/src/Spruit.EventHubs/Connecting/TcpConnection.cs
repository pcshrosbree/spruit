using System.Net;
using System.Net.Sockets;

namespace Spruit.EventHubs.Connecting;

/// <summary>Connects directly over TCP, for storage and for a hub.</summary>
internal static class TcpConnection
{
    /// <summary>Tries one address after the other until one of them answers.</summary>
    /// <param name="addresses">The addresses of one host, in the order in which they are tried.</param>
    /// <param name="port">The port.</param>
    /// <param name="cancellationToken">
    /// Fires when nobody waits any more, and ends all of it. There is no limit for one address: the next one gets its turn only when the system
    /// has given up on the one before, and that can take longer than anybody waits.
    /// </param>
    /// <returns>A stream that owns the connection.</returns>
    /// <exception cref="SocketException">None of them can be reached. It says why the last one could not.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the connection any more.</exception>
    /// <exception cref="IOException">The connection has gone again.</exception>
    /// <exception cref="NotSupportedException">The machine has no such addresses.</exception>
    /// <exception cref="System.Security.SecurityException">The machine does not allow it.</exception>
    public static async Task<Stream> ConnectAsync(IPAddress[] addresses, int port, CancellationToken cancellationToken)
    {
#pragma warning disable CA2000, IDISP001 // The stream owns it. Without one, it is disposed of here.
        Socket socket = new(SocketType.Stream, ProtocolType.Tcp);
#pragma warning restore CA2000, IDISP001
        NetworkStream? stream = null;
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(addresses, port, cancellationToken).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            return stream;
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run, and the connecting may go on. Closing twice does no harm.
            socket.Dispose();
            throw;
        }
        finally
        {
            if (stream is null)
            {
                socket.Dispose();
            }
        }
    }
}
