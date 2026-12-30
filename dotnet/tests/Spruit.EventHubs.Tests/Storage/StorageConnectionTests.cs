using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Shouldly;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;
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

    private static async Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(Uri address, HttpClient connection) =>
        await (await SignedIn.ContainerAsync(address, connection)).ListAsync(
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
        using HttpClient connection = StorageConnection.CreateClient(new StorageMemory());

        (await ListAsync(AddressOf(server), connection)).Outcome.Failure.ShouldBe(RetryFailure.NoConnection);

        server.Requests.ShouldBeEmpty();

        // The certificate alone was the reason: without the check, the same server answers.
        using HttpClient open = TrustingClient();
        (await ListAsync(AddressOf(server), open)).Answer.Value().ShouldNotBeNull();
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
        (await ListAsync(new Uri("https://account.example/files"), connection)).Answer.Value().ShouldNotBeNull();

        server.Requests.Count.ShouldBe(2);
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
        using SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());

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

        StorageAnswer<ListingPage> listing = (
            await ListAsync(new Uri("https://account.example/files"), connection)
        ).Answer;

        listing.Fault.ShouldBe(AnswerFault.NoListing);
        server.Requests.ShouldHaveSingleItem().Headers.ContainsKey("Accept-Encoding").ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, 60, true)]
    [InlineData(1, 70, false)]
    [InlineData(30, 2, true)]
    [InlineData(35, 2, false)]
    public async Task Handler_TooManyHeaders_CountAsBrokenOff(int headers, int kilobytes, bool isRead)
    {
        string value = new('a', kilobytes * 1024);
        ServerAnswer answer = ServerAnswer.Of(
            200,
            ListingText.Page(""),
            string.Concat(Enumerable.Range(0, headers).Select(i => $"x-long-{i}: {value}\r\n"))
        );
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);

        TryAnswer<StorageAnswer<ListingPage>> listing = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        listing.Outcome.ShouldBe(new TryOutcome(isRead ? null : RetryFailure.BrokenOff));
        listing.Answer.Fault.ShouldBeNull();
        (listing.Answer.Value() is not null).ShouldBe(isRead);
    }

    /// <summary>An answer in pieces can have further headers behind its body. The same limit counts for them.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(70, false)]
    public async Task Handler_TooManyHeadersBehindThePage_CountAsBrokenOff(int kilobytes, bool isRead)
    {
        string page = ListingText.Page("");
        string late = $"x-late: {new string('a', kilobytes * 1024)}\r\n";
        ServerAnswer answer = new(
            200,
            [System.Text.Encoding.UTF8.GetBytes($"{page.Length:x}\r\n{page}\r\n0\r\n{late}\r\n")],
            "Transfer-Encoding: chunked\r\n",
            GivesLength: false
        );
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);

        TryAnswer<StorageAnswer<ListingPage>> listing = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        listing.Outcome.ShouldBe(isRead ? new TryOutcome(null) : new TryOutcome(RetryFailure.BrokenOff, 200));
        listing.Answer.Fault.ShouldBeNull();
        (listing.Answer.Value() is not null).ShouldBe(isRead);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("no-such-name.invalid", false)]
    public async Task Handler_NameOfTheAccount_CountsAsFoundOnceItHasAnAddress(string host, bool isFound)
    {
        StorageMemory hub = new();
        using RefusingPort refusing = new(IPAddress.Loopback);
        using HttpClient connection = ToServer.Client(refusing.Port, hub, host);

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        hub.HasFoundName.ShouldBe(isFound);
        answer.Outcome.Failure.ShouldBe(isFound ? RetryFailure.NoConnection : RetryFailure.HostNotFound);
    }

    /// <summary>Somebody listens on one of the three only. It is reached wherever it stands, so all are tried.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ConnectAsync_AddressesThatRefuse_DoNotHideTheOneThatAnswers(int place)
    {
#pragma warning disable RS0030 // The machine has to have IPv6.
        Assert.SkipUnless(Socket.OSSupportsIPv6, "This machine has no IPv6.");
#pragma warning restore RS0030
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using RefusingPort refusing = new(IPAddress.IPv6Loopback, port);
        IPAddress[] addresses = [IPAddress.IPv6Loopback, IPAddress.IPv6Loopback, IPAddress.IPv6Loopback];
        addresses[place] = IPAddress.Loopback;

        await using Stream connection = await TcpConnection.ConnectAsync(addresses, port, Cancel);

        using TcpClient accepted = await listener
            .AcceptTcpClientAsync(Cancel)
            .AsTask()
            .WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        accepted.Connected.ShouldBeTrue();
    }

    [Fact]
    public async Task ConnectAsync_AddressOfTheSixthVersion_IsReached()
    {
#pragma warning disable RS0030 // The machine has to have IPv6.
        Assert.SkipUnless(Socket.OSSupportsIPv6, "This machine has no IPv6.");
#pragma warning restore RS0030
        using TcpListener listener = new(IPAddress.IPv6Loopback, 0);
        listener.Start();

        await using Stream connection = await TcpConnection.ConnectAsync(
            [IPAddress.IPv6Loopback],
            ((IPEndPoint)listener.LocalEndpoint).Port,
            Cancel
        );

        connection.CanWrite.ShouldBeTrue();
    }

    /// <summary>
    /// Holds a port that refuses every connection. Its socket is connected to somewhere else, so it does not listen, and nobody else can
    /// take the port. One that is only held, without a connection, gives no answer at all on macOS, and connecting takes 75 seconds to fail.
    /// </summary>
    private sealed class RefusingPort : IDisposable
    {
        private readonly TcpListener _elsewhere;
        private readonly Socket _holder;

        /// <param name="address">Whose port it is.</param>
        /// <param name="port">Which one. Zero for any.</param>
        public RefusingPort(IPAddress address, int port = 0)
        {
            _holder = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            // First, since the other one could get the same port by chance.
            _holder.Bind(new IPEndPoint(address, port));
            _elsewhere = new TcpListener(address, 0);
            _elsewhere.Start();
            _holder.Connect(_elsewhere.LocalEndpoint);
            Port = ((IPEndPoint)_holder.LocalEndPoint!).Port;
        }

        public int Port { get; }

        public void Dispose()
        {
            _holder.Dispose();
            _elsewhere.Dispose();
        }
    }

#pragma warning disable CA2000, CA5359, IDISP001 // The client disposes of its handler. Only for tests about something else than the certificate.
    private static HttpClient TrustingClient()
    {
        SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());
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

        (await ListAsync(AddressOf(server), connection)).Answer.Value().ShouldNotBeNull();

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
            (await ListAsync(address, connection)).Outcome.ShouldBe(new TryOutcome(RetryFailure.Busy, 503));
            // A second request is refused anyway. But the program's rule would still wait before it.
            StorageContainer
                .OptionsFor(new Uri("https://account.example/files"), connection, TimeProvider.System)
                .RetryPolicy.ShouldBeNull();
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
            for (int left = Now.Value.Place == place ? Now.Value.Times : 0; left > 0; left--)
            {
                try
                {
                    await ProcessNextAsync(message, pipeline);
                }
                catch (Exception exception) when (exception is Azure.RequestFailedException or IOException)
                {
                    // The connection has failed or broken, and this step sends again after that too.
                }
            }
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// No second request goes out, also after a 401 without a demand for another token: it would have the old one with it. What the first one
    /// has shown still counts.
    /// </summary>
    [Theory]
    [InlineData(HttpPipelinePosition.PerCall, 200, 1, 1, null, AnswerFault.SentAgain)]
    [InlineData(HttpPipelinePosition.PerCall, 503, 1, 1, RetryFailure.Busy, null)]
    [InlineData(HttpPipelinePosition.PerCall, null, 1, 1, RetryFailure.BrokenOff, null)]
    [InlineData(HttpPipelinePosition.PerCall, 401, 1, 1, null, AnswerFault.Refused)]
    [InlineData(HttpPipelinePosition.PerCall, 401, 2, 1, null, AnswerFault.Refused)]
    [InlineData(HttpPipelinePosition.PerRetry, 200, 1, 1, null, AnswerFault.SentAgain)]
    [InlineData(HttpPipelinePosition.PerRetry, 503, 1, 1, RetryFailure.Busy, null)]
    [InlineData(HttpPipelinePosition.PerRetry, null, 1, 1, RetryFailure.BrokenOff, null)]
    [InlineData(HttpPipelinePosition.PerRetry, 401, 1, 1, null, AnswerFault.Refused)]
    [InlineData(HttpPipelinePosition.PerRetry, 401, 2, 1, null, AnswerFault.Refused)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 200, 1, 1, null, AnswerFault.SentAgain)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 503, 1, 1, RetryFailure.Busy, null)]
    [InlineData(HttpPipelinePosition.BeforeTransport, null, 1, 1, RetryFailure.BrokenOff, null)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 401, 1, 1, null, AnswerFault.Refused)]
    [InlineData(HttpPipelinePosition.BeforeTransport, 401, 2, 1, null, AnswerFault.Refused)]
    internal async Task Request_StepOfTheProgramThatSendsAgain_IsRefused(
        HttpPipelinePosition place,
        int? status,
        int again,
        int requests,
        RetryFailure? failure,
        AnswerFault? fault
    )
    {
        int answers = 0;
        await using StorageServer server = new(_ =>
            status is { } said
                ? ServerAnswer.Of(
                    said,
                    said == 200 ? ListingText.Page("") : "",
                    $"x-ms-request-id: {new Guid(Interlocked.Increment(ref answers), 0, 0, new byte[8])}\r\n"
                )
                : null
        );
        using HttpClient connection = ToServer.Client(server.Port);
        SendsAgain.Added.ShouldBe(3);
        SendsAgain.Now.Value = (place, again);

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        (answer.Outcome.Failure, answer.Answer.Fault, answer.Answer.Value()).ShouldBe((failure, fault, null));
        server.Requests.Count.ShouldBe(requests);
        // Each answer has an id of its own. The last one that came is kept.
        AnswerHead? head = status is { } last
            ? new AnswerHead(last, null, new Guid(requests, 0, 0, new byte[8]))
            : null;
        answer.Answer.Head.ShouldBe(head);
    }

    /// <summary>The body ends too early. The program's step hides that, sends again and is refused.</summary>
    [Fact]
    public async Task Request_StepOfTheProgramThatSendsAgainAfterABrokenBody_HidesNothing()
    {
        ServerAnswer answer = new(200, [new byte[1]], "Content-Length: 10\r\n", GivesLength: false);
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        SendsAgain.Added.ShouldBe(3);
        SendsAgain.Now.Value = (HttpPipelinePosition.PerCall, 1);

        (await ListAsync(new Uri("https://account.example/files"), connection)).Outcome.ShouldBe(
            new TryOutcome(RetryFailure.BrokenOff, 200)
        );

        server.Requests.Count.ShouldBe(1);
    }

    /// <summary>A step of the program that gives the library a page of its own, whatever has come. It does nothing outside of its test.</summary>
    private sealed class GivesItsOwnPage : HttpPipelinePolicy
    {
        /// <summary>How often it sends before that. It takes no notice of a failure.</summary>
        public static readonly AsyncLocal<int> Sends = new();

        private static readonly Lazy<bool> s_isAdded = new(() =>
        {
            ClientOptions.Default.AddPolicy(new GivesItsOwnPage(), HttpPipelinePosition.PerCall);
            return true;
        });

        public static bool IsAdded => s_isAdded.Value;

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (Sends.Value == 0)
            {
                await ProcessNextAsync(message, pipeline);
                return;
            }
            for (int time = 0; time < Sends.Value; time++)
            {
                try
                {
                    await ProcessNextAsync(message, pipeline);
                }
                catch (Exception exception) when (exception is InvalidOperationException or IOException)
                {
                    // The second request was refused, or the answer has broken off.
                }
            }
            message.Response = new OwnPage();
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            throw new NotSupportedException();
    }

    /// <summary>An answer that has never been on a connection.</summary>
    private sealed class OwnPage : Azure.Response
    {
        public override int Status => 200;

        public override string ReasonPhrase => "";

#pragma warning disable IDISP008, IDISP010 // The library replaces the body and disposes of it. The base class has nothing to dispose of.
        public override Stream? ContentStream { get; set; } =
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ListingText.Page("")));

        public override string ClientRequestId { get; set; } = "";

        public override void Dispose() => ContentStream?.Dispose();
#pragma warning restore IDISP008, IDISP010

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }

    [Fact]
    public async Task Request_StepOfTheProgramThatReplacesABrokenAnswer_HidesNothing()
    {
        ServerAnswer answer = new(200, [new byte[1]], "Content-Length: 10\r\n", GivesLength: false);
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        GivesItsOwnPage.IsAdded.ShouldBeTrue();
        GivesItsOwnPage.Sends.Value = 1;

        (await ListAsync(new Uri("https://account.example/files"), connection)).Outcome.ShouldBe(
            new TryOutcome(RetryFailure.BrokenOff, 200)
        );
    }

    /// <summary>Spruit reports the failure even if a step of the program puts a good answer in its place.</summary>
    [Theory]
    [InlineData(200, 1, null, null)]
    [InlineData(503, 1, RetryFailure.Busy, null)]
    [InlineData(404, 1, null, AnswerFault.Refused)]
    [InlineData(200, 2, null, AnswerFault.SentAgain)]
    internal async Task Request_StepOfTheProgramThatGivesItsOwnPage_HidesNothing(
        int status,
        int sends,
        RetryFailure? failure,
        AnswerFault? fault
    )
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(status, status == 200 ? ListingText.Page("") : ""));
        using HttpClient connection = ToServer.Client(server.Port);
        GivesItsOwnPage.IsAdded.ShouldBeTrue();
        GivesItsOwnPage.Sends.Value = sends;

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        (answer.Outcome.Failure, answer.Answer.Fault).ShouldBe((failure, fault));
        server.Requests.Count.ShouldBe(1);
    }

    /// <summary>A step of the program that looks at a good answer, or fails after it. It does nothing outside of its test.</summary>
    private sealed class FailsAfterwards : HttpPipelinePolicy
    {
        public static readonly AsyncLocal<Func<Exception>?> With = new();

        public static readonly AsyncLocal<Action<HttpMessage>?> LooksAt = new();

        public static readonly AsyncLocal<Action?> HearsOfAFailure = new();

        private static readonly Lazy<bool> s_isAdded = new(() =>
        {
            ClientOptions.Default.AddPolicy(new FailsAfterwards(), HttpPipelinePosition.PerCall);
            return true;
        });

        public static bool IsAdded => s_isAdded.Value;

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            bool isDone = false;
            try
            {
                await ProcessNextAsync(message, pipeline);
                isDone = true;
            }
            finally
            {
                if (!isDone)
                {
                    HearsOfAFailure.Value?.Invoke();
                }
            }
            LooksAt.Value?.Invoke(message);
            if (With.Value is { } exception)
            {
                throw exception();
            }
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            throw new NotSupportedException();
    }

    /// <summary>The answer has come whole. Another try would end in the same way.</summary>
    [Fact]
    public async Task Request_StepOfTheProgramThatFailsAfterwards_IsNotTriedAgain()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        using HttpClient connection = ToServer.Client(server.Port);
        FailsAfterwards.IsAdded.ShouldBeTrue();
        FailsAfterwards.With.Value = () => new IOException("The program's own log is full.");

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            new Uri("https://account.example/files"),
            connection
        );

        answer.Outcome.Failure.ShouldBeNull();
        (answer.Answer.Value(), answer.Answer.Fault).ShouldBe((null, AnswerFault.NoListing));
    }

    /// <summary>Memory runs out when the request is about to go out.</summary>
    private sealed class NoRoomToBegin : ITryReport
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        public void BeginAnew() => throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012

        public void StandStill() { }

        public void Holds(int bytes) { }
    }

    /// <summary>A step of the program can put an exception of its own in the place of the first one. The try has kept that it was a lack of memory.</summary>
    [Fact]
    public async Task Request_LackOfMemoryBeforeItGoesOutThatAStepHides_IsStillKnown()
    {
        FailsAfterwards.IsAdded.ShouldBeTrue();
        FailsAfterwards.HearsOfAFailure.Value = static () => throw new IOException("The program's own log is full.");
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );

        TryAnswer<StorageAnswer<ListingPage>> answer = await container.ListAsync(
            "",
            null,
            null,
            new NoRoomToBegin(),
            Cancel
        );

        (answer.Outcome.LacksMemory, answer.Answer.Fault).ShouldBe((true, AnswerFault.NoMemory));
        server.Requests.ShouldBeEmpty();
    }

    /// <summary>A request for whose address memory is lacking.</summary>
    private sealed class NoRoomForTheAddress : Request
    {
        public override string ClientRequestId { get; set; } = "";

        public override RequestUriBuilder Uri
        {
#pragma warning disable CA2201, MA0012, CA1065 // It stands in for the runtime's.
            get => throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012, CA1065
            set => throw new NotSupportedException();
        }

#pragma warning disable IDISP010 // The base class has nothing to dispose of either.
        public override void Dispose() { }
#pragma warning restore IDISP010

        protected override void AddHeader(string name, string value) => throw new NotSupportedException();

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool RemoveHeader(string name) => false;

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }

    /// <summary>Memory is lacking while Spruit looks at the request, before it goes out. The try keeps that, since a step of the program can hide the exception.</summary>
    [Fact]
    public async Task ProcessAsync_LackOfMemoryBeforeTheRequestIsLetThrough_TheTryKeepsIt()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        using NoRoomForTheAddress request = new();
        using HttpMessage message = new(request, new ResponseClassifier());
        message.SetProperty("Spruit.EventHubs.StorageTry", current);
        TryPolicy policy = new(new Uri("https://account.example/files"), TimeProvider.System);

        await Should.ThrowAsync<OutOfMemoryException>(async () => await policy.ProcessAsync(message, default));

        (current.LacksMemory, current.Failure).ShouldBe((true, null));
    }

    /// <summary>Allows one try.</summary>
    private sealed class OneTry : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;
    }

    /// <summary>Asks for the four bytes of a part, which come at once.</summary>
    private static async Task<PartResult> WholePartAsync()
    {
        // Before the container: it takes the steps that are there when it is made.
        FailsAfterwards.IsAdded.ShouldBeTrue();
        await using StorageServer server = new(_ => new ServerAnswer(
            206,
            [
                [1, 2, 3, 4],
            ],
            "ETag: \"0x8D\"\r\nContent-Range: bytes 0-3/10\r\nx-ms-request-id: 1\r\nx-ms-version: 1\r\n"
        ));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );
        return await PartRequest.RunAsync(
            container,
            new FilePart(container.AddressOf("a.avro").ShouldNotBeNull(), "0x8D", FileLength: 10, From: 0, Count: 4),
            new byte[4],
            new OneTry(),
            new StorageMemory(),
            limit: null,
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );
    }

    /// <summary>
    /// The part has come whole by then. What fails behind that is no matter of the answer's headers, so it still ends the request. The library throws the
    /// last of these over a header that it cannot read.
    /// </summary>
    [Theory]
    [InlineData(typeof(OutOfMemoryException), AnswerFault.NoMemory)]
    [InlineData(typeof(InvalidOperationException), AnswerFault.Unexpected)]
    [InlineData(typeof(FormatException), AnswerFault.Unexpected)]
    internal async Task Request_StepFailsAfterAWholePart_ThePartDoesNotCount(Type exception, AnswerFault fault)
    {
        FailsAfterwards.With.Value = () =>
            Activator.CreateInstance(exception) as Exception ?? new UnreachableException();

        PartResult part = await WholePartAsync();

        bool lacksMemory = fault is AnswerFault.NoMemory;
        part.Request.End.Reason.ShouldBe(lacksMemory ? RequestEndReason.LacksMemory : RequestEndReason.Answered);
        part.Request.HasAnswer(out StorageAnswer<int> answer).ShouldBe(!lacksMemory);
        (lacksMemory ? part.Request.LastFailed : answer).Fault.ShouldBe(fault);
        part.BytesFromTheStart.ShouldBe(3);
    }

    /// <summary>The library reads an answer in the same way as such a step. The rest of the headers is left out, since any of them could make it fail.</summary>
    [Fact]
    public async Task Request_StepLooksAtAWholePart_SeesOnlyWhatSpruitHandsOn()
    {
        List<string> seen = [];
        FailsAfterwards.LooksAt.Value = message =>
        {
            Azure.Response answer = message.Response;
            seen.AddRange(answer.Headers.Select(header => header.Name).Order(StringComparer.Ordinal));
            seen.Add($"{answer.Status} {answer.ReasonPhrase}");
            seen.Add(
                string.Equals(answer.ClientRequestId, message.Request.ClientRequestId, StringComparison.Ordinal)
                    ? "same id"
                    : "other id"
            );
            answer.ClientRequestId = "mine";
            seen.Add(answer.ClientRequestId);
        };

        PartResult part = await WholePartAsync();

        seen.ShouldBe(["Content-Range", "ETag", "x-ms-request-id", "206 Said", "same id", "mine"]);
        part.BytesFromTheStart.ShouldBe(4);
    }

    /// <summary>Gives nothing, and knows whether it is closed.</summary>
    private sealed class NotesItsEnd : MemoryStream
    {
        public bool IsClosed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Gives every request this answer.</summary>
    private sealed class Gives(HttpResponseMessage answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(answer);
    }

    /// <summary>
    /// The library closes it too, but only later. The step of the program stands between Spruit's and that, so it sees who was first. If nobody closed it, each such try could
    /// leave a connection open.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Request_LengthOfThePartIsNoNumber_SpruitClosesTheBodyItself(HttpStatusCode status)
    {
        FailsAfterwards.IsAdded.ShouldBeTrue();
        await using NotesItsEnd body = new();
        using HttpResponseMessage given = new(status) { Content = new StreamContent(body) };
        given.Content.Headers.TryAddWithoutValidation("Content-Length", "ten").ShouldBeTrue();
        using Gives network = new(given);
        using HttpClient connection = new(network);
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );
        bool? wasClosed = null;
        FailsAfterwards.HearsOfAFailure.Value = () => wasClosed = body.IsClosed;

        PartResult part = await PartRequest.RunAsync(
            container,
            new FilePart(container.AddressOf("a.avro").ShouldNotBeNull(), "0x8D", FileLength: 10, From: 0, Count: 4),
            new byte[4],
            new OneTry(),
            new StorageMemory(),
            limit: null,
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );

        part.Request.End.LastFailure.ShouldBe(RetryFailure.BrokenOff);
        wasClosed.ShouldBe(true);
    }

    /// <summary>An answer that a step of the program has made up.</summary>
    private sealed class SaysWell : Azure.Response
    {
        public override int Status => 206;

        public override string ReasonPhrase => "Made up";

        public override Stream? ContentStream
        {
            get => Stream.Null;
            set { }
        }

        public override string ClientRequestId { get; set; } = "";

        // It has nothing to dispose of.
#pragma warning disable IDISP010 // The base class has nothing to dispose of either.
        public override void Dispose() { }
#pragma warning restore IDISP010

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }

    /// <summary>
    /// A step of the program puts a good answer in the place of storage's. What storage has said still counts, and what it means for a part of a file.
    /// </summary>
    [Fact]
    public async Task Request_StepHidesThatTheFileHasChanged_IsStillKnown()
    {
        FailsAfterwards.IsAdded.ShouldBeTrue();
        using HttpResponseMessage given = new(HttpStatusCode.PreconditionFailed);
        using Gives network = new(given);
        using HttpClient connection = new(network);
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );
        FailsAfterwards.LooksAt.Value = message => message.Response = new SaysWell();

        PartResult part = await PartRequest.RunAsync(
            container,
            new FilePart(container.AddressOf("a.avro").ShouldNotBeNull(), "0x8D", FileLength: 10, From: 0, Count: 4),
            new byte[4],
            new OneTry(),
            new StorageMemory(),
            limit: null,
            TimeProvider.System,
            TestContext.Current.CancellationToken
        );

        part.Request.HasAnswer(out StorageAnswer<int> answer).ShouldBeTrue();
        answer.Fault.ShouldBe(AnswerFault.Changed);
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
