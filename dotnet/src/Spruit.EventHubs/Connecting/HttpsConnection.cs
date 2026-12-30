using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Spruit.EventHubs.Connecting;

/// <summary>How Spruit connects over HTTPS, whatever it asks for there (decision 0101).</summary>
internal static class HttpsConnection
{
    /// <summary>So many kilobytes the headers of an answer have at most.</summary>
    private const int MostHeaderKilobytes = 64;

    /// <summary>
    /// Connects directly, and follows no redirect. The certificate has to be one that the machine trusts, for the name in the address: .NET checks that, and
    /// <paramref name="check"/> may accept only what .NET has found to be sound.
    /// </summary>
    /// <param name="check">Has the last word on a certificate, and can note why one was refused.</param>
    /// <param name="nameWasFound">Is called when the name of the host is found, before anything connects. It must not throw.</param>
    /// <returns>The handler. Whoever asks for it disposes of it, and can add to its settings before the first request.</returns>
    public static SocketsHttpHandler CreateHandler(RemoteCertificateValidationCallback check, Action nameWasFound) =>
        new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            // A body stays as it came.
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = MostHeaderKilobytes,
            // Without it, .NET makes no span of its own for a request, and sends no trace id.
            ActivityHeadersPropagator = null,
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = CertificateTrust.CreatePolicy(),
                RemoteCertificateValidationCallback = check,
            },
            // If the caller leaves a body unread, .NET would read the rest in the background, to use the connection again.
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            ConnectCallback = (connection, cancellationToken) =>
                ConnectAsync(connection.DnsEndPoint, nameWasFound, cancellationToken),
        };

    /// <summary>
    /// Finds the name, then connects, as .NET does by itself. In between, it says that the name is there, which .NET tells nobody. That counts also if connecting
    /// then fails or hangs.
    /// </summary>
    /// <exception cref="SocketException">There is no such name, or none of its addresses can be reached.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the connection any more.</exception>
    /// <exception cref="IOException">The connection has gone again.</exception>
    /// <exception cref="NotSupportedException">The machine has no such addresses.</exception>
    /// <exception cref="System.Security.SecurityException">The machine does not allow it.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint host,
        Action nameWasFound,
        CancellationToken cancellationToken
    )
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host.Host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }
        nameWasFound();
        Task<Stream> connecting = TcpConnection.ConnectAsync(addresses, host.Port, cancellationToken);
        try
        {
            return await connecting.ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the connecting can go on, and nobody gets the connection.
            LeftBehind.CloseOnceThere(connecting);
            throw;
        }
    }
}
