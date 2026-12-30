using System.Collections.Concurrent;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>The files of a partition, listed page after page from a server of our own.</summary>
public sealed class WholeListingTests
{
    private const string Beginning = "contoso/orders/0/";
    private const string Hour = Beginning + "2026/12/17/22/21/";

    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Allows so many tries for each page, without a wait, and notes how each one ended.</summary>
    private sealed class Tries(int most = 1) : IRetryStrategy
    {
        public Exception? Throws { get; init; }

        public Action? OnEnded { get; init; }

        public ConcurrentQueue<TryResult> Results { get; } = [];

        public ConcurrentQueue<RequestKind> Kinds { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next) =>
            Throws is { } mistake ? throw mistake
            : next.FailedTries < most ? TimeSpan.Zero
            : null;

        public void Ended(RetryContext what, TryResult result)
        {
            Results.Enqueue(result);
            Kinds.Enqueue(what.Kind);
            OnEnded?.Invoke();
        }
    }

    /// <summary>What a listing has come to.</summary>
    /// <param name="Files">The names in their order. Null if there is no list.</param>
    /// <param name="Failure">Why there is none.</param>
    /// <param name="Requests">What the server has seen.</param>
    private sealed record Came(List<string>? Files, ListingFailure? Failure, IReadOnlyList<ServerRequest> Requests)
    {
        public IEnumerable<string?> Markers => Requests.Select(request => request.Query("marker"));
    }

    /// <summary>What storage calls a request.</summary>
    private static readonly Guid s_id = new("00000000-0000-0000-0000-00000000002a");

    /// <summary>A page without an entry.</summary>
    private static readonly string[] s_empty = [];

    private static string File(string end) => ListingText.Blob(Hour + end);

    /// <summary>A server that has these pages. The marker of each is its place, and that of the first one is missing.</summary>
    private static Func<ServerRequest, ServerAnswer?> Pages(params string[][] pages) =>
        request =>
        {
            int page = request.Query("marker") is { } marker ? marker[0] - 'a' + 1 : 0;
            string next = page + 1 < pages.Length ? $"{(char)('a' + page)}" : "";
            return ServerAnswer.Of(200, ListingText.Page(next, pages[page])) with { KeepsOpen = true };
        };

    /// <summary>Lists partition 0 once.</summary>
    /// <param name="answer">The server.</param>
    /// <param name="strategy">Null for one try for each page.</param>
    /// <param name="bounds">Null for Spruit's own.</param>
    /// <param name="stop">The program's. Null for one that never cancels.</param>
    /// <param name="limit">For each page. Null for none.</param>
    /// <param name="clock">Null for the real one.</param>
    /// <param name="around">A layer for faults.</param>
    /// <param name="credential">Is asked for a token by the first page. Null if there is one already.</param>
    private static async Task<Came> ListAsync(
        Func<ServerRequest, ServerAnswer?> answer,
        IRetryStrategy? strategy = null,
        ListBounds? bounds = null,
        CancellationToken? stop = null,
        TimeSpan? limit = null,
        TimeProvider? clock = null,
        Func<StorageWork<ListingPage>, IRequestWork<StorageAnswer<ListingPage>>>? around = null,
        TokenCredential? credential = null
    )
    {
        await using StorageServer server = new(answer);
        using HttpClient connection = ToServer.Client(server.Port);
        strategy ??= new Tries();
        clock ??= TimeProvider.System;
        StorageMemory hub = new();
        StorageContainer container = credential is null
            ? await SignedIn.ContainerAsync(s_address, connection)
            : new StorageContainer(s_address, new StorageSignIn(credential, hub, strategy, clock), connection, clock);
        PageSource source = new(container, strategy, hub, limit, clock) { Around = around };
        PartitionNames names = new(
            NameFormat.Create(NameFormat.Default, "contoso", "orders", out _).ShouldNotBeNull(),
            "0"
        );

        (PartitionListing? files, ListingFailure? failure) = await WholeListing
            .RunAsync(names, bounds ?? ListBounds.Default, source, stop ?? Cancel)
            .WaitAsync(s_longEnough, Cancel);

        (files is null).ShouldBe(failure is not null);
        return new Came(
            files is null ? null : [.. Enumerable.Range(0, files.Count).Select(place => files[place].Name)],
            failure,
            server.Requests
        );
    }

    /// <summary>The order is that of the times, and not that in which the pages have them. A name of another partition is left out.</summary>
    [Fact]
    public async Task RunAsync_SeveralPages_GivesTheFilesOfAllInOrder()
    {
        Came came = await ListAsync(
            Pages(
                [File("16.avro"), File("14_2.avro")],
                [],
                // What stands behind it on the page counts all the same.
                [ListingText.Blob("contoso/orders/01/2026/12/17/22/21/15.avro"), File("14.avro")]
            )
        );

        came.Files.ShouldBe([Hour + "14.avro", Hour + "14_2.avro", Hour + "16.avro"]);
        came.Markers.ShouldBe([null, "a", "b"]);
        came.Requests.Select(request => request.Query("prefix")).Distinct(StringComparer.Ordinal).ShouldBe([Beginning]);
        came.Requests.Select(request => request.Query("startFrom")).Distinct(StringComparer.Ordinal).ShouldBe([null]);
    }

    /// <summary>That is a list too, and no failure (ITEM-22).</summary>
    [Fact]
    public async Task RunAsync_NoFile_IsAnEmptyList() => (await ListAsync(Pages(s_empty))).Files.ShouldBeEmpty();

    /// <summary>What the first page had is no list: some of the files would be missing without a word.</summary>
    [Theory]
    [InlineData(503, nameof(ListingFailureKind.RequestFailed), null)]
    [InlineData(403, nameof(ListingFailureKind.NoPage), nameof(AnswerFault.Refused))]
    public async Task RunAsync_ALaterPageFails_LeavesNoList(int status, string kind, string? fault)
    {
        Came came = await ListAsync(request =>
            request.Query("marker") is null
                ? Pages([File("14.avro")], [])(request)
                : ServerAnswer.Of(status, headers: $"x-ms-request-id: {s_id}\r\n")
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind.ToString(), failure.Fault?.ToString(), failure.End.Tries).ShouldBe((kind, fault, 1));
        failure.Head.ShouldBe(new AnswerHead(status, Error: null, s_id));
        came.Requests.Count.ShouldBe(2);
    }

    /// <summary>A page of a proxy, for example, is not the end of the list, and never an empty page.</summary>
    [Fact]
    public async Task RunAsync_ALaterAnswerIsNoPage_LeavesNoList()
    {
        Came came = await ListAsync(request =>
            request.Query("marker") is null
                ? Pages([File("14.avro")], [])(request)
                : ServerAnswer.Of(200, "<html><body>Sign in</body></html>")
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.Fault, failure.Head?.Status).ShouldBe(
            (ListingFailureKind.NoPage, AnswerFault.NoListing, 200)
        );
        came.Requests.Count.ShouldBe(2);
    }

    /// <summary>The limit is for one page (ITEM-24). The three take 12 minutes together, and each has its own five.</summary>
    [Fact]
    public async Task RunAsync_AllPagesTogetherTakeLongerThanTheLimit_IsAList()
    {
        using RequestClock clock = new();
        Tries strategy = new() { OnEnded = () => clock.Now += TimeSpan.FromMinutes(4) };

        Came came = await ListAsync(
            Pages([File("14.avro")], [File("15.avro")], [File("16.avro")]),
            strategy,
            limit: TimeSpan.FromMinutes(5),
            clock: clock
        );

        came.Files.ShouldNotBeNull().Count.ShouldBe(3);
        clock.Now.ShouldBe(TimeSpan.FromMinutes(12));
    }

    /// <summary>
    /// A later page has the limit too, from its own beginning. The first page takes four of the five minutes. Each try for the second one takes four as well, so
    /// its second try is its last.
    /// </summary>
    [Fact]
    public async Task RunAsync_ALaterPageTakesLongerThanTheLimit_LeavesNoList()
    {
        using RequestClock clock = new();
        Tries strategy = new(most: 10) { OnEnded = () => clock.Now += TimeSpan.FromMinutes(4) };

        Came came = await ListAsync(
            request => request.Query("marker") is null ? Pages([File("14.avro")], [])(request) : ServerAnswer.Of(503),
            strategy,
            limit: TimeSpan.FromMinutes(5),
            clock: clock
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.End.Reason, failure.End.Tries).ShouldBe(
            (ListingFailureKind.RequestFailed, RequestEndReason.TimeIsUp, 2)
        );
        came.Markers.ShouldBe([null, "a", "a"]);
    }

    /// <summary>Each page is a request of its own, with the strategy's count from the beginning.</summary>
    [Fact]
    public async Task RunAsync_EachPageFailsOnce_IsAWholeListAllTheSame()
    {
        ConcurrentDictionary<string, bool> seen = new(StringComparer.Ordinal);
        Tries strategy = new(most: 2);

        Came came = await ListAsync(
            request =>
                seen.TryAdd(request.Query("marker") ?? "", true)
                    ? ServerAnswer.Of(503)
                    : Pages([File("14.avro")], [File("15.avro")])(request),
            strategy
        );

        came.Files.ShouldBe([Hour + "14.avro", Hour + "15.avro"]);
        strategy.Kinds.Distinct().ShouldBe([RequestKind.ListFiles]);
        strategy.Results.ShouldBe([TryResult.Failed, TryResult.Answered, TryResult.Failed, TryResult.Answered]);
    }

    /// <summary>The second page leads to the third, and that one back to the second.</summary>
    [Fact]
    public async Task RunAsync_PagesInACircle_SaysSo()
    {
        Came came = await ListAsync(request =>
            ServerAnswer.Of(200, ListingText.Page(request.Query("marker") is "a" ? "b" : "a", File("14.avro"))) with
            {
                KeepsOpen = true,
            }
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.Fault, failure.Head?.Status).ShouldBe((ListingFailureKind.Circle, null, 200));
        // The third page names the marker of the first one again.
        came.Requests.Count.ShouldBe(3);
    }

    /// <summary>The sixth page leads back to the third one, and that would now be the last. The files behind the sixth would be missing, and nothing would say so.</summary>
    [Fact]
    public async Task RunAsync_ThePagesGoBackAndWouldThenEnd_IsNoList()
    {
        Dictionary<string, string> next = new(StringComparer.Ordinal)
        {
            [""] = "a",
            ["a"] = "b",
            ["b"] = "c",
            ["c"] = "d",
            ["d"] = "e",
            ["e"] = "b",
        };
        Came came = await ListAsync(request =>
        {
            string marker = request.Query("marker") ?? "";
            _ = next.Remove(marker, out string? leadsTo);
            return ServerAnswer.Of(200, ListingText.Page(leadsTo ?? "", File("14.avro"))) with { KeepsOpen = true };
        });

        came.Failure.ShouldNotBeNull().Kind.ShouldBe(ListingFailureKind.Circle);
        came.Markers.ShouldBe([null, "a", "b", "c", "d", "e"]);
    }

    /// <summary>
    /// Whatever comes behind it can't make the list shorter, so no further page is asked for. Each file has a number of one digit and an ETag of six
    /// characters, so there is room for one file and not for two.
    /// </summary>
    [Theory]
    [InlineData(1, 100, 100)]
    [InlineData(100, 1, 100)]
    [InlineData(100, 100, 10)]
    public async Task RunAsync_ASecondFileGoesOverABound_AsksForNoFurtherPage(int names, int digits, int characters)
    {
        Came came = await ListAsync(
            Pages([File("14_2.avro")], [File("15_2.avro")], [File("16_2.avro")]),
            bounds: new ListBounds(names, digits, characters)
        );

        came.Failure.ShouldNotBeNull().Kind.ShouldBe(ListingFailureKind.TooLong);
        came.Markers.ShouldBe([null, "a"]);
    }

    /// <summary>The page gives each ETag in quotes, as storage's headers do. The quotes don't count for the bound, since the list doesn't keep them.</summary>
    [Theory]
    [InlineData(12, true)]
    [InlineData(11, false)]
    public async Task RunAsync_ETagsInQuotes_CountWithoutThem(int characters, bool isAList)
    {
        const string ETag = "\"0x8DE1\"";

        Came came = await ListAsync(
            Pages([ListingText.Blob(Hour + "14.avro", etag: ETag)], [ListingText.Blob(Hour + "15.avro", etag: ETag)]),
            bounds: ListBounds.Default with
            {
                ETagCharacters = characters,
            }
        );

        (came.Files?.Count, came.Failure?.Kind).ShouldBe(
            isAList ? (2, (ListingFailureKind?)null) : ((int?)null, ListingFailureKind.TooLong)
        );
    }

    /// <summary>Whoever reads the failure has to know that a certificate was the reason, and not the network.</summary>
    [Fact]
    public async Task RunAsync_ACertificateIsRefused_IsNamed()
    {
        Came came = await ListAsync(Pages(s_empty), around: sends => new AnswersItself(
            sends,
            RetryFailure.NoConnection,
            new StorageAnswer<ListingPage>(fault: null, head: null, CertificateRefusal.PartMayBeMissing)
        ));

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.Certificate, failure.Head).ShouldBe(
            (ListingFailureKind.RequestFailed, CertificateRefusal.PartMayBeMissing, null)
        );
    }

    /// <summary>The failure says that the token was the reason. No page was asked for.</summary>
    [Fact]
    public async Task RunAsync_NoTokenComes_IsNamed()
    {
        Came came = await ListAsync(
            Pages(s_empty),
            credential: new ScriptedCredential((_, _) => throw new InvalidOperationException("made up"))
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        failure.Kind.ShouldBe(ListingFailureKind.RequestFailed);
        failure.Token.IsThere.ShouldBeFalse();
        failure.Token.End.ShouldNotBeNull().LastFailure.ShouldBe(RetryFailure.NoToken);
        came.Requests.ShouldBeEmpty();
    }

    /// <summary>The next request hears it before it goes out.</summary>
    [Fact]
    public async Task RunAsync_CancelledBetweenTwoPages_AsksForNoFurtherPage()
    {
        using CancellationTokenSource stop = new();
        int requests = 0;

        await Should.ThrowAsync<OperationCanceledException>(() =>
            ListAsync(
                request =>
                {
                    requests++;
                    return Pages([File("14.avro")], [])(request);
                },
                new CancelsWhenAnswered(stop),
                stop: stop.Token
            )
        );

        requests.ShouldBe(1);
    }

    /// <summary>There is no further request, so nothing else would hear it. That holds for an empty list too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_CancelledAfterTheLastPage_GivesNoList(bool hasFile)
    {
        using CancellationTokenSource stop = new();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            ListAsync(Pages(hasFile ? [File("14.avro")] : s_empty), new CancelsWhenAnswered(stop), stop: stop.Token)
        );
    }

    /// <summary>The last page that came would end the listing with an error. The cancellation goes before that (ITEM-24).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_CancelledAtAPageThatEndsTheListing_IsCancelled(bool isACircle)
    {
        using CancellationTokenSource stop = new();
        int left = isACircle ? 2 : 1;
        Tries strategy = new()
        {
            OnEnded = () =>
            {
                if (--left == 0)
                {
                    stop.Cancel();
                }
            },
        };

        await Should.ThrowAsync<OperationCanceledException>(() =>
            ListAsync(
                _ => ServerAnswer.Of(200, ListingText.Page("a", File("14.avro"))),
                strategy,
                isACircle ? null : ListBounds.Default with { Names = 0 },
                stop.Token
            )
        );

        left.ShouldBe(0);
    }

    /// <summary>The program cancels in the strategy, once a page has come.</summary>
    private sealed class CancelsWhenAnswered(CancellationTokenSource stop) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => TimeSpan.Zero;

        public void Ended(RetryContext what, TryResult result) => stop.Cancel();
    }

    /// <summary>It is a mistake in the program, and no failure of storage.</summary>
    [Fact]
    public async Task RunAsync_TheStrategyThrows_ItsExceptionComesOut()
    {
        InvalidOperationException mistake = new("made up");

        (
            await Should.ThrowAsync<InvalidOperationException>(() =>
                ListAsync(Pages(s_empty), new Tries { Throws = mistake })
            )
        ).ShouldBeSameAs(mistake);
    }

    /// <summary>The page has come, and the strategy cancels and throws when it hears of it. Its exception goes before the cancellation (decision 0104).</summary>
    [Fact]
    public async Task RunAsync_TheStrategyThrowsAndHasCancelled_ItsExceptionStays()
    {
        using CancellationTokenSource stop = new();
        InvalidOperationException mistake = new("made up");
        Tries strategy = new()
        {
            OnEnded = () =>
            {
                stop.Cancel();
                throw mistake;
            },
        };

        (
            await Should.ThrowAsync<InvalidOperationException>(() =>
                ListAsync(Pages(s_empty), strategy, stop: stop.Token)
            )
        ).ShouldBeSameAs(mistake);
    }

    /// <summary>No request goes out, and it is no failure of storage or of the sign-in.</summary>
    [Fact]
    public async Task RunAsync_LackOfMemoryForTheToken_EndsWithThat()
    {
        int requests = 0;
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        ScriptedCredential credential = new((_, _) => throw new OutOfMemoryException());
#pragma warning restore CA2201, MA0012

        await Should.ThrowAsync<OutOfMemoryException>(() =>
            ListAsync(
                request =>
                {
                    requests++;
                    return Pages(s_empty)(request);
                },
                credential: credential
            )
        );

        requests.ShouldBe(0);
    }

    /// <summary>
    /// Storage demands another token in the middle of a try, and the credential lacks the memory for it. That is no answer of storage: the strategy hears that nothing
    /// came of the try, and the program gets the lack of memory (decision 0130, point 13).
    /// </summary>
    [Fact]
    public async Task RunAsync_LackOfMemoryForADemandedToken_EndsWithThat()
    {
        Tries strategy = new();
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        ScriptedCredential credential = new(
            (call, _) =>
                call == 1 ? Task.FromResult(ScriptedCredential.Numbered(call)) : throw new OutOfMemoryException()
        );
#pragma warning restore CA2201, MA0012

        await Should.ThrowAsync<OutOfMemoryException>(() =>
            ListAsync(
                static _ =>
                    ServerAnswer.Of(
                        401,
                        headers: "WWW-Authenticate: Bearer authorization_uri=https://login.example/00000000-0000-0000-0000-00000000002a/oauth2/authorize resource_id=https://storage.azure.com\r\n"
                    ),
                strategy,
                credential: credential
            )
        );

        credential.Asked.Count.ShouldBe(2);
        strategy.Kinds.ShouldBe([RequestKind.GetToken, RequestKind.ListFiles]);
        strategy.Results.ShouldBe([TryResult.Answered, TryResult.Abandoned]);
    }

    /// <summary>It goes before the cancellation (decision 0104).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_LackOfMemoryInATry_EndsWithThat(bool isCancelled)
    {
        using CancellationTokenSource stop = new();

        await Should.ThrowAsync<OutOfMemoryException>(() =>
            ListAsync(
                Pages(s_empty),
                isCancelled ? new CancelsWhenAnswered(stop) : null,
                stop: stop.Token,
                around: sends => new AnswersItself(
                    sends,
                    failure: null,
                    new StorageAnswer<ListingPage>(AnswerFault.NoMemory, head: null)
                )
            )
        );

        stop.IsCancellationRequested.ShouldBe(isCancelled);
    }

    /// <summary>Sends nothing, and says that this has come of the try.</summary>
    private sealed class AnswersItself(
        IRequestWork<StorageAnswer<ListingPage>> inner,
        RetryFailure? failure,
        StorageAnswer<ListingPage> answer
    ) : IRequestWork<StorageAnswer<ListingPage>>
    {
        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public Task<TryAnswer<StorageAnswer<ListingPage>>> SendAsync(ITryReport report, CancellationToken stop) =>
            Task.FromResult(
                new TryAnswer<StorageAnswer<ListingPage>>(
                    new TryOutcome(failure, LacksMemory: answer.Fault is AnswerFault.NoMemory),
                    answer
                )
            );

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);
    }

    /// <summary>A layer around each page makes the faults. The next try brings the page, so the list is the same.</summary>
    [Theory]
    [InlineData(RequestFault.Refuse)]
    [InlineData(RequestFault.CutOff)]
    public async Task RunAsync_AFaultInTheFirstTryOfEachPage_ChangesNothing(RequestFault fault)
    {
        Tries strategy = new(most: 2);

        Came came = await ListAsync(
            Pages([File("14.avro")], [File("15.avro")]),
            strategy,
            around: sends => new RequestFaultLayer<ListingPage>(sends, [fault])
        );

        came.Files.ShouldBe([Hour + "14.avro", Hour + "15.avro"]);
        strategy.Results.ShouldBe([TryResult.Failed, TryResult.Answered, TryResult.Failed, TryResult.Answered]);
    }

    /// <summary>The limit for a page ends the listing, and nothing looks like a list.</summary>
    [Theory]
    [InlineData(RequestFault.Delay)]
    [InlineData(RequestFault.LoseReply)]
    public async Task RunAsync_ATryIsHeldBackOrItsAnswerLost_EndsWithTheLimit(RequestFault fault)
    {
        Came came = await ListAsync(
            Pages([File("14.avro")]),
            limit: TimeSpan.FromMilliseconds(300),
            around: sends => new RequestFaultLayer<ListingPage>(sends, [fault])
        );

        ListingFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.End.Reason).ShouldBe((ListingFailureKind.RequestFailed, RequestEndReason.TimeIsUp));
    }

    /// <summary>What comes on the connection after such an answer could be its rest, or the next page.</summary>
    [Fact]
    public async Task RunAsync_LengthIsNoNumberAndTheServerKeepsTheConnection_AsksOnAnother()
    {
        int number = 0;
        Func<ServerRequest, ServerAnswer?> good = Pages([File("14.avro")]);

        Came came = await ListAsync(
            request =>
                Interlocked.Increment(ref number) == 1
                    ? good(request)! with
                    {
                        Headers = "Content-Length: ten\r\n",
                        GivesLength = false,
                    }
                    : good(request),
            new Tries(most: 2)
        );

        came.Files.ShouldBe([Hour + "14.avro"]);
        came.Requests.Select(request => request.Connection).ShouldBe([1, 2]);
    }
}
