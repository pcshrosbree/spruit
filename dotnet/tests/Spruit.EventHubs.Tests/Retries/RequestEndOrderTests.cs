using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// Two things go wrong in one request, one after the other. Which one the program hears of: a table with a line for each pair. What a mistake of Spruit's own does
/// beside something else isn't in it.
/// </summary>
public sealed class RequestEndOrderTests
{
    /// <summary>It is over before storage has been silent for too long.</summary>
    private static readonly TimeSpan s_limit = RequestWait.LongestSilence / 2;

    /// <summary>Of real time. A request that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>What goes wrong first, or how the request would end otherwise.</summary>
    public enum First
    {
        Answer,
        Limit,
        NoToken,
        WaitTooLong,
        LastFailure,
        Cancellation,
        StrategyThrew,
        TokenStrategyThrew,
        LackInTry,
        LackForToken,
    }

    /// <summary>What happens when the strategy hears of the end of the wait that it had granted.</summary>
    public enum Second
    {
        Nothing,
        Throws,
        Lacks,
        LacksInside,
        Cancels,
    }

    /// <summary>Whether it has no token after the wait, and why. Otherwise it sends one try, which ends as it says.</summary>
    private sealed class Work(TryOutcome outcome, RequestEnd? notPrepared = null, bool hasToken = true)
        : IRequestWork<string>
    {
        public bool HasToken => hasToken;

        public bool KeepsTime { get; init; } = true;

        public RequestEnd? NotPrepared => notPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(false);

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
            Task.FromResult(new TryAnswer<string>(outcome, "what came"));
    }

    private static Exception Lack(bool isInside)
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new();
#pragma warning restore CA2201, MA0012
        return isInside ? new InvalidOperationException("made up", lack) : lack;
    }

    [Theory]
    // An answer: nobody gets it if something goes wrong before the strategy has heard of it.
    [InlineData(First.Answer, Second.Nothing, "Answered")]
    [InlineData(First.Answer, Second.Throws, "StrategyThrew, the second")]
    [InlineData(First.Answer, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.Answer, Second.LacksInside, "StrategyThrew, the second")]
    [InlineData(First.Answer, Second.Cancels, "Answered")]
    // Another end: only a lack of memory and a cancellation take its place.
    [InlineData(First.Limit, Second.Nothing, "TimeIsUp")]
    [InlineData(First.Limit, Second.Throws, "TimeIsUp")]
    [InlineData(First.Limit, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.Limit, Second.LacksInside, "StrategyThrew, the second")]
    [InlineData(First.Limit, Second.Cancels, "Cancelled")]
    [InlineData(First.NoToken, Second.Nothing, "NoToken")]
    [InlineData(First.NoToken, Second.Throws, "NoToken")]
    [InlineData(First.NoToken, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.NoToken, Second.LacksInside, "StrategyThrew, the second")]
    [InlineData(First.NoToken, Second.Cancels, "Cancelled")]
    [InlineData(First.WaitTooLong, Second.Nothing, "WaitTooLong")]
    [InlineData(First.WaitTooLong, Second.Throws, "WaitTooLong")]
    [InlineData(First.WaitTooLong, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.WaitTooLong, Second.LacksInside, "StrategyThrew, the second")]
    [InlineData(First.WaitTooLong, Second.Cancels, "Cancelled")]
    [InlineData(First.LastFailure, Second.Nothing, "Failed")]
    [InlineData(First.LastFailure, Second.Throws, "Failed")]
    [InlineData(First.LastFailure, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.LastFailure, Second.LacksInside, "StrategyThrew, the second")]
    [InlineData(First.LastFailure, Second.Cancels, "Cancelled")]
    // A cancellation: only a lack of memory.
    [InlineData(First.Cancellation, Second.Nothing, "Cancelled")]
    [InlineData(First.Cancellation, Second.Throws, "Cancelled")]
    [InlineData(First.Cancellation, Second.Lacks, "StrategyThrew, the second")]
    [InlineData(First.Cancellation, Second.LacksInside, "StrategyThrew, the second")]
    // What the strategy threw stays, whatever follows. So does a lack of memory.
    [InlineData(First.StrategyThrew, Second.Nothing, "StrategyThrew, the first")]
    [InlineData(First.StrategyThrew, Second.Throws, "StrategyThrew, the first")]
    [InlineData(First.StrategyThrew, Second.Lacks, "StrategyThrew, the first")]
    [InlineData(First.StrategyThrew, Second.LacksInside, "StrategyThrew, the first")]
    [InlineData(First.StrategyThrew, Second.Cancels, "StrategyThrew, the first")]
    [InlineData(First.TokenStrategyThrew, Second.Nothing, "StrategyThrew, the first")]
    [InlineData(First.TokenStrategyThrew, Second.Throws, "StrategyThrew, the first")]
    [InlineData(First.TokenStrategyThrew, Second.Lacks, "StrategyThrew, the first")]
    [InlineData(First.TokenStrategyThrew, Second.LacksInside, "StrategyThrew, the first")]
    [InlineData(First.TokenStrategyThrew, Second.Cancels, "StrategyThrew, the first")]
    [InlineData(First.LackInTry, Second.Nothing, "LacksMemory")]
    [InlineData(First.LackInTry, Second.Throws, "LacksMemory")]
    [InlineData(First.LackInTry, Second.Lacks, "LacksMemory")]
    [InlineData(First.LackInTry, Second.LacksInside, "LacksMemory")]
    [InlineData(First.LackInTry, Second.Cancels, "LacksMemory")]
    [InlineData(First.LackForToken, Second.Nothing, "LacksMemory")]
    [InlineData(First.LackForToken, Second.Throws, "LacksMemory")]
    [InlineData(First.LackForToken, Second.Lacks, "LacksMemory")]
    [InlineData(First.LackForToken, Second.LacksInside, "LacksMemory")]
    [InlineData(First.LackForToken, Second.Cancels, "LacksMemory")]
    public async Task RunAsync_TwoThingsGoWrong_TheProgramHearsOfThisOne(First first, Second then, string expected)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        InvalidOperationException thrown = new("the first");
        Exception? second = then switch
        {
            Second.Throws => new InvalidOperationException("the second"),
            Second.Lacks => Lack(isInside: false),
            Second.LacksInside => Lack(isInside: true),
            _ => null,
        };
#pragma warning disable VSTHRD103 // The strategy's calls are no async code.
        void Cancel() => program.Cancel();
#pragma warning restore VSTHRD103
        NoWait strategy = new()
        {
            Wait = first is First.WaitTooLong ? s_limit + s_limit : TimeSpan.Zero,
            InWaitBefore = first switch
            {
                First.Limit => () => clock.Now += s_limit + s_limit,
                First.Cancellation => Cancel,
                _ => null,
            },
            InMaySend = first is First.StrategyThrew ? () => throw thrown : null,
            InEnded = () =>
            {
                if (then is Second.Cancels)
                {
                    Cancel();
                }
                if (second is not null)
                {
                    throw second;
                }
            },
        };
        RequestRun<string> request = Request(WorkOf(first, thrown), strategy, clock, program.Token);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestResult<string> result = request.Take();
        string which =
            result.End.Exception is not { } heard ? ""
            : ReferenceEquals(heard, thrown) ? ", the first"
            : ReferenceEquals(heard, second) ? ", the second"
            : ", another one";
        $"{result.End.Reason}{which}".ShouldBe(expected);
        result.HasAnswer(out _).ShouldBe(expected is "Answered");
        // Whatever happens, it hears of its wait once.
        strategy.Results.ShouldBe([
            first switch
            {
                First.Answer => TryResult.Answered,
                First.LastFailure => TryResult.Failed,
                _ => TryResult.Abandoned,
            },
        ]);
    }

    private static Work WorkOf(First first, Exception thrown)
    {
        TryOutcome answered = new(null);
        return first switch
        {
            First.NoToken => new Work(answered, hasToken: false),
            // The hub has never found the name, so no other try can help.
            First.LastFailure => new Work(new TryOutcome(RetryFailure.HostNotFound)),
            First.TokenStrategyThrew => new Work(
                answered,
                EndOf(RequestEndReason.StrategyThrew, thrown),
                hasToken: false
            ),
            First.LackInTry => new Work(new TryOutcome(null, LacksMemory: true)),
            First.LackForToken => new Work(answered, EndOf(RequestEndReason.LacksMemory, null), hasToken: false),
            _ => new Work(answered),
        };
    }

    private static RequestEnd EndOf(RequestEndReason reason, Exception? exception) =>
        new(reason, TimeSpan.Zero, 0, LastFailure: null, exception);

    private static RequestRun<string> Request(
        IRequestWork<string> work,
        IRetryStrategy strategy,
        TimeProvider clock,
        CancellationToken program
    ) => new(RequestKind.ReadFile, work, strategy, new StorageMemory(), s_limit, clock, program);

    /// <summary>The look for a token has brought none and says why. That counts, whoever keeps the time for it.</summary>
    [Theory]
    [InlineData(RequestEndReason.LacksMemory, true)]
    [InlineData(RequestEndReason.LacksMemory, false)]
    [InlineData(RequestEndReason.StrategyThrew, true)]
    [InlineData(RequestEndReason.StrategyThrew, false)]
    [InlineData(RequestEndReason.TimeIsUp, true)]
    [InlineData(RequestEndReason.TimeIsUp, false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    internal async Task RunAsync_NoTokenAndAReason_ThatIsTheEnd(RequestEndReason? why, bool keepsTime)
    {
        using RequestClock clock = new();
        InvalidOperationException? thrown = why is RequestEndReason.StrategyThrew ? new("made up") : null;
        Work work = new(new TryOutcome(null), why is { } said ? EndOf(said, thrown) : null, hasToken: false)
        {
            KeepsTime = keepsTime,
        };
        RequestRun<string> request = Request(work, new NoWait(), clock, CancellationToken.None);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestEnd end = request.Take().End;
        (end.Reason, end.Exception).ShouldBe((why ?? RequestEndReason.NoToken, thrown));
    }

    /// <summary>A try or a look for a token that ends when the test says so.</summary>
    private sealed class Slow(Task<TryAnswer<string>> answer, bool isForToken = false) : IRequestWork<string>
    {
        /// <summary>Runs when the request has decided about the try.</summary>
        public Action? InTryIsOver { get; init; }

        public bool HasToken => true;

        public bool KeepsTime => false;

        public RequestEnd? NotPrepared => null;

        public async Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            if (isForToken)
            {
#pragma warning disable VSTHRD003 // The test ends it, and needs no thread for that.
                _ = await answer;
#pragma warning restore VSTHRD003
            }
            return true;
        }

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public void TryIsOver(bool counts) => InTryIsOver?.Invoke();

#pragma warning disable VSTHRD003 // As above.
        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) => answer;
#pragma warning restore VSTHRD003
    }

    /// <summary>
    /// The program cancels, or the limit is over, and the request looks once whether the try is over. It isn't, so the request gives it up. What the try brings after
    /// that changes nothing, also if it is a lack of memory.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task RunAsync_ATryThatWasGivenUpLacksMemory_ChangesNothing(bool isCancelled, bool throws)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TaskCompletionSource<TryAnswer<string>> answer = new();
        void Bring()
        {
            if (throws)
            {
                answer.SetException(Lack(isInside: false));
            }
            else
            {
                answer.SetResult(new TryAnswer<string>(new TryOutcome(null, LacksMemory: true), "too late"));
            }
        }
        NoWait strategy = new();
        RequestRun<string> request = Request(
            new Slow(answer.Task) { InTryIsOver = Bring },
            strategy,
            clock,
            program.Token
        );
        Task run = request.RunAsync();

        if (isCancelled)
        {
            await program.CancelAsync();
        }
        else
        {
            clock.Now = s_limit;
            clock.TimerOfNow()();
        }
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestResult<string> result = request.Take();
        (result.End.Reason, result.LastFailed).ShouldBe(
            (isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp, null)
        );
        strategy.Results.ShouldBe([TryResult.Abandoned]);
        // Somebody has to look at it, or .NET tells the whole process.
        _ = answer.Task.Exception;
    }

    private sealed class OneSecond : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => TimeSpan.FromSeconds(1);

        public void Ended(RetryContext what, TryResult result) { }
    }

    /// <summary>
    /// The program cancels a wait, and memory is lacking right then. Letting go of the wait's timer fails too, by a mistake. That comes later, so the lack of memory
    /// stays.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_LackOfMemoryInAWaitThatCannotBeLetGoOf_Stays(bool isForToken)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TaskCompletionSource<TryAnswer<string>> never = new();
        OneSecond strategy = new();
        RequestRun<string> request = Request(new Slow(never.Task, isForToken), strategy, clock, program.Token);
        Task run = request.RunAsync();
        clock.AfterNextLook = static () => throw Lack(isInside: false);
        clock.OnTimerOver = static () => throw new InvalidOperationException("the timer");

        await program.CancelAsync();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.LacksMemory);
    }

    /// <summary>The same with a try that is under way: it fails for lack of memory, and then its timer can't be let go of. The lack stays, and the strategy hears once.</summary>
    [Fact]
    public async Task RunAsync_LackOfMemoryInATryThatCannotBeLetGoOf_Stays()
    {
        using RequestClock clock = new();
        TaskCompletionSource<TryAnswer<string>> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NoWait strategy = new() { InEnded = () => clock.OnTimerOver = null };
        RequestRun<string> request = Request(new Slow(answer.Task), strategy, clock, CancellationToken.None);
        Task run = request.RunAsync();
        clock.OnTimerOver = static () => throw new InvalidOperationException("the timer");

        answer.SetException(Lack(isInside: false));
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.LacksMemory);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }
}
