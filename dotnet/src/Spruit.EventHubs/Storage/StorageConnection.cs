using System.Net;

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
#pragma warning disable CA2000 // The client disposes of its handler.
    public static HttpClient CreateClient() => CreateClient(CreateHandler());
#pragma warning restore CA2000

    /// <summary>A client over this handler, without a time limit: the only one is that of the request with all its tries.</summary>
    public static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Connects directly, and follows no redirect. The certificate has to be one that the machine trusts, for the name in the address: that
    /// is what .NET checks if nobody puts a check of his own in its place, and there is no way to do that here.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() =>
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
            // Spruit does not read the body of a failure. .NET would do so in the background, to use the connection again.
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
#pragma warning disable IDISP004 // The client disposes of what it gets here.
            PlaintextStreamFilter = static (connection, _) =>
                connection.NegotiatedHttpVersion == HttpVersion.Version11
                    ? ValueTask.FromResult<Stream>(new ConnectionStream(connection.PlaintextStream))
                    // In a later version several requests share a connection, and nobody could tell whose bytes come.
                    : throw new IOException("Storage is asked over HTTP/1.1 only."),
#pragma warning restore IDISP004
        };
}
