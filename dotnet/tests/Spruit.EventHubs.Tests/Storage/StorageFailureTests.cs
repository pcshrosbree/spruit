using System.Net.Sockets;
using System.Xml;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What Spruit makes of everything that can go wrong with a request, and that nobody else's text comes out with it.</summary>
public sealed class StorageFailureTests
{
    private const string Secret = "secret-7f3a";
    private const string Id = "0f8fad5b-d9cb-469f-a165-70867728950e";
    private static readonly Uri s_address = new("https://account.example/files");
    private static readonly DateTimeOffset s_now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Of real time. A request that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A clock that stands still.</summary>
    private sealed class NoonClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => s_now;
    }

    /// <summary>A transport that fails as .NET's client does.</summary>
    private sealed class Fails(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromException<HttpResponseMessage>(exception);
    }

    /// <summary>A client whose requests all fail so.</summary>
#pragma warning disable CA2000, IDISP004 // The client disposes of its handler.
    private static HttpClient Failing(Exception exception) => new(new Fails(exception));
#pragma warning restore CA2000, IDISP004

    private static async Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(
        HttpClient connection,
        string? marker = null
    ) =>
        await (await SignedIn.ContainerAsync(s_address, connection, new NoonClock()))
            .ListAsync("", null, marker, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

    private static async Task<TryAnswer<StorageAnswer<ListingPage>>> ListAsync(
        ServerAnswer? answer,
        string? marker = null
    )
    {
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        return await ListAsync(connection, marker);
    }

    private static async Task<TryAnswer<StorageAnswer<EntryProperties>>> PropertiesAsync(ServerAnswer answer)
    {
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection, new NoonClock());
        TryAnswer<StorageAnswer<EntryProperties>> result = await container
            .PropertiesAsync(container.AddressOf("a/b")!, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);
        server.Requests.ShouldHaveSingleItem().Target.ShouldBe("/files/a/b");
        return result;
    }

    [Theory]
    [InlineData(408, RetryFailure.ServerError)]
    [InlineData(429, RetryFailure.Busy)]
    [InlineData(500, RetryFailure.ServerError)]
    [InlineData(502, RetryFailure.ServerError)]
    [InlineData(503, RetryFailure.Busy)]
    [InlineData(504, RetryFailure.ServerError)]
    internal async Task ListAsync_StatusThatPasses_CanBeTriedAgain(int status, RetryFailure failure)
    {
        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(ServerAnswer.Of(status));

        answer.Outcome.ShouldBe(new TryOutcome(failure, status));
        answer.Answer.ShouldBe(new StorageAnswer<ListingPage>(fault: null, new AnswerHead(status, null, null)));
    }

    [Theory]
    [InlineData(304)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(412)]
    [InlineData(501)]
    [InlineData(505)]
    [InlineData(599)]
    public async Task ListAsync_AnyOtherStatus_IsAnAnswer(int status)
    {
        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(ServerAnswer.Of(status));

        answer.Outcome.ShouldBe(new TryOutcome(null));
        answer.Answer.Fault.ShouldBe(AnswerFault.Refused);
        answer.Answer.Head!.Value.Status.ShouldBe(status);
    }

    /// <summary>The library takes no other status than 200 for a page, whatever stands in the body.</summary>
    [Theory]
    [InlineData(201)]
    [InlineData(203)]
    [InlineData(204)]
    [InlineData(206)]
    [InlineData(299)]
    public async Task ListAsync_OtherStatusOfSuccess_IsNoListing(int status)
    {
        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            ServerAnswer.Of(status, status == 204 ? "" : ListingText.Page(""))
        );

        answer.Outcome.ShouldBe(new TryOutcome(null));
        answer.Answer.Fault.ShouldBe(AnswerFault.NoListing);
    }

    /// <summary>The library would take the first list and say nothing of the second. So the refusal can only be Spruit's.</summary>
    [Fact]
    public async Task ListAsync_PageThatOnlySpruitRefuses_IsNoListing()
    {
        string page = ListingText.Page("").Replace("</Blobs>", "</Blobs><Blobs></Blobs>", StringComparison.Ordinal);

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(ServerAnswer.Of(200, page));

        answer.Outcome.ShouldBe(new TryOutcome(null));
        (answer.Answer.Value(), answer.Answer.Fault).ShouldBe((null, AnswerFault.NoListing));
    }

    [Theory]
    [InlineData("<Content-Length>-1</Content-Length>")]
    [InlineData("<Content-Length>many</Content-Length>")]
    [InlineData("<Content-Length>99999999999999999999</Content-Length>")]
    [InlineData("<Last-Modified>yesterday</Last-Modified>")]
    [InlineData("<Content-MD5>!</Content-MD5>")]
    public async Task ListAsync_ValueThatCannotBe_IsNoListing(string property)
    {
        string page = ListingText.Page("", $"<Blob><Name>a</Name><Properties>{property}</Properties></Blob>");

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(ServerAnswer.Of(200, page));

        answer.Outcome.ShouldBe(new TryOutcome(null));
        answer.Answer.Fault.ShouldBe(AnswerFault.NoListing);
    }

    /// <summary>The page is right by itself. That it leads round in a circle is a matter of the whole listing.</summary>
    [Fact]
    public async Task ListAsync_PageThatLeadsToItself_SaysWhereItLeads()
    {
        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(
            ServerAnswer.Of(200, ListingText.Page("again")),
            "again"
        );

        answer.Outcome.ShouldBe(new TryOutcome(null));
        (answer.Answer.Fault, answer.Answer.Value()?.Next).ShouldBe((null, "again"));
    }

    [Fact]
    public async Task ListAsync_ConnectionClosedWithoutAnAnswer_IsBrokenOff() =>
        (await ListAsync((ServerAnswer?)null)).ShouldBe(new(new TryOutcome(RetryFailure.BrokenOff)));

    /// <summary>With another status of success the page could not be used, so nobody looks whether it is whole.</summary>
    [Theory]
    [InlineData(200, true)]
    [InlineData(203, false)]
    public async Task ListAsync_FewerBytesThanAnnounced_AreBrokenOffIfTheyCount(int status, bool isBrokenOff)
    {
        ServerAnswer answer = new(
            status,
            [System.Text.Encoding.UTF8.GetBytes(ListingText.Page(""))],
            "Content-Length: 9999\r\nRetry-After: 5\r\n",
            GivesLength: false
        );

        // Storage was not busy, so its wait does not count here.
        TryAnswer<StorageAnswer<ListingPage>> read = await ListAsync(answer);

        read.Outcome.ShouldBe(isBrokenOff ? new TryOutcome(RetryFailure.BrokenOff, status) : new TryOutcome(null));
        read.Answer.Fault.ShouldBe(isBrokenOff ? null : AnswerFault.NoListing);
    }

    /// <summary>The page is whole, but the end of the body does not come. HTTP shows that.</summary>
    [Fact]
    public async Task ListAsync_PiecesWithoutTheLastOne_AreBrokenOff()
    {
        string page = ListingText.Page("");
        string piece = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{page.Length:x}\r\n{page}\r\n"
        );
        ServerAnswer answer = new(
            200,
            [System.Text.Encoding.UTF8.GetBytes(piece)],
            "Transfer-Encoding: chunked\r\n",
            GivesLength: false
        );

        (await ListAsync(answer)).Outcome.Failure.ShouldBe(RetryFailure.BrokenOff);
    }

    [Fact]
    public async Task ListAsync_AnswerThatIsNotHttp_IsBrokenOff() =>
        (await ListAsync(ServerAnswer.Of(200) with { Headers = "no header\r\n" })).Outcome.ShouldBe(
            new TryOutcome(RetryFailure.BrokenOff)
        );

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, SocketError.HostNotFound, RetryFailure.HostNotFound)]
    [InlineData(HttpRequestError.NameResolutionError, SocketError.TryAgain, RetryFailure.HostNotFound)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.NoData, RetryFailure.HostNotFound)]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionRefused, RetryFailure.NoConnection)]
    [InlineData(HttpRequestError.SecureConnectionError, SocketError.ConnectionReset, RetryFailure.NoConnection)]
    [InlineData(HttpRequestError.ResponseEnded, SocketError.Success, RetryFailure.BrokenOff)]
    [InlineData(HttpRequestError.HttpProtocolError, SocketError.Success, RetryFailure.BrokenOff)]
    [InlineData(HttpRequestError.InvalidResponse, SocketError.Success, RetryFailure.BrokenOff)]
    internal async Task ListAsync_FailureWithoutAnAnswer_HasSpruitsWord(
        HttpRequestError error,
        SocketError code,
        RetryFailure failure
    )
    {
        using HttpClient connection = Failing(new HttpRequestException(error, Secret, new SocketException((int)code)));

        (await ListAsync(connection)).ShouldBe(new(new TryOutcome(failure)));
    }

    /// <summary>.NET gives no kind to a connection that is reset, but it gives the reason.</summary>
    [Theory]
    [InlineData(HttpRequestError.Unknown, true, RetryFailure.BrokenOff, null)]
    [InlineData(HttpRequestError.Unknown, false, null, AnswerFault.Unexpected)]
    [InlineData(HttpRequestError.VersionNegotiationError, true, null, AnswerFault.Unexpected)]
    [InlineData(HttpRequestError.UserAuthenticationError, true, null, AnswerFault.Unexpected)]
    [InlineData(HttpRequestError.ExtendedConnectNotSupported, true, null, AnswerFault.Unexpected)]
    [InlineData(HttpRequestError.ProxyTunnelError, true, null, AnswerFault.Unexpected)]
    internal async Task ListAsync_FailureThatShowsNoBrokenConnection_IsNotTriedAgain(
        HttpRequestError error,
        bool isBroken,
        RetryFailure? failure,
        AnswerFault? fault
    )
    {
        Exception reason = isBroken ? new IOException(Secret) : new FormatException(Secret);
        using HttpClient connection = Failing(new HttpRequestException(error, Secret, reason));

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(connection);

        (answer.Outcome.Failure, answer.Answer.Fault).ShouldBe((failure, fault));
    }

    [Fact]
    public async Task ListAsync_FailureThatNoRuleForesees_IsNotTriedAgain()
    {
        using HttpClient connection = Failing(new InvalidOperationException(Secret));

        (await ListAsync(connection)).ShouldBe(
            new(new TryOutcome(null), new StorageAnswer<ListingPage>(AnswerFault.Unexpected, head: null))
        );
    }

    [Theory]
    [InlineData("retry-after-ms: 1500", 1_500)]
    [InlineData("x-ms-retry-after-ms: 1500", 1_500)]
    [InlineData("Retry-After: 7", 7_000)]
    [InlineData("Retry-After: Sat, 26 Dec 2026 12:01:00 GMT", 60_000)]
    [InlineData("retry-after-ms: 1\r\nx-ms-retry-after-ms: 2\r\nRetry-After: 3", 1)]
    [InlineData("x-ms-retry-after-ms: 2\r\nRetry-After: 3", 2)]
    [InlineData("retry-after-ms: soon\r\nRetry-After: 3", 3_000)]
    [InlineData("Retry-After: 0", null)]
    [InlineData("retry-after-ms: 0\r\nRetry-After: 7", null)]
    [InlineData("retry-after-ms: 0\r\nx-ms-retry-after-ms: 7", null)]
    [InlineData("x-ms-retry-after-ms: 0\r\nRetry-After: 7", null)]
    [InlineData("Retry-After:", null)]
    [InlineData("Retry-After: -7", null)]
    [InlineData("Retry-After: 7.5", null)]
    [InlineData("Retry-After: soon", null)]
    [InlineData("Retry-After: Sat, 26 Dec 2026 11:59:00 GMT", null)]
    [InlineData("Retry-After: Sat, 26 Dec 2026 12:00:00 GMT", null)]
    public async Task ListAsync_WaitThatStorageAsksFor_ComesWithTheFailure(string headers, int? milliseconds)
    {
        TimeSpan? expected = milliseconds is { } wait ? TimeSpan.FromMilliseconds(wait) : null;

        (await ListAsync(ServerAnswer.Of(503, headers: headers + "\r\n"))).Outcome.RequestedWait.ShouldBe(expected);
    }

    /// <summary>Multiplied without a bound, each of them would become a short wait, or none.</summary>
    [Theory]
    [InlineData("retry-after-ms: 9223372036854775807")]
    [InlineData("Retry-After: 1844674407371")]
    [InlineData("Retry-After: 99999999999999999999999999")]
    public async Task ListAsync_WaitLongerThanAnyClock_StaysLong(string header) =>
        (
            await ListAsync(ServerAnswer.Of(503, headers: header + "\r\n"))
        ).Outcome.RequestedWait!.Value.ShouldBeGreaterThan(TimeSpan.FromDays(10_000_000));

    [Theory]
    [InlineData("ContainerNotFound", ServiceError.ContainerNotFound)]
    [InlineData("AuthorizationPermissionMismatch", ServiceError.AuthorizationPermissionMismatch)]
    [InlineData("containernotfound", null)]
    [InlineData("3", null)]
    [InlineData("SomethingNew", null)]
    internal async Task ListAsync_ErrorCode_IsKeptIfSpruitKnowsIt(string code, ServiceError? known) =>
        (
            await ListAsync(ServerAnswer.Of(404, headers: $"x-ms-error-code: {code}\r\n"))
        ).Answer.Head!.Value.Error.ShouldBe(known);

    [Theory]
    [InlineData(Id, true)]
    [InlineData("0F8FAD5B-D9CB-469F-A165-70867728950E", true)]
    [InlineData("0f8fad5bd9cb469fa16570867728950e", false)]
    [InlineData("{" + Id + "}", false)]
    [InlineData("(" + Id + ")", false)]
    [InlineData("+f8fad5b-d9cb-469f-a165-70867728950e", false)]
    [InlineData("0x8fad5b-d9cb-469f-a165-70867728950e", false)]
    [InlineData(Secret, false)]
    public async Task ListAsync_IdOfTheRequest_IsKeptIfItIsOne(string id, bool isKept) =>
        (
            await ListAsync(ServerAnswer.Of(404, headers: $"x-ms-request-id: {id}\r\n"))
        ).Answer.Head!.Value.RequestId.ShouldBe(isKept ? Guid.Parse(Id) : null);

    /// <summary>
    /// The control first: the library's own exception holds these texts. It covers the id of the request and the headers that it does not
    /// know, and names those.
    /// </summary>
    [Fact]
    public async Task ListAsync_TextsOfTheServer_DoNotComeOut()
    {
        ServerAnswer answer = ServerAnswer.Of(
            404,
            $"<Error><Code>{Secret}-1</Code><Message>{Secret}-2</Message></Error>",
            $"Content-Type: application/xml\r\nx-ms-error-code: {Secret}-3\r\nx-ms-request-id: {Secret}-4\r\nx-{Secret}-5: a\r\n"
        ) with
        {
            Reason = $"{Secret}-6",
        };
        await using StorageServer server = new(_ => answer);
        using HttpClient usual = ToServer.UsualClient(server.Port);
        BlobClientOptions options = new() { Transport = new HttpClientTransport(usual) };
        BlobContainerClient client = new(s_address, new ReadyCredential(), options);
        RequestFailedException control = await Should.ThrowAsync<RequestFailedException>(async () =>
        {
            await foreach (BlobItem _ in client.GetBlobsAsync(cancellationToken: Cancel)) { }
        });
        foreach (int text in new[] { 1, 2, 4, 5, 6 })
        {
            control.ToString().ShouldContain($"{Secret}-{text}");
        }

        foreach (int status in new[] { 200, 204, 302, 404, 503 })
        {
            string text = (await ListAsync(answer with { Status = status, GivesLength = status != 204 })).ToString();
            text.ShouldContain("Status = ");
            text.ShouldNotContain(Secret);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("x-ms-resource-type: file\r\n", false)]
    [InlineData("x-ms-resource-type: directory\r\n", true)]
    [InlineData("x-ms-resource-type: Directory\r\n", true)]
    [InlineData("x-ms-resource-type: \r\n", false)]
    [InlineData("x-ms-resource-type: link\r\n", false)]
    [InlineData("x-ms-resource-type: directory\r\nx-ms-resource-type: directory\r\n", false)]
    [InlineData("x-ms-resource-type: directory\r\nx-ms-resource-type: \r\n", false)]
    [InlineData("x-ms-resource-type: directory\r\nx-ms-resource-type: file\r\n", false)]
    public async Task PropertiesAsync_Entry_SaysWhatStorageSays(string header, bool isFolder)
    {
        TryAnswer<StorageAnswer<EntryProperties>> answer = await PropertiesAsync(ServerAnswer.Of(200, headers: header));

        answer.Outcome.ShouldBe(new TryOutcome(null));
        answer.Answer.HasValue(out EntryProperties said).ShouldBeTrue();
        said.IsFolder.ShouldBe(isFolder);
        answer.Answer.Head.ShouldBe(new AnswerHead(200, null, null));
    }

    /// <summary>An address is tidied up when it is made, and would then mean another entry, or lead out of the container.</summary>
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../other/x")]
    [InlineData("a/../../other/x")]
    [InlineData("a/../b")]
    [InlineData("")]
    [InlineData("a/./b")]
    [InlineData("a/..")]
    [InlineData("./a")]
    public async Task AddressOf_NameThatNoAddressCanMean_IsRefused(string name)
    {
        using HttpClient connection = Failing(new InvalidOperationException());
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection, new NoonClock());

        container.AddressOf(name).ShouldBeNull();
    }

    /// <summary>Storage has no such name, but a server can send one.</summary>
    [Fact]
    public async Task AddressOf_VeryLongName_IsTaken()
    {
        string name = new('a', 100_000);
        using HttpClient connection = Failing(new InvalidOperationException());
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection, new NoonClock());

        container.AddressOf(name).ShouldNotBeNull().Address.AbsoluteUri.ShouldEndWith("/files/" + name);
    }

    [Theory]
    [InlineData("a/b", "a/b")]
    [InlineData("/a", "/a")]
    [InlineData("a//b/", "a//b/")]
    [InlineData("//evil.example/x", "//evil.example/x")]
    [InlineData("https://evil.example/x", "https%3A//evil.example/x")]
    [InlineData("a?b=c&d#e", "a%3Fb%3Dc%26d%23e")]
    [InlineData("a%2Fb", "a%252Fb")]
    [InlineData("%2E%2E/a", "%252E%252E/a")]
    [InlineData("..\\a", "..%5Ca")]
    [InlineData("...", "...")]
    [InlineData("a b+c\r\nd", "a%20b%2Bc%0D%0Ad")]
    [InlineData("\u00E9\uD83D\uDE00~_-", "%C3%A9%F0%9F%98%80~_-")]
    public async Task PropertiesAsync_AnyOtherName_IsAskedAboutAsItIs(string name, string target)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection, new NoonClock());

        await container
            .PropertiesAsync(container.AddressOf(name).ShouldNotBeNull(), new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        server.Requests.ShouldHaveSingleItem().Target.ShouldBe("/files/" + target);
    }

    [Theory]
    [InlineData("https://account.example/files")]
    [InlineData("https://account.example/files/")]
    public async Task AddressOf_AddressOfTheContainerWithASlashAtItsEnd_MakesNoDifference(string address)
    {
        using HttpClient connection = Failing(new InvalidOperationException());
        StorageContainer container = await SignedIn.ContainerAsync(new Uri(address), connection, new NoonClock());

        container.AddressOf("a").ShouldNotBeNull().Address.AbsoluteUri.ShouldBe("https://account.example/files/a");
    }

    /// <summary>A step of the program can catch it and go on. Then only the try knows of it.</summary>
    [Fact]
    public void Of_LackOfMemoryThatOnlyTheTryHasSeen_HasAWordOfItsOwn()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        current.Begins(new AnswerHead(200, null, null), null);
#pragma warning disable CA2201 // It stands in for the runtime's.
        current.Fails(new IOException(Secret, new OutOfMemoryException(Secret)));
#pragma warning restore CA2201

        TryAnswer<StorageAnswer<bool>> answer = StorageFailure.Of<bool>(current);

        (answer.Outcome, answer.Answer.Fault).ShouldBe((new TryOutcome(null, LacksMemory: true), AnswerFault.NoMemory));
    }

    /// <summary>
    /// A try can fail twice, such as while the body comes and again when it is closed. A step of the program can swallow what comes out, so the try alone
    /// knows. The last failure counts, but a lack of memory goes before every other, whichever came first.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Fails_Twice_KeepsTheLastOneOrTheLackOfMemory(bool isFirstLack, bool isSecondLack, bool lacks)
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        current.Begins(new AnswerHead(200, null, null), null);
        IOException first = new(Secret, LackIf(isFirstLack));
        IOException second = new(Secret, LackIf(isSecondLack));

        current.Fails(first).ShouldBeFalse();
        current.Fails(second).ShouldBeFalse();

        current.Failure.ShouldBeSameAs(isFirstLack ? first : second);
        StorageFailure.Of<bool>(current).Outcome.LacksMemory.ShouldBe(lacks);

#pragma warning disable CA2201 // It stands in for the runtime's.
        static Exception? LackIf(bool isLack) => isLack ? new OutOfMemoryException(Secret) : null;
#pragma warning restore CA2201
    }

    /// <summary>All went well by the answer, and only the try knows that memory was lacking behind it. So the answer isn't good, and no other failure is made up.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KeepsLack_BehindAGoodAnswer_CountsOnlyIfItIsOne(bool isLack)
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        current.Begins(new AnswerHead(200, null, null), null);
#pragma warning disable CA2201 // It stands in for the runtime's.
        Exception exception = isLack ? new OutOfMemoryException(Secret) : new IOException(Secret);
#pragma warning restore CA2201

        current.KeepsLack(exception).ShouldBeFalse();
        // What comes later takes nothing back.
        current.KeepsLack(new IOException(Secret)).ShouldBeFalse();

        (current.LacksMemory, current.IsGood, current.Failure).ShouldBe((isLack, !isLack, null));
    }

    /// <summary>A page over which the reader of XML fails.</summary>
    private sealed class Unreadable(byte[] page, Exception exception)
        : MemoryStream(page, 0, page.Length, writable: false, publiclyVisible: true)
    {
        public override int Read(byte[] buffer, int offset, int count) => throw exception;

        public override int Read(Span<byte> buffer) => throw exception;
    }

    /// <summary>Broken XML is no listing. But a lack of memory says nothing about the page, also if it stands inside the reader's exception.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FaultOf_TheReaderOfXmlFails_SaysWhetherMemoryWasLacking(bool isLack)
    {
#pragma warning disable CA2201 // It stands in for the runtime's.
        XmlException exception = new(Secret, isLack ? new OutOfMemoryException(Secret) : null);
#pragma warning restore CA2201
        using Unreadable page = new("<a></a>"u8.ToArray(), exception);

        ListingBody.FaultOf(page).ShouldBe(isLack ? AnswerFault.NoMemory : AnswerFault.NoListing);
    }

    /// <summary>Pages that can't be had, and which then can't be closed either.</summary>
    private sealed class NoPages(Exception moving) : IAsyncEnumerator<Page<BlobItem>>
    {
        public Page<BlobItem> Current => throw new NotSupportedException();

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromException<bool>(moving);

        public ValueTask DisposeAsync() => ValueTask.FromException(new NotSupportedException());
    }

    /// <summary>The exception of closing them comes out. The try has kept the first one if that was a lack of memory.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PageAsync_ThePagesCannotBeClosedEither_ALackOfMemoryIsKept(bool isLack)
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
#pragma warning disable CA2201 // It stands in for the runtime's.
        Exception exception = isLack ? new OutOfMemoryException(Secret) : new IOException(Secret);
#pragma warning restore CA2201
        NoPages pages = new(exception);

        await Should.ThrowAsync<NotSupportedException>(() => StorageContainer.PageAsync(pages, current));

        current.LacksMemory.ShouldBe(isLack);
    }

    /// <summary>It can stand behind another failure, and as deep as somebody likes.</summary>
    [Fact]
    public void IsLackOfMemory_SeveralExceptionsInOne_LooksAtEach()
    {
        InvalidOperationException other = new(Secret);
#pragma warning disable CA2201 // It stands in for the runtime's.
        OutOfMemoryException lack = new(Secret);
#pragma warning restore CA2201

        StorageFailure.IsLackOfMemory(new AggregateException(other, lack)).ShouldBeTrue();
        StorageFailure
            .IsLackOfMemory(new IOException(Secret, new AggregateException(other, new AggregateException(other, lack))))
            .ShouldBeTrue();
        StorageFailure.IsLackOfMemory(new AggregateException(other, other)).ShouldBeFalse();
    }

    /// <summary>A lack of memory is a failure of its own, wherever it shows.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListAsync_LackOfMemory_HasAWordOfItsOwn(bool isInside)
    {
#pragma warning disable CA2201 // It stands in for the runtime's.
        OutOfMemoryException lack = new(Secret);
#pragma warning restore CA2201
        using HttpClient connection = Failing(isInside ? new HttpRequestException(Secret, lack) : lack);

        (await ListAsync(connection)).ShouldBe(
            new(
                new TryOutcome(null, LacksMemory: true),
                new StorageAnswer<ListingPage>(AnswerFault.NoMemory, head: null)
            )
        );
    }

    /// <summary>It can also come before the request goes out, where the try does not see it.</summary>
    [Fact]
    public async Task ListAsync_LackOfMemoryBeforeTheRequest_HasTheSameWord()
    {
        using HttpClient connection = Failing(new InvalidOperationException());
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        (await container.ListAsync("", null, null, new NoRoom(), Cancel)).ShouldBe(
            new(
                new TryOutcome(null, LacksMemory: true),
                new StorageAnswer<ListingPage>(AnswerFault.NoMemory, head: null)
            )
        );
    }

    private sealed class NoRoom : ITryReport
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        public void BeginAnew() => throw new OutOfMemoryException(Secret);
#pragma warning restore CA2201, MA0012

        public void StandStill() => throw new InvalidOperationException();

        public void Holds(int bytes) { }
    }

    /// <summary>A body that fails in a way that has nothing to do with the connection.</summary>
    private sealed class FailingBody(Exception exception) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            Task.FromException(exception);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new FailingStream(exception));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FailingStream(Exception exception) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(exception);
    }

    /// <summary>A body for which memory is lacking, and which then can't be closed. Whoever closes it again has no trouble.</summary>
    private sealed class CannotBeClosed(Exception reading, Exception closing) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new Body(reading, closing));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class Body(Exception reading, Exception closing) : MemoryStream
        {
            private bool _isClosed;

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default
            ) => ValueTask.FromException<int>(reading);

            public override ValueTask DisposeAsync()
            {
                bool isFirst = !_isClosed;
                _isClosed = true;
                return isFirst ? ValueTask.FromException(closing) : base.DisposeAsync();
            }
        }
    }

    /// <summary>What .NET throws when it closes the body comes out in the place of the first exception. A lack of memory counts all the same, whichever of the two it was.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListAsync_LackOfMemoryAndABodyThatCannotBeClosed_IsTheLackOfMemory(bool isLackFirst)
    {
#pragma warning disable CA2201 // It stands in for the runtime's.
        OutOfMemoryException lack = new(Secret);
#pragma warning restore CA2201
        IOException other = new(Secret);
        using CannotBeClosed body = new(isLackFirst ? lack : other, isLackFirst ? other : lack);
        using Answers network = new(body);
        using HttpClient connection = new(network);

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(connection);

        (answer.Outcome.LacksMemory, answer.Answer.Fault).ShouldBe((true, AnswerFault.NoMemory));
    }

    private sealed class Answers(HttpContent body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = body });
    }

    public static TheoryData<Exception, int?> FailuresOfABody =>
        new()
        {
            { new IOException(Secret), null },
#pragma warning disable CA2201 // It stands in for the runtime's.
            { new OutOfMemoryException(Secret), (int)AnswerFault.NoMemory },
#pragma warning restore CA2201
            { new ObjectDisposedException(Secret), (int)AnswerFault.Unexpected },
            { new InvalidOperationException(Secret), (int)AnswerFault.Unexpected },
        };

    /// <summary>The page is not to blame, so none of them says that there is no listing.</summary>
    [Theory]
    [MemberData(nameof(FailuresOfABody))]
    public async Task ListAsync_FailureWhileTheBytesCome_IsNotTheFaultOfThePage(Exception exception, int? fault)
    {
#pragma warning disable CA2000, IDISP001, IDISP004 // The client disposes of its handler, and the answer of its body.
        using HttpClient connection = new(new Answers(new FailingBody(exception)));
#pragma warning restore CA2000, IDISP001, IDISP004

        TryAnswer<StorageAnswer<ListingPage>> answer = await ListAsync(connection);

        answer.Answer.Fault.ShouldBe((AnswerFault?)fault);
        answer.Outcome.Failure.ShouldBe(fault is null ? RetryFailure.BrokenOff : null);
    }

    [Fact]
    public async Task PropertiesAsync_EntryThatIsGone_IsAnAnswer() =>
        (await PropertiesAsync(ServerAnswer.Of(404, headers: "x-ms-error-code: BlobNotFound\r\n"))).ShouldBe(
            new(
                new TryOutcome(null),
                new StorageAnswer<EntryProperties>(
                    AnswerFault.Gone,
                    new AnswerHead(404, ServiceError.BlobNotFound, null)
                )
            )
        );

    /// <summary>
    /// Only a 200 answers the question, whatever the headers of another success say. The library refuses the others by itself. So this holds
    /// that a new version of it changes nothing.
    /// </summary>
    [Theory]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(203)]
    [InlineData(204)]
    [InlineData(206)]
    public async Task PropertiesAsync_AnotherSuccessThan200_IsNoAnswerAndIsNotTriedAgain(int status) =>
        (await PropertiesAsync(ServerAnswer.Of(status, headers: "x-ms-resource-type: directory\r\n"))).ShouldBe(
            new(
                new TryOutcome(null),
                new StorageAnswer<EntryProperties>(AnswerFault.NotWhatWasAsked, new AnswerHead(status, null, null))
            )
        );

    [Fact]
    public async Task PropertiesAsync_BusyStorage_CanBeTriedAgain() =>
        (await PropertiesAsync(ServerAnswer.Of(503))).Outcome.ShouldBe(new TryOutcome(RetryFailure.Busy, 503));

    /// <summary>Grants no wait, and notes what it hears.</summary>
    private sealed class Notes : IRetryStrategy
    {
        public List<RetryContext> Asked { get; } = [];

        public List<TryResult> Results { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Asked.Add(next);
            return TimeSpan.Zero;
        }

        public void Ended(RetryContext what, TryResult result) => Results.Add(result);
    }

    private static async Task<(RequestEnd End, StorageAnswer<ListingPage> Answer)> RunAsync(
        Notes strategy,
        params ServerAnswer?[] answers
    )
    {
        int next = -1;
        await using StorageServer server = new(_ => answers[Interlocked.Increment(ref next)]);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
        RequestRun<StorageAnswer<ListingPage>> run = new(
            RequestKind.ListFiles,
            container.PageWork("", null, null),
            strategy,
            new StorageMemory(),
            limit: null,
            TimeProvider.System,
            Cancel
        );
        await run.RunAsync().WaitAsync(s_longEnough, Cancel);
        server.Requests.Count.ShouldBe(answers.Length);
        RequestResult<StorageAnswer<ListingPage>> result = run.Take();
        return (result.End, result.HasAnswer(out StorageAnswer<ListingPage> answer) ? answer : result.LastFailed);
    }

    [Fact]
    public async Task RunAsync_FailuresThatPass_AreTriedAgainUntilThePageIsThere()
    {
        Notes strategy = new();

        (RequestEnd end, StorageAnswer<ListingPage> answer) = await RunAsync(
            strategy,
            ServerAnswer.Of(503, headers: "Retry-After: 1000\r\n"),
            null,
            ServerAnswer.Of(500),
            ServerAnswer.Of(200, ListingText.Page("", ListingText.Blob("a")))
        );

        (end.Reason, end.Tries, end.LastFailure).ShouldBe((RequestEndReason.Answered, 4, RetryFailure.ServerError));
        answer.Value()!.Blobs.ShouldHaveSingleItem().Name.ShouldBe("a");
        strategy
            .Asked.Select(asked => (asked.LastFailure, asked.HttpStatus, asked.RequestedWait is not null))
            .ShouldBe([
                (null, null, false),
                (RetryFailure.Busy, 503, true),
                (RetryFailure.BrokenOff, null, false),
                (RetryFailure.ServerError, 500, false),
            ]);
    }

    [Fact]
    public async Task RunAsync_AnswerThatIsNoListing_EndsAtOnceAsAnswered()
    {
        Notes strategy = new();

        (RequestEnd end, StorageAnswer<ListingPage> answer) = await RunAsync(strategy, ServerAnswer.Of(200, "Sign in"));

        (end.Reason, end.Tries).ShouldBe((RequestEndReason.Answered, 1));
        answer.Fault.ShouldBe(AnswerFault.NoListing);
        strategy.Results.ShouldBe([TryResult.Answered]);
    }
}
