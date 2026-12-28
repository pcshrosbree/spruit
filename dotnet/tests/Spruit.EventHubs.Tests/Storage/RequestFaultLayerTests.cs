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
        StorageWork<ListingPage> work = new(signIn, async (silence, stop) =>
            await container.ListAsync("", null, null, silence, stop)
        );
        RequestFaultLayer<ListingPage> layer = new(work, faults);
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

    /// <summary>A real page has come each time, and none of it gets out.</summary>
    [Fact]
    public async Task RunAsync_EachTryIsCutOff_HasNoAnswer()
    {
        Came came = await RunAsync(false, false, tries: 2, RequestFault.CutOff, RequestFault.CutOff);

        (came.Result.End.Reason, came.Requests).ShouldBe((RequestEndReason.GivenUp, 2));
        came.Result.HasAnswer(out _).ShouldBeFalse();
        (came.Result.LastFailed.Value(), came.Result.LastFailed.Head?.Status).ShouldBe((null, 200));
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
        StorageWork<bool> work = new(signIn, (_, _) => Task.FromResult(refused));

        (await new RequestFaultLayer<bool>(work, RequestFault.CutOff).SendAsync(new SilenceCount(), Cancel)).ShouldBe(
            refused
        );
    }

    [Fact]
    public async Task SendAsync_LetThroughAndGivenUpAtOnce_SendsNothing()
    {
        int sent = 0;
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = new(signIn, (_, _) =>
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
        StorageWork<bool> work = new(signIn, (_, _) => Task.FromResult(default(TryAnswer<StorageAnswer<bool>>)));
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
        StorageWork<bool> work = new(signIn, (silence, _) =>
        {
            silence.BeginAnew();
            return Task.FromResult(default(TryAnswer<StorageAnswer<bool>>));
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

    /// <summary>A layer that makes no fault costs a request nothing, and one that does costs a request and no event.</summary>
    [Fact]
    public async Task RunAsync_LayerThatIsOff_AllocatesNothingMore()
    {
        const int Rounds = 100;
        StorageSignIn signIn = await SignedIn.WithAsync(new ReadyCredential());
        StorageWork<bool> work = new(signIn, (_, _) =>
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
}
