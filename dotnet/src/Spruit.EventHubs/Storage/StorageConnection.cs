using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>How Spruit connects to storage (decision 0101).</summary>
/// <remarks>
/// The library's own connection is not used. It takes a proxy from the environment by a rule of its own, and what a program sets for the
/// whole process can change it.
/// </remarks>
internal static class StorageConnection
{
    /// <summary>So many kilobytes the headers of an answer have at most.</summary>
    private const int MostHeaderKilobytes = 64;

    /// <summary>A client for the requests of one hub. Whoever makes it disposes of it.</summary>
    /// <param name="hub">Is told when the name of the storage account is found.</param>
#pragma warning disable CA2000 // The client disposes of its handler.
    public static HttpClient CreateClient(StorageMemory hub) => CreateClient(CreateHandler(hub));
#pragma warning restore CA2000

    /// <summary>A client over this handler, without a time limit: the only one is that of the request with all its tries.</summary>
    public static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Connects directly, and follows no redirect. The certificate has to be one that the machine trusts, for the name in the address: .NET
    /// checks that, and <see cref="CertificateCheck"/> accepts only what .NET has found to be sound.
    /// </summary>
    /// <param name="hub">Is told when the name of the storage account is found.</param>
    public static SocketsHttpHandler CreateHandler(StorageMemory hub) =>
        new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            // Spruit counts the bytes that come, and asks for exact ranges.
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = MostHeaderKilobytes,
            // Without it, .NET makes no span of its own for a request, and sends no trace id to storage.
            ActivityHeadersPropagator = null,
            SslOptions = new SslClientAuthenticationOptions
            {
                // Whoever answers can write any address into a certificate. These settings tell .NET to ask none of them (decision 0106).
                // The three stand together: this takes the place of what .NET would set for the chain. By itself, it would ask whether a
                // certificate has been withdrawn.
                // On macOS, we haven't been able to confirm that nothing is fetched while a certificate is checked, and the documentation
                // doesn't promise it there (decision 0115).
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                    TrustMode = X509ChainTrustMode.System,
                },
                RemoteCertificateValidationCallback = CertificateCheck.IsSound,
            },
            // Spruit does not read the body of a failure. .NET would do so in the background, to use the connection again.
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            ConnectCallback = (connection, cancellationToken) =>
                ConnectAsync(connection.DnsEndPoint, hub, cancellationToken),
#pragma warning disable IDISP004 // The client disposes of what it gets here.
            PlaintextStreamFilter = static (connection, _) =>
                connection.NegotiatedHttpVersion == HttpVersion.Version11
                    ? ValueTask.FromResult<Stream>(new ConnectionStream(connection.PlaintextStream))
                    // In a later version several requests share a connection, and nobody could tell whose bytes come.
                    : throw new IOException("Storage is asked over HTTP/1.1 only."),
#pragma warning restore IDISP004
        };

    /// <summary>
    /// Finds the name, then connects, as .NET does by itself. In between, the hub learns that the name is there. That counts also if
    /// connecting then fails or hangs (decision 0093, point 4), and .NET tells nobody.
    /// </summary>
    /// <exception cref="SocketException">There is no such name, or none of its addresses can be reached.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the connection any more.</exception>
    /// <exception cref="IOException">The connection has gone again.</exception>
    /// <exception cref="NotSupportedException">The machine has no such addresses.</exception>
    /// <exception cref="System.Security.SecurityException">The machine does not allow it.</exception>
    private static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint host,
        StorageMemory hub,
        CancellationToken cancellationToken
    )
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host.Host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }
        hub.NameWasFound();
        return await ConnectAsync(addresses, host.Port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tries one address after the other until one of them answers.</summary>
    /// <exception cref="SocketException">None of them can be reached. It says why the last one could not.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the connection any more.</exception>
    /// <exception cref="IOException">The connection has gone again.</exception>
    /// <exception cref="NotSupportedException">The machine has no such addresses.</exception>
    /// <exception cref="System.Security.SecurityException">The machine does not allow it.</exception>
    internal static async Task<Stream> ConnectAsync(
        IPAddress[] addresses,
        int port,
        CancellationToken cancellationToken
    )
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
        finally
        {
            if (stream is null)
            {
                socket.Dispose();
            }
        }
    }
}
