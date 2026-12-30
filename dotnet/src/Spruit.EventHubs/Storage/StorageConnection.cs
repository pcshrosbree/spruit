using System.Net;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>How Spruit connects to storage (decision 0101).</summary>
/// <remarks>
/// The library's own connection is not used. It takes a proxy from the environment by a rule of its own, and what a program sets for the
/// whole process can change it.
/// </remarks>
internal static class StorageConnection
{
    /// <summary>A client for the requests of one hub. Whoever makes it disposes of it.</summary>
    /// <param name="hub">Is told when the name of the storage account is found.</param>
#pragma warning disable CA2000 // The client disposes of its handler.
    public static HttpClient CreateClient(StorageMemory hub) => CreateClient(CreateHandler(hub));
#pragma warning restore CA2000

    /// <summary>A client over this handler, without a time limit: the only one is that of the request with all its tries.</summary>
    public static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// The settings that every HTTPS connection of Spruit has, and what is storage's own: its note on a certificate that was refused, and the count of the bytes
    /// that come. <see cref="CertificateCheck"/> accepts only what .NET has found to be sound.
    /// </summary>
    /// <param name="hub">Is told when the name of the storage account is found. That counts also if connecting then fails or hangs (decision 0093, point 4).</param>
    public static SocketsHttpHandler CreateHandler(StorageMemory hub)
    {
        SocketsHttpHandler handler = HttpsConnection.CreateHandler(CertificateCheck.IsSound, hub.NameWasFound);
#pragma warning disable IDISP004 // The client disposes of what it gets here.
        handler.PlaintextStreamFilter = static (connection, _) =>
            connection.NegotiatedHttpVersion == HttpVersion.Version11
                ? ValueTask.FromResult<Stream>(new ConnectionStream(connection.PlaintextStream))
                // In a later version several requests share a connection, and nobody could tell whose bytes come.
                : throw new IOException("Storage is asked over HTTP/1.1 only.");
#pragma warning restore IDISP004
        return handler;
    }
}
