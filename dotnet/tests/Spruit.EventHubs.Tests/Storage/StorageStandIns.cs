using System.Globalization;
using System.Text;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// Sends what is meant for storage to a server of the test. The library gives a token to an <c>https</c> address only, and the server here
/// speaks plain HTTP.
/// </summary>
internal sealed class ToServer(int port, HttpMessageHandler handler, string host = "127.0.0.1")
    : DelegatingHandler(handler)
{
    /// <summary>A client whose requests all go to that server. It disposes of the handlers.</summary>
#pragma warning disable CA2000, IDISP004 // The client does it.
    public static HttpClient Client(int port, StorageMemory? hub = null, string host = "127.0.0.1") =>
        StorageConnection.CreateClient(
            new ToServer(port, StorageConnection.CreateHandler(hub ?? new StorageMemory()), host)
        );

    /// <summary>
    /// The same, and it keeps hold of the stream of each connection. .NET closes a connection that nobody has any more when it next collects garbage. For
    /// a test that looks who closes one, that would be a matter of chance.
    /// </summary>
    public static HttpClient ClientThatHolds(int port)
    {
        List<Stream> held = [];
#pragma warning disable IDISP001 // The client disposes of it.
        SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());
#pragma warning restore IDISP001
        Func<SocketsHttpPlaintextStreamFilterContext, CancellationToken, ValueTask<Stream>> makes =
            handler.PlaintextStreamFilter.ShouldNotBeNull();
        handler.PlaintextStreamFilter = async (connection, cancellationToken) =>
        {
            Stream stream = await makes(connection, cancellationToken);
            lock (held)
            {
                held.Add(stream);
            }
            return stream;
        };
        return StorageConnection.CreateClient(new ToServer(port, handler));
    }

    /// <summary>The same with .NET's own settings, but for the proxy: this machine may have one.</summary>
    public static HttpClient UsualClient(int port) =>
        new(new ToServer(port, new SocketsHttpHandler { UseProxy = false }));
#pragma warning restore CA2000, IDISP004

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        request.RequestUri = new UriBuilder(request.RequestUri!)
        {
            Scheme = "http",
            Host = host,
            Port = port,
        }.Uri;
        StorageServer.Mark(request, port);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>For a test that looks at an answer and knows what it expects.</summary>
internal static class Answers
{
    /// <summary>What was asked for, or nothing.</summary>
    public static T? Value<T>(this StorageAnswer<T> answer) => answer.HasValue(out T? value) ? value : default;
}

/// <summary>A credential that has a token at once.</summary>
internal sealed class ReadyCredential : TokenCredential
{
    public const string Token = "made-up-token";

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        new(Token, DateTimeOffset.MaxValue);

    public override ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken
    ) => new(GetToken(requestContext, cancellationToken));
}

/// <summary>Containers whose token is there already.</summary>
internal static class SignedIn
{
    /// <summary>Has fetched a token from the credential, as a request does before its first try.</summary>
    public static async Task<StorageSignIn> WithAsync(TokenCredential credential, TimeProvider? clock = null)
    {
        StorageSignIn signIn = new(credential, new StorageMemory(), Backoff.Default, clock ?? TimeProvider.System);
        (await signIn.EnsureAsync(null, TestContext.Current.CancellationToken)).IsThere.ShouldBeTrue();
        return signIn;
    }

    public static async Task<StorageContainer> ContainerAsync(
        Uri address,
        HttpClient connection,
        TimeProvider? clock = null
    ) => new(address, await WithAsync(new ReadyCredential(), clock), connection, clock ?? TimeProvider.System);
}

/// <summary>Counts how often the silence began anew.</summary>
#pragma warning disable CA1001 // It holds nothing to free, as nobody asks for its wait handle.
internal sealed class SilenceCount : ITryReport
#pragma warning restore CA1001
{
    /// <summary>Of real time. Without the byte the test fails, and does not wait for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _began = new(0);
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void BeginAnew()
    {
        Interlocked.Increment(ref _count);
        _began.Release();
    }

    public void StandStill() => throw new InvalidOperationException("Nobody has asked the credential.");

    public void Holds(int bytes) { }

    /// <summary>Waits until it has begun anew more often than this.</summary>
    public async Task MoreThanAsync(int count)
    {
        while (Count <= count)
        {
            (await _began.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)).ShouldBeTrue(
                "No byte has come."
            );
        }
    }
}

/// <summary>A page of a listing, as storage writes it.</summary>
internal static class ListingText
{
    public static string Page(string next, params IEnumerable<string> blobs) =>
        $"""<?xml version="1.0" encoding="utf-8"?><EnumerationResults ContainerName="files"><Blobs>{string.Concat(blobs)}</Blobs><NextMarker>{next}</NextMarker></EnumerationResults>""";

    public static string Blob(string name, long length = 100, string tier = "Hot", string etag = "0x8DE1")
    {
        StringBuilder text = new();
        text.Append(CultureInfo.InvariantCulture, $"<Blob><Name>{name}</Name><Properties><Etag>{etag}</Etag>");
        text.Append(
            CultureInfo.InvariantCulture,
            $"<Content-Length>{length}</Content-Length><BlobType>BlockBlob</BlobType>"
        );
        text.Append(CultureInfo.InvariantCulture, $"<AccessTier>{tier}</AccessTier></Properties></Blob>");
        return text.ToString();
    }
}
