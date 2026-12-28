using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A request to storage goes by its rules if a layer around it makes the faults.</summary>
[Collection(MeasuringTests.Name)]
public sealed class RequestFaultLayerTests
{
    private static readonly Uri s_address = new("https://account.example/files");

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Allows so many tries, without a wait, and notes how each one ended.</summary>
    private sealed class Tries(int most) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries < most ? TimeSpan.Zero : null;

        public List<TryResult> Results { get; } = [];

        public void Ended(RetryContext what, TryResult result) => Results.Add(result);
    }

    /// <summary>What came of a request for one page.</summary>
    /// <param name="Result">What the reader gets.</param>
    /// <param name="Requests">How many requests the server has seen.</param>
    /// <param name="Heard">What the strategy has heard of each try.</param>
    private sealed record Came(
        RequestResult<StorageAnswer<ListingPage>> Result,
        int Requests,
        IReadOnlyList<TryResult> Heard
    );

    /// <param name="isSilent">The layer lets nothing be heard any more, and the time of the silence passes.</param>
    /// <param name="isLetThrough">The layer holds the try back, and then lets it through.</param>
    /// <param name="tries">How many the strategy allows.</param>
    /// <param name="faults">For each try.</param>
    private static async Task<Came> RunAsync(bool isSilent, bool isLetThrough, int tries, params RequestFault[] faults)
    {
        int pages = 0;
        // Each page names its own number, so that nobody can take one for another.
        await using StorageServer server = new(_ =>
            ServerAnswer.Of(200, ListingText.Page("", ListingText.Blob($"page-{Interlocked.Increment(ref pages)}")))
        );
        using HttpClient connection = ToServer.Client(server.Port);
        using RequestClock clock = new();
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
        RequestFaultLayer<ListingPage> layer = new(container.PageWork("", null, null), faults);
        Tries strategy = new(tries);
        RequestRun<StorageAnswer<ListingPage>> run = new(
            RequestKind.ListFiles,
            layer,
            strategy,
            new StorageMemory(),
            limit: null,
            clock,
            Cancel
        );

        Task running = run.RunAsync();
        if (isSilent || isLetThrough)
        {
            (await clock.WaitsAnewAsync(running)).ShouldBeTrue();
            await layer.Holds.WaitAsync(s_longEnough, Cancel);
        }
        if (isSilent)
        {
            clock.Now += RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }
        else if (isLetThrough)
        {
            server.Requests.ShouldBeEmpty();
            layer.LetThrough();
        }
        await running.WaitAsync(s_longEnough, Cancel);
        return new Came(run.Take(), server.Requests.Count, strategy.Results);
    }

    /// <summary>The next try brings the page, and the strategy hears of the fault as of any other.</summary>
    [Theory]
    [InlineData(RequestFault.Delay, true, nameof(RetryFailure.NoAnswer), 1)]
    [InlineData(RequestFault.Refuse, false, nameof(RetryFailure.NoConnection), 1)]
    [InlineData(RequestFault.CutOff, false, nameof(RetryFailure.BrokenOff), 2)]
    [InlineData(RequestFault.LoseReply, true, nameof(RetryFailure.NoAnswer), 2)]
    public async Task RunAsync_FaultInTheFirstTry_TheNextOneBringsThePage(
        RequestFault fault,
        bool isSilent,
        string failure,
        int requests
    )
    {
        Came came = await RunAsync(isSilent, isLetThrough: false, tries: 2, fault);

        (came.Result.End.Tries, came.Result.End.LastFailure?.ToString(), came.Requests).ShouldBe(
            (2, failure, requests)
        );
        came.Heard.ShouldBe([TryResult.Failed, TryResult.Answered]);
        came.Result.HasAnswer(out StorageAnswer<ListingPage> answer).ShouldBeTrue();
        answer.Value().ShouldNotBeNull().Blobs.ShouldHaveSingleItem().Name.ShouldBe($"page-{requests}");
    }

    /// <summary>A real page has come each time, and nothing of it gets out, not even its status.</summary>
    [Fact]
    public async Task RunAsync_EachTryIsCutOff_HasNoAnswer()
    {
        Came came = await RunAsync(false, false, tries: 2, RequestFault.CutOff, RequestFault.CutOff);

        (came.Result.End.Reason, came.Requests).ShouldBe((RequestEndReason.GivenUp, 2));
        came.Result.HasAnswer(out _).ShouldBeFalse();
        (came.Result.LastFailed.Value(), came.Result.LastFailed.Head).ShouldBe((null, null));
    }

    /// <summary>A fault of the layer never hides what storage has really said.</summary>
    [Fact]
    public async Task SendAsync_RefusedByStorageAndCutOff_StaysRefused()
    {
        TryAnswer<StorageAnswer<bool>> refused = new(
            new TryOutcome(null),
            new StorageAnswer<bool>(AnswerFault.Refused, new AnswerHead(403, null, null))
        );
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = MadeUp(signIn, (_, _) => Task.FromResult(refused));

        (await new RequestFaultLayer<bool>(work, RequestFault.CutOff).SendAsync(new SilenceCount(), Cancel)).ShouldBe(
            refused
        );
    }

    [Fact]
    public async Task SendAsync_LetThroughAndGivenUpAtOnce_SendsNothing()
    {
        int sent = 0;
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = MadeUp(signIn, (_, _) =>
        {
            sent++;
            return Task.FromResult(default(TryAnswer<StorageAnswer<bool>>));
        });
        RequestFaultLayer<bool> layer = new(work, RequestFault.Delay);
        layer.LetThrough();

        await layer.SendAsync(new SilenceCount(), new CancellationToken(canceled: true));

        sent.ShouldBe(0);
    }

    /// <summary>The first try is delayed, but has leave to go already. So nothing is held until the second one loses its reply.</summary>
    [Fact]
    public async Task Holds_DelayThatIsOverAlready_WaitsForATryThatIsHeld()
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = MadeUp(signIn, (_, _) => Task.FromResult(Good));
        RequestFaultLayer<bool> layer = new(work, RequestFault.Delay, RequestFault.LoseReply);
        using CancellationTokenSource givesUp = new();
        layer.LetThrough();

        await layer.SendAsync(new SilenceCount(), Cancel);
        layer.Holds.IsCompleted.ShouldBeFalse();

        Task<TryAnswer<StorageAnswer<bool>>> second = layer.SendAsync(new SilenceCount(), givesUp.Token);
        layer.Holds.IsCompleted.ShouldBeTrue();
        await givesUp.CancelAsync();
        await second.WaitAsync(s_longEnough, Cancel);
    }

    /// <summary>The reply is lost, but its bytes have come. So the time of the silence begins anew with them.</summary>
    [Fact]
    public async Task SendAsync_ReplyIsLost_TheSilenceHearsOfItsBytes()
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = MadeUp(signIn, (report, _) =>
        {
            report.BeginAnew();
            return Task.FromResult(Good);
        });
        SilenceCount silence = new();
        using CancellationTokenSource givesUp = new();

        Task<TryAnswer<StorageAnswer<bool>>> sent = new RequestFaultLayer<bool>(work, RequestFault.LoseReply).SendAsync(
            silence,
            givesUp.Token
        );
        silence.Count.ShouldBe(1);
        sent.IsCompleted.ShouldBeFalse();
        await givesUp.CancelAsync();
        await sent.WaitAsync(s_longEnough, Cancel);
    }

    [Fact]
    public async Task RunAsync_DelayThatEnds_TakesOneTry()
    {
        Came came = await RunAsync(isSilent: false, isLetThrough: true, tries: 1, RequestFault.Delay);

        (came.Result.End.Reason, came.Result.End.Tries, came.Requests).ShouldBe((RequestEndReason.Answered, 1, 1));
    }

    /// <summary>Each request says what it is for and which address it asks about. A layer needs both to know whether a fault hits it.</summary>
    [Fact]
    public async Task Work_OfEachKind_KnowsItsKindAndItsResource()
    {
        using HttpClient connection = new();
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        StorageWork<ListingPage> page = container.PageWork("a/", null, null);
        StorageWork<EntryProperties> folder = container.PropertiesWork(container.AddressOf("a/b c").ShouldNotBeNull());

        (page.Kind, page.Resource.AbsoluteUri).ShouldBe((RequestKind.ListFiles, "https://account.example/files"));
        (folder.Kind, folder.Resource.AbsoluteUri).ShouldBe(
            (RequestKind.ReadFile, "https://account.example/files/a/b%20c")
        );
    }

    /// <summary>
    /// The settings of a hub refuse such an address. If one came here all the same, whatever is secret in it must not get to a layer, a log or
    /// an error through this.
    /// </summary>
    [Theory]
    [InlineData("https://account.example/files?made=up")]
    [InlineData("https://account.example/files#made-up")]
    [InlineData("https://made:up@" + "account.example/files")]
    [InlineData("https://account.example/files")]
    public async Task Resource_OfAnAddressWithMoreThanAPath_HasNothingElse(string address)
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());

        StorageWork<bool> work = new(RequestKind.ReadFile, new Uri(address), signIn, (_, _) =>
            Task.FromResult(default(TryAnswer<StorageAnswer<bool>>))
        );

        work.Resource.OriginalString.ShouldBe("https://account.example/files");
    }

    /// <summary>
    /// One rule stands for a whole incident, such as an account that is down. It hits every request to that account and none to another one. A
    /// rule for one kind of request, or for one entry, hits only that.
    /// </summary>
    /// <param name="what">What fails.</param>
    /// <param name="page">The page of the first account comes all the same.</param>
    /// <param name="folder">Its answer about an entry does.</param>
    [Theory]
    [InlineData("the account", false, false)]
    [InlineData("the lists", false, true)]
    [InlineData("the entry", true, false)]
    [InlineData("nothing", true, true)]
    public async Task SendAsync_RuleForAResource_HitsEveryRequestToItAndNoOther(string what, bool page, bool folder)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200, ListingText.Page("")));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer first = await SignedIn.ContainerAsync(s_address, connection);
        StorageContainer second = await SignedIn.ContainerAsync(new Uri("https://other.example/files"), connection);
        RequestFault Decides(RequestKind kind, Uri resource, int number) =>
            what switch
            {
                "the account" => resource.Host is "account.example",
                "the lists" => resource.Host is "account.example" && kind is RequestKind.ListFiles,
                "the entry" => resource.AbsolutePath is "/files/a" && resource.Host is "account.example",
                _ => false,
            }
                ? RequestFault.Refuse
                : RequestFault.None;
        async Task<bool> ComesAsync<T>(StorageWork<T> work)
        {
            TryAnswer<StorageAnswer<T>> answer = await new RequestFaultLayer<T>(work, Decides).SendAsync(
                new SilenceCount(),
                Cancel
            );
            // An answer without what was asked for would be a failure of the test's own.
            bool comes = answer.Answer.HasValue(out _);
            answer.Outcome.Failure.ShouldBe(comes ? null : RetryFailure.NoConnection);
            return comes;
        }

        (await ComesAsync(first.PageWork("", null, null))).ShouldBe(page);
        (await ComesAsync(first.PropertiesWork(first.AddressOf("a").ShouldNotBeNull()))).ShouldBe(folder);
        (await ComesAsync(second.PageWork("", null, null))).ShouldBeTrue();
        (await ComesAsync(second.PropertiesWork(second.AddressOf("a").ShouldNotBeNull()))).ShouldBeTrue();

        // Whatever was refused has not been sent.
        server.Requests.Count.ShouldBe(2 + (page ? 1 : 0) + (folder ? 1 : 0));
    }

    /// <summary>The answer has come and is thrown away. Whoever waits for it learns nothing of it: a program could take its status for the truth.</summary>
    [Theory]
    [InlineData(RequestFault.CutOff)]
    [InlineData(RequestFault.LoseReply)]
    public async Task SendAsync_AnswerIsThrownAway_ShowsNothingOfIt(RequestFault fault)
    {
        StorageWork<bool> work = MadeUp(await SignedIn.WithAsync(new ReadyCredential()), (_, _) =>
            Task.FromResult(Good)
        );
        using CancellationTokenSource givesUp = new();
        RequestFaultLayer<bool> layer = new(work, fault);
        Task<TryAnswer<StorageAnswer<bool>>> sent = layer.SendAsync(new SilenceCount(), givesUp.Token);
        await givesUp.CancelAsync();

        (await sent.WaitAsync(s_longEnough, Cancel)).ShouldBe(new(new TryOutcome(RetryFailure.BrokenOff)));
    }

    /// <summary>
    /// Storage has really refused the request, or was busy. The planned loss of the reply doesn't hide that, and the try isn't held: nobody gives
    /// it up here (decision 0118, point 3).
    /// </summary>
    /// <param name="status">What storage has said.</param>
    /// <param name="isTriedAgain">It is a failure after which there can be another try.</param>
    [Theory]
    [InlineData(403, false)]
    [InlineData(503, true)]
    public async Task SendAsync_RealFailureWhoseReplyWouldBeLost_ComesAtOnce(int status, bool isTriedAgain)
    {
        TryAnswer<StorageAnswer<bool>> real = isTriedAgain
            ? new(
                new TryOutcome(RetryFailure.Busy, status),
                new StorageAnswer<bool>(null, new AnswerHead(status, null, null))
            )
            : new(
                new TryOutcome(null),
                new StorageAnswer<bool>(AnswerFault.Refused, new AnswerHead(status, null, null))
            );
        StorageWork<bool> work = MadeUp(await SignedIn.WithAsync(new ReadyCredential()), (_, _) =>
            Task.FromResult(real)
        );

        TryAnswer<StorageAnswer<bool>> answer = await new RequestFaultLayer<bool>(work, RequestFault.LoseReply)
            .SendAsync(new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        answer.ShouldBe(real);
    }

    /// <summary>What a try is that has gone well.</summary>
    private static TryAnswer<StorageAnswer<bool>> Good =>
        new(new TryOutcome(null), new StorageAnswer<bool>(value: true, new AnswerHead(200, null, null)));

    /// <summary>A question about an entry whose answer the test makes up.</summary>
    private static StorageWork<bool> MadeUp(
        StorageSignIn signIn,
        Func<ITryReport, CancellationToken, Task<TryAnswer<StorageAnswer<bool>>>> send
    ) => new(RequestKind.ReadFile, new Uri("https://account.example/files/a"), signIn, send);

    /// <summary>A layer that makes no fault costs a request nothing, and one that does costs a request and no event.</summary>
    [Fact]
    public async Task RunAsync_LayerThatIsOff_AllocatesNothingMore()
    {
        const int Rounds = 100;
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = MadeUp(signIn, (_, _) =>
            Task.FromResult(
                new TryAnswer<StorageAnswer<bool>>(new TryOutcome(null), new StorageAnswer<bool>(value: true))
            )
        );
        RequestFaultLayer<bool> off = new(work);
        Tries strategy = new(most: 2);
        StorageMemory hub = new();
        void Run(IRequestWork<StorageAnswer<bool>> one)
        {
            RequestRun<StorageAnswer<bool>> run = new(
                RequestKind.ReadFile,
                one,
                strategy,
                hub,
                null,
                TimeProvider.System,
                CancellationToken.None
            );
            run.RunAsync().IsCompletedSuccessfully.ShouldBeTrue();
            run.Take().HasAnswer(out _).ShouldBeTrue();
        }

        long without = Allocations.InRounds(Rounds, () => Run(work)) / Rounds;
        long switchedOff = Allocations.InRounds(Rounds, () => Run(off)) / Rounds;
        long refused =
            Allocations.InRounds(Rounds, () => Run(new RequestFaultLayer<bool>(work, RequestFault.Refuse))) / Rounds;

        TestContext.Current.TestOutputHelper?.WriteLine($"bytes: {without}, {switchedOff}, {refused}");
        switchedOff.ShouldBe(without);
        without.ShouldBeLessThan(2_000);
        refused.ShouldBeGreaterThan(without);
    }

    /// <summary>Notes what it is told of its tries.</summary>
    private sealed class Listens : IRequestWork<StorageAnswer<bool>>
    {
        public List<bool> Heard { get; } = [];

        public bool HasToken => true;

        public bool KeepsTime => false;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<TryAnswer<StorageAnswer<bool>>> SendAsync(ITryReport report, CancellationToken stop) =>
            Task.FromResult(Good);

        public void TryIsOver(bool counts) => Heard.Add(counts);
    }

    /// <summary>Work inside the layer hears of each decision about a try. Otherwise a try that was given up could go on writing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryIsOver_LayerAroundTheWork_PassesItOn(bool counts)
    {
        Listens inner = new();
        RequestFaultLayer<bool> layer = new(
            inner,
            RequestKind.ReadFile,
            new Uri("https://account.example/files/a"),
            (_, _, _) => RequestFault.None
        );

        layer.TryIsOver(counts);

        inner.Heard.ShouldBe([counts]);
    }
}
