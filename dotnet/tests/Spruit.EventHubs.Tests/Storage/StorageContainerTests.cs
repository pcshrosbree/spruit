using Azure.Storage;
using Azure.Storage.Blobs;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>One page of a listing, against a server of our own. It shows what goes out and what is made of an answer, not what Azure does.</summary>
public sealed class StorageContainerTests
{
    private const string Prefix = "ns/hub/0/";
    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. A request that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<ListingPage?> ListAsync(
        StorageServer server,
        string? from = null,
        string? marker = null,
        SilenceCount? silence = null
    )
    {
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        TryAnswer<StorageAnswer<ListingPage>> answer = await container.ListAsync(
            Prefix,
            from,
            marker,
            silence ?? new SilenceCount(),
            Cancel
        );
        answer.Outcome.Failure.ShouldBeNull();
        answer.Answer.Fault.ShouldBeNull();
        return answer.Answer.Value();
    }

    private static async Task<TryAnswer<StorageAnswer<ListingPage>>> AskAsync(StorageServer server)
    {
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        return await container.ListAsync(Prefix, null, null, new SilenceCount(), Cancel);
    }

    /// <summary>An answer that ends the request without a page.</summary>
    private static TryAnswer<StorageAnswer<ListingPage>> Over(int status, AnswerFault fault) =>
        new(new TryOutcome(null), new StorageAnswer<ListingPage>(fault, new AnswerHead(status, null, null)));

    [Fact]
    public async Task ListAsync_FirstPage_AsksFromTheGivenNameOn()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));

        await ListAsync(server, from: "ns/hub/0/2026/12/24");

        ServerRequest request = server.Requests.ShouldHaveSingleItem();
        request.Target.ShouldStartWith("/files?");
        request.Query("comp").ShouldBe("list");
        request.Query("prefix").ShouldBe(Prefix);
        request.Query("startFrom").ShouldBe("ns/hub/0/2026/12/24");
        request.Query("maxresults").ShouldBe("1000");
        request.Query("marker").ShouldBeNull();
        request.Headers["Accept"].ShouldBe("application/xml");
        request.Headers["Authorization"].ShouldBe($"Bearer {ReadyCredential.Token}");
    }

    /// <summary>The library's own choice is XML today, so an answer could not show the difference.</summary>
    [Fact]
    public void ListingOptions_FormOfThePage_IsXmlByName() =>
        StorageContainer.ListingOptions(Prefix, from: null).ResponseFormat.ShouldBe(StorageResponseFormat.Xml);

    [Fact]
    public async Task ListAsync_LaterPage_SendsTheMarkerOfThePageBefore()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));

        await ListAsync(server, marker: "2!80!x+/=");

        server.Requests.ShouldHaveSingleItem().Query("marker").ShouldBe("2!80!x+/=");
    }

    [Fact]
    public async Task ListAsync_Entries_ComeAsStorageGivesThem()
    {
        string text = ListingText.Page(
            "",
            ListingText.Blob("b", length: 7, etag: "0x1"),
            ListingText.Blob("a", length: 5_000_000_000, tier: "Archive", etag: "0x2"),
            ListingText.Blob("folder", length: 0),
            "<Blob><Name>bare</Name><Properties /></Blob>",
            "<Blob><Name Encoded=\"true\">a%EF%BF%BFb</Name><Properties><Etag>\"0x3\"</Etag></Properties></Blob>",
            ListingText.Blob("open", etag: "\"0x4"),
            ListingText.Blob("twice", etag: "\"\"0x5\"\""),
            ListingText.Blob("quote", etag: "\"")
        );
        await using StorageServer server = new(_ => ServerAnswer.Of(200, text));

        ListingPage? page = await ListAsync(server);

        page.ShouldNotBeNull();
        page.Blobs.ShouldBe([
            new ListedBlob("b", 7, "0x1", IsArchived: false),
            new ListedBlob("a", 5_000_000_000, "0x2", IsArchived: true),
            new ListedBlob("folder", 0, "0x8DE1", IsArchived: false),
            new ListedBlob("bare", null, null, IsArchived: false),
            new ListedBlob("a\uFFFFb", null, "0x3", IsArchived: false),
            new ListedBlob("open", 100, null, IsArchived: false),
            new ListedBlob("twice", 100, null, IsArchived: false),
            new ListedBlob("quote", 100, null, IsArchived: false),
        ]);
        page.Next.ShouldBeNull();
    }

    [Fact]
    public async Task ListAsync_FurtherPageThere_SaysWhereAndAsksForNoMore()
    {
        await using StorageServer server = new(_ =>
            ServerAnswer.Of(200, ListingText.Page("more", ListingText.Blob("a")))
        );

        ListingPage? page = await ListAsync(server);

        page.ShouldNotBeNull().Next.ShouldBe("more");
        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ListAsync_AnswerThatIsNoListing_IsRefusedWithoutAnException()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, "Sign in to go on"));

        (await AskAsync(server)).ShouldBe(Over(200, AnswerFault.NoListing));
    }

    /// <summary>The end never comes. So the refusal can only come out if Spruit stops at the bound.</summary>
    [Fact]
    public async Task ListAsync_AnswerWithoutAnEnd_IsRefusedAtTheBound()
    {
        using SemaphoreSlim pieces = new(1);
        ServerAnswer answer = new(
            200,
            [new byte[ListingBody.MostBytes + 1], new byte[1]],
            GivesLength: false,
            Before: async () => await pieces.WaitAsync(Cancel)
        );
        await using StorageServer server = new(_ => answer);

        (await AskAsync(server).WaitAsync(s_longEnough, Cancel)).ShouldBe(Over(200, AnswerFault.TooLarge));
    }

    [Fact]
    public async Task ListAsync_GivenUpInTheMiddle_EndsAtOnce()
    {
        using SemaphoreSlim never = new(0);
        ServerAnswer answer = new(200, [new byte[1]], Before: async () => await never.WaitAsync(Cancel));
        await using StorageServer server = new(_ => answer);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        using CancellationTokenSource stop = new();
        SilenceCount silence = new();

        Task<TryAnswer<StorageAnswer<ListingPage>>> listing = container.ListAsync(
            Prefix,
            null,
            null,
            silence,
            stop.Token
        );
        // The request goes out, and the headers come.
        await silence.MoreThanAsync(1);
        await stop.CancelAsync();

        // Nobody waits for it any more, so it does not matter what it says. But it must neither hang nor throw.
        (await listing.WaitAsync(s_longEnough, Cancel)).Answer.Value().ShouldBeNull();
    }

    [Fact]
    public async Task ListAsync_EntryWithAnEmptyName_IsNoListing()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("", ListingText.Blob(""))));

        (await AskAsync(server)).ShouldBe(Over(200, AnswerFault.NoListing));
    }

    /// <summary>The body never comes. So the failure can only come out if nobody waits for that.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListAsync_BodyOfAFailure_IsNotWaitedFor(bool givesLength)
    {
        using SemaphoreSlim never = new(0);
        Func<Task> before = async () => await never.WaitAsync(Cancel);
        ServerAnswer answer = new(503, [new byte[10]], GivesLength: givesLength, Before: before);
        await using StorageServer server = new(_ => answer);

        (await AskAsync(server).WaitAsync(s_longEnough, Cancel)).Outcome.ShouldBe(
            new TryOutcome(RetryFailure.Busy, 503)
        );
    }

    [Fact]
    public async Task ListAsync_AnswerInPieces_EachPieceBreaksTheSilence()
    {
        byte[] text = System.Text.Encoding.UTF8.GetBytes(ListingText.Page(""));
        using SemaphoreSlim next = new(0);
        ServerAnswer answer = new(
            200,
            [text[..10], text[10..]],
            Before: async () => await next.WaitAsync(Cancel),
            SplitsHeaders: true
        );
        await using StorageServer server = new(_ => answer);
        SilenceCount silence = new();

        Task<ListingPage?> listing = ListAsync(server, silence: silence);

        // The request goes out, and the first half of the headers comes.
        await silence.MoreThanAsync(1);
        for (int piece = 0; piece < 3; piece++)
        {
            int before = silence.Count;
            next.Release();
            await silence.MoreThanAsync(before);
        }
        (await listing).ShouldNotBeNull();
    }

    [Fact]
    public async Task ListAsync_TwoAtATime_BothGetTheirPage()
    {
        using SemaphoreSlim bothAreHere = new(0);
        int requests = 0;
        ServerAnswer Answer(ServerRequest request)
        {
            if (Interlocked.Increment(ref requests) == 2)
            {
                bothAreHere.Release(2);
            }
            ServerAnswer answer = ServerAnswer.Of(200, ListingText.Page(request.Query("marker") + "-next"));
            return answer with { Before = async () => await bothAreHere.WaitAsync(Cancel) };
        }
        await using StorageServer server = new(Answer);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        TryAnswer<StorageAnswer<ListingPage>>[] answers = await Task.WhenAll(
                container.ListAsync(Prefix, null, "a", new SilenceCount(), Cancel),
                container.ListAsync(Prefix, null, "b", new SilenceCount(), Cancel)
            )
            .WaitAsync(s_longEnough, Cancel);

        answers.Select(answer => answer.Answer.Value()?.Next).ShouldBe(["a-next", "b-next"]);
    }

    /// <summary>First .NET's client as it is, so that it is clear that it would send the second request again by itself.</summary>
    [Fact]
    public async Task ListAsync_KeptConnectionThatBreaks_IsNotTriedAgain()
    {
        await using StorageServer usualServer = AnswersOnce();
        using HttpClient usual = ToServer.UsualClient(usualServer.Port);
        await usual.GetStringAsync(s_address, Cancel);
        await Should.ThrowAsync<HttpRequestException>(() => usual.GetStringAsync(s_address, Cancel));
        usualServer.Requests.Take(3).Select(request => request.Connection).ShouldBe([1, 1, 2]);

        await using StorageServer server = AnswersOnce();
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        await container.ListAsync(Prefix, null, null, new SilenceCount(), Cancel);
        (await container.ListAsync(Prefix, null, null, new SilenceCount(), Cancel)).Outcome.ShouldBe(
            new TryOutcome(RetryFailure.BrokenOff)
        );
        server.Requests.Select(request => request.Connection).ShouldBe([1, 1]);
    }

    /// <summary>After its first answer it takes each request and closes the connection.</summary>
    private static StorageServer AnswersOnce()
    {
        ServerAnswer first = ServerAnswer.Of(200, ListingText.Page("")) with { KeepsOpen = true };
        int requests = 0;
        return new StorageServer(_ => Interlocked.Increment(ref requests) == 1 ? first : null);
    }

    [Fact]
    public async Task ListAsync_BusyStorage_IsAskedOnce()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(503));

        (await AskAsync(server)).Outcome.ShouldBe(new TryOutcome(RetryFailure.Busy, 503));
        server.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ListAsync_Redirect_IsNotFollowed(int status)
    {
        await using StorageServer other = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        string location = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"Location: http://127.0.0.1:{other.Port}/files\r\n"
        );
        await using StorageServer server = new(_ => ServerAnswer.Of(status, headers: location));

        (await AskAsync(server)).ShouldBe(Over(status, AnswerFault.Refused));
        server.Requests.Count.ShouldBe(1);
        other.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void OptionsFor_TimeLimitAndRetriesOfTheLibrary_AreOff()
    {
        using HttpClient connection = StorageConnection.CreateClient(new StorageMemory());

        BlobClientOptions options = StorageContainer.OptionsFor(s_address, connection, TimeProvider.System);

        options.Retry.NetworkTimeout.ShouldBe(Timeout.InfiniteTimeSpan);
        options.Retry.MaxRetries.ShouldBe(0);
        connection.Timeout.ShouldBe(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task Policy_RequestOutsideOfATry_DoesNotGoOut()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200));
        using HttpClient connection = ToServer.Client(server.Port);
        BlobContainerClient client = new(
            s_address,
            new ReadyCredential(),
            StorageContainer.OptionsFor(s_address, connection, TimeProvider.System)
        );

        await Should.ThrowAsync<InvalidOperationException>(() => client.GetPropertiesAsync(cancellationToken: Cancel));

        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Policy_CallThatBlocksAThread_DoesNotGoOut()
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200));
        using HttpClient connection = ToServer.Client(server.Port);
        BlobContainerClient client = new(
            s_address,
            new ReadyCredential(),
            StorageContainer.OptionsFor(s_address, connection, TimeProvider.System)
        );

        Should.Throw<NotSupportedException>(() => client.GetProperties(cancellationToken: Cancel));

        server.Requests.ShouldBeEmpty();
    }
}
