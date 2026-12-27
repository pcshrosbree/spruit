using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>These tests change the default proxy of the process, and listen to all of it. So no other test runs beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public static class WholeProcessTests
{
    public const string Name = "Tests that concern the whole process";
}

/// <summary>Where requests to storage go, and what is told of them.</summary>
[Collection(WholeProcessTests.Name)]
public sealed class StorageConnectionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Uri AddressOf(StorageServer server) =>
        new(string.Create(CultureInfo.InvariantCulture, $"https://localhost:{server.Port}/files"));

    private static Task<ListingAnswer> ListAsync(Uri address, HttpClient connection) =>
        new StorageContainer(address, new ReadyCredential(), connection).ListAsync(
            "",
            null,
            null,
            new SilenceCount(),
            Cancel
        );

    /// <summary>.NET takes the proxy of the environment as the default one of the process.</summary>
    [Fact]
    public async Task Handler_ProxyOfTheProcess_IsNotUsed()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        await using StorageServer proxy = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        IWebProxy before = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy("127.0.0.1", proxy.Port);
        try
        {
            using HttpClient connection = ToServer.Client(server.Port);
            await ListAsync(new Uri("https://account.example/files"), connection);
        }
        finally
        {
            HttpClient.DefaultProxy = before;
        }

        server.Requests.Count.ShouldBe(1);
        proxy.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Handler_CertificateThatTheMachineDoesNotTrust_GetsNoRequest()
    {
        using X509Certificate2 certificate = OwnCertificate();
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")), certificate);
        using HttpClient connection = StorageConnection.CreateClient();

        await Should.ThrowAsync<Azure.RequestFailedException>(() => ListAsync(AddressOf(server), connection));

        server.Requests.ShouldBeEmpty();

        // The certificate alone was the reason: without the check, the same server answers.
        using HttpClient open = TrustingClient();
        await ListAsync(AddressOf(server), open);
        server.Requests.Count.ShouldBe(1);
    }

    /// <summary>First the library with its own settings, so that it is clear that the listeners hear it.</summary>
    [Fact]
    public async Task Request_LogsAndTracesOfTheLibrary_AreOff()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        using Listeners heard = new();
        using HttpClient usual = ToServer.UsualClient(server.Port);
        BlobClientOptions options = new() { Transport = new HttpClientTransport(usual) };
        options.Diagnostics.IsLoggingEnabled = true;
        options.Diagnostics.IsDistributedTracingEnabled = true;
        BlobContainerClient client = new(new Uri("https://account.example/files"), new ReadyCredential(), options);
        await foreach (BlobItem _ in client.GetBlobsAsync(cancellationToken: Cancel)) { }
        server.Requests.Count.ShouldBe(1);
        heard.Events.ShouldNotBeEmpty();
        heard.Spans.ShouldContain(name => name.StartsWith("Azure.", StringComparison.Ordinal));
        heard.Spans.ShouldContain(name => name.StartsWith("System.Net.Http", StringComparison.Ordinal));
        heard.Clear();

        using HttpClient connection = ToServer.Client(server.Port);
        await ListAsync(new Uri("https://account.example/files"), connection);

        heard.Events.ShouldBeEmpty();
        heard.Spans.ShouldBeEmpty();
    }

    /// <summary>The library sends it with its traces switched off too. So does .NET's own client, unless it is told not to.</summary>
    [Theory]
    [InlineData(ActivityIdFormat.W3C)]
    [InlineData(ActivityIdFormat.Hierarchical)]
    public async Task Request_SpanOfTheProgram_DoesNotGoToStorage(ActivityIdFormat format)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        using HttpClient connection = ToServer.Client(server.Port);
        using Activity program = new("program") { TraceStateString = "a=b" };
        program.SetIdFormat(format).Start();

        await ListAsync(new Uri("https://account.example/files"), connection);

        IReadOnlyDictionary<string, string> headers = server.Requests.ShouldHaveSingleItem().Headers;
        string id = format is ActivityIdFormat.W3C ? program.TraceId.ToHexString() : program.RootId!;
        headers.Values.ShouldNotContain(value => value.Contains(id, StringComparison.Ordinal));
        foreach (string name in new[] { "traceparent", "tracestate", "Request-Id" })
        {
            headers.ContainsKey(name).ShouldBeFalse(name);
        }
    }

    /// <summary>.NET would read the rest of an answer in the background after the request is over.</summary>
    [Fact]
    public void Handler_AnswerThatNobodyReadsAndProxy_AreLeftAlone()
    {
        using SocketsHttpHandler handler = StorageConnection.CreateHandler();

        (handler.MaxResponseDrainSize, handler.ResponseDrainTimeout).ShouldBe((0, TimeSpan.Zero));
        handler.UseProxy.ShouldBeFalse();
    }

    [Fact]
    public async Task Handler_CookieOfStorage_IsNotSentBack()
    {
        ServerAnswer answer = ServerAnswer.Of(200, ListingText.Page(""), "Set-Cookie: a=b\r\n");
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        Uri address = new("https://account.example/files");

        await ListAsync(address, connection);
        await ListAsync(address, connection);

        server.Requests.Count.ShouldBe(2);
        server.Requests[^1].Headers.ContainsKey("Cookie").ShouldBeFalse();
    }

    /// <summary>A small packed answer could unpack to any size, behind the place where Spruit counts.</summary>
    [Fact]
    public async Task Handler_PackedAnswer_IsNeitherAskedForNorUnpacked()
    {
        using MemoryStream packed = new();
        await using (GZipStream zip = new(packed, CompressionMode.Compress, leaveOpen: true))
        {
            await zip.WriteAsync(System.Text.Encoding.UTF8.GetBytes(ListingText.Page("")), Cancel);
        }
        ServerAnswer answer = new(200, [packed.ToArray()], "Content-Encoding: gzip\r\n");
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);

        ListingAnswer listing = await ListAsync(new Uri("https://account.example/files"), connection);

        listing.Fault.ShouldBe(AnswerFault.NoListing);
        server.Requests.ShouldHaveSingleItem().Headers.ContainsKey("Accept-Encoding").ShouldBeFalse();
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(70, false)]
    public async Task Handler_LongHeaders_EndTheRequest(int kilobytes, bool isRead)
    {
        ServerAnswer answer = ServerAnswer.Of(
            200,
            ListingText.Page(""),
            $"x-long: {new string('a', kilobytes * 1024)}\r\n"
        );
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);

        async Task<ListingAnswer> TryAsync() => await ListAsync(new Uri("https://account.example/files"), connection);

        if (isRead)
        {
            (await TryAsync()).Fault.ShouldBeNull();
        }
        else
        {
            await Should.ThrowAsync<Azure.RequestFailedException>(TryAsync);
        }
    }

#pragma warning disable CA2000, CA5359, IDISP001 // The client disposes of its handler. Only for tests about something else than the certificate.
    private static HttpClient TrustingClient()
    {
        SocketsHttpHandler handler = StorageConnection.CreateHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return StorageConnection.CreateClient(handler);
    }
#pragma warning restore CA2000, CA5359, IDISP001

    /// <summary>The server would rather speak HTTP/2. A connection carries one request at a time, and Spruit rests on that.</summary>
    [Fact]
    public async Task Handler_ServerThatOffersALaterVersion_IsAskedOverHttp11()
    {
        using X509Certificate2 certificate = OwnCertificate();
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")), certificate);
        using HttpClient connection = TrustingClient();

        (await ListAsync(AddressOf(server), connection)).Page.ShouldNotBeNull();

        // The same handler, for a request that wants the later version: it gets no connection.
        using HttpRequestMessage later = new(HttpMethod.Get, AddressOf(server))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
        };
        HttpRequestException refusal = await Should.ThrowAsync<HttpRequestException>(async () =>
        {
            using HttpResponseMessage _ = await connection.SendAsync(later, Cancel);
        });
        refusal.InnerException.ShouldBeOfType<IOException>().Message.ShouldContain("HTTP/1.1");
        server.Requests.Count.ShouldBe(1);
    }

    /// <summary>First a client of the library as the program would make it, so that it is clear that the setting works.</summary>
    [Fact]
    public async Task Request_RetriesThatAProgramHasSetForAllClients_AreOff()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(503));
        Uri address = new("https://account.example/files");
        ClientOptions.Default.RetryPolicy = new RetryPolicy(2, DelayStrategy.CreateFixedDelayStrategy(TimeSpan.Zero));
        try
        {
            using HttpClient usual = ToServer.UsualClient(server.Port);
            BlobClientOptions options = new() { Transport = new HttpClientTransport(usual) };
            BlobContainerClient client = new(address, new ReadyCredential(), options);
            await Should.ThrowAsync<Azure.RequestFailedException>(() =>
                client.GetPropertiesAsync(cancellationToken: Cancel)
            );
            server.Requests.Count.ShouldBe(3);

            using HttpClient connection = ToServer.Client(server.Port);
            Azure.RequestFailedException failure = await Should.ThrowAsync<Azure.RequestFailedException>(() =>
                ListAsync(address, connection)
            );
            failure.Status.ShouldBe(503);
        }
        finally
        {
            ClientOptions.Default.RetryPolicy = null;
        }

        server.Requests.Count.ShouldBe(4);
    }

    /// <summary>
    /// Steps that a program has added for all clients stay in the process. There is one in each place where the library takes them, and
    /// each does nothing outside of its test.
    /// </summary>
    private sealed class SendsAgain(HttpPipelinePosition place) : HttpPipelinePolicy
    {
        /// <summary>Which of them sends again, and how often.</summary>
        public static readonly AsyncLocal<(HttpPipelinePosition Place, int Times)> Now = new();

        private static readonly Lazy<int> s_added = new(() =>
        {
            HttpPipelinePosition[] places = Enum.GetValues<HttpPipelinePosition>();
            foreach (HttpPipelinePosition place in places)
            {
                ClientOptions.Default.AddPolicy(new SendsAgain(place), place);
            }
            return places.Length;
        });

        public static int Added => s_added.Value;

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await ProcessNextAsync(message, pipeline);
            for (int time = 0; Now.Value.Place == place && time < Now.Value.Times; time++)
            {
                await ProcessNextAsync(message, pipeline);
            }
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            throw new NotSupportedException();
    }

    /// <summary>After a demand to sign in, the library itself sends a second time.</summary>
    [Theory]
    [InlineData(HttpPipelinePosition.PerCall, 200, 1, 1)]
    [InlineData(HttpPipelinePosition.PerCall, 503, 1, 1)]
    [InlineData(HttpPipelinePosition.PerCall, 401, 1, 2)]
    [InlineData(HttpPipelinePosition.PerCall, 401, 2, 2)]
    [InlineData(HttpPipelinePosition.PerRetry, 200, 1, 1)]
    [InlineData(HttpPipelinePosition.PerRetry, 503, 1, 1)]
    [InlineData(HttpPipelinePosition.PerRetry, 401, 1, 2)]
    [InlineData(HttpPipelinePosition.PerRetry, 401, 2, 2)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 200, 1, 1)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 503, 1, 1)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 401, 1, 2)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 401, 2, 2)]
    public async Task Request_StepOfTheProgramThatSendsAgain_IsRefused(
        HttpPipelinePosition place,
        int status,
        int again,
        int requests
    )
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(status, status == 200 ? ListingText.Page("") : ""));
        using HttpClient connection = ToServer.Client(server.Port);
        SendsAgain.Added.ShouldBe(3);
        SendsAgain.Now.Value = (place, again);

        async Task<ListingAnswer> TryAsync() => await ListAsync(new Uri("https://account.example/files"), connection);

        if (requests > again)
        {
            (await Should.ThrowAsync<Azure.RequestFailedException>(TryAsync)).Status.ShouldBe(status);
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(TryAsync);
        }
        server.Requests.Count.ShouldBe(requests);
    }

    private static X509Certificate2 OwnCertificate()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 made = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        // Windows needs the key in a form that only a round trip gives.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    /// <summary>Hears the library's log, and all spans of the library and of .NET's HTTP client.</summary>
    private sealed class Listeners
        : EventListener,
            IObserver<DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>
    {
        private readonly ActivityListener _activities;
        private readonly IDisposable _all;
        private readonly ConcurrentBag<IDisposable> _sources = [];

        public Listeners()
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source =>
                    source.Name.StartsWith("Azure.", StringComparison.Ordinal)
                    || source.Name.StartsWith("System.Net.Http", StringComparison.Ordinal),
                Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => Spans.Enqueue(activity.Source.Name + activity.OperationName),
            };
            ActivitySource.AddActivityListener(_activities);
            _all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        // The base class can call OnEventWritten before this class's constructor has run.
        public ConcurrentQueue<string> Events { get; } = new();

        public ConcurrentQueue<string> Spans { get; } = new();

        public void Clear()
        {
            Events.Clear();
            Spans.Clear();
        }

        public override void Dispose()
        {
            _all.Dispose();
            _activities.Dispose();
            foreach (IDisposable source in _sources)
            {
                source.Dispose();
            }
            base.Dispose();
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name.StartsWith("Azure.", StringComparison.Ordinal))
            {
                _sources.Add(value.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> value) => Spans.Enqueue(value.Key);

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name.StartsWith("Azure-", StringComparison.Ordinal))
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
            Events?.Enqueue(eventData.EventName ?? "");
    }
}
