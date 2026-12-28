using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>What the shared cases do not show of a request that waits and is sent.</summary>
public sealed class RequestRunTests
{
    /// <summary>Of real time. A request that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>Storage that answers at once, first with the failures that it is given.</summary>
    private sealed class AtOnce(int failures) : IRequestWork<string>
    {
        /// <summary>No sound request comes near it. Otherwise one that never waits would keep the test busy for ever.</summary>
        private const int MostTries = 10_000;

        public int Sent { get; private set; }

        public int Prepared { get; private set; }

        /// <summary>Runs when the request looks at the token after a wait.</summary>
        public Action? InHasToken { get; init; }

        public bool HasToken
        {
            get
            {
                InHasToken?.Invoke();
                return IsTokenGood;
            }
        }

        public bool IsTokenGood { get; init; } = true;

        public RetryFailure Failure { get; init; } = RetryFailure.Busy;

        /// <summary>Runs before the outcome of a try is there.</summary>
        public Action<ISilence>? InSend { get; init; }

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            Prepared++;
            return Task.FromResult(true);
        }

        public Task<TryAnswer<string>> SendAsync(ISilence silence, CancellationToken stop)
        {
            InSend?.Invoke(silence);
            Sent++;
            Sent.ShouldBeLessThan(MostTries);
            return Task.FromResult<TryAnswer<string>>(
                Sent > failures
                    ? new(new TryOutcome(null), "whole")
                    : new(new TryOutcome(Failure, Failure is RetryFailure.Busy ? 503 : null), "what came with it")
            );
        }
    }

    /// <summary>Grants no wait at all, and notes the numbers of the requests.</summary>
    private sealed class NoWait : IRetryStrategy
    {
        public HashSet<long> Numbers { get; } = [];

        public Action? InWaitBefore { get; init; }

        public Action? InEnded { get; init; }

        public List<TryResult> Results { get; } = [];

        public int Asked { get; private set; }

        public bool MaySend(RetryContext next)
        {
            Asked++;
            return true;
        }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Numbers.Add(next.RequestNumber);
            InWaitBefore?.Invoke();
            return TimeSpan.Zero;
        }

        public void Ended(RetryContext what, TryResult result)
        {
            Results.Add(result);
            InEnded?.Invoke();
        }
    }

    private static RequestRun<string> Request(
        IRequestWork<string> work,
        IRetryStrategy strategy,
        TimeProvider clock,
        TimeSpan? limit = null,
        CancellationToken? program = null
    ) =>
        new(
            RequestKind.ReadFile,
            work,
            strategy,
            new StorageMemory(),
            limit,
            clock,
            program ?? TestContext.Current.CancellationToken
        );

    private static string? AnswerOf(RequestRun<string> request) =>
        request.Take().HasAnswer(out string? answer) ? answer : null;

    [Fact]
    public void Take_RequestThatIsNotOver_Throws()
    {
        using RequestClock clock = new();
        RequestRun<string> request = Request(new AtOnce(failures: 0), new NoWait(), clock);

        Should.Throw<InvalidOperationException>(() => request.Take());
    }

    /// <summary>The strategy hears of the answer and throws. That ends the read, and what came is neither its answer nor a failure's.</summary>
    [Fact]
    public async Task Take_StrategyThrowsAfterTheAnswer_HasNothing()
    {
        using RequestClock clock = new();
        NoWait strategy = new() { InEnded = () => throw new TimeZoneNotFoundException() };
        RequestRun<string> request = Request(new AtOnce(failures: 0), strategy, clock);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestResult<string> result = request.Take();
        (result.End.Reason, result.HasAnswer(out _), result.LastFailed).ShouldBe(
            (RequestEndReason.StrategyThrew, false, null)
        );
    }

    [Fact]
    public async Task RunAsync_NothingToWaitFor_MakesNoTimerAndIsOverAtOnce()
    {
        using RequestClock clock = new();
        RequestRun<string> request = Request(new AtOnce(failures: 3), new NoWait(), clock);

        Task run = request.RunAsync();

        run.IsCompletedSuccessfully.ShouldBeTrue();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.ShouldBe(new RequestEnd(RequestEndReason.Answered, TimeSpan.Zero, 4, RetryFailure.Busy));
        AnswerOf(request).ShouldBe("whole");
        clock.Set.ShouldBeEmpty();
    }

    [Fact]
    public async Task RunAsync_TwoRequests_HaveNumbersOfTheirOwn()
    {
        using RequestClock clock = new();
        NoWait strategy = new();

        await Request(new AtOnce(failures: 1), strategy, clock)
            .RunAsync()
            .WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        await Request(new AtOnce(failures: 1), strategy, clock)
            .RunAsync()
            .WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        strategy.Numbers.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RunAsync_CancelledBefore_SendsNothing()
    {
        using RequestClock clock = new();
        AtOnce storage = new(failures: 0);
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock, program: new CancellationToken(canceled: true));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.Cancelled);
        storage.Prepared.ShouldBe(0);
        storage.Sent.ShouldBe(0);
        strategy.Numbers.ShouldBeEmpty();
    }

    /// <summary>The program cancels when a wait is over and nothing has been asked yet.</summary>
    [Fact]
    public async Task RunAsync_CancelledBetweenAWaitAndTheQuestion_AsksNothing()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        AtOnce storage = new(failures: 0) { InHasToken = program.Cancel };
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock, program: program.Token);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Asked.ShouldBe(0);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>
    /// The outcome of the try is there, but the wait has heard of the cancellation first. The strategy still hears how the try went, and an
    /// answer counts (decision 0093, point 8).
    /// </summary>
    [Theory]
    [InlineData(0, TryResult.Answered, RequestEndReason.Answered)]
    [InlineData(1, TryResult.Failed, RequestEndReason.Cancelled)]
    public async Task RunAsync_AnOutcomeThatIsThereWhenTheProgramCancels_Counts(
        int failures,
        object result,
        object reason
    )
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        AtOnce storage = new(failures) { InSend = _ => program.Cancel() };
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock, program: program.Token);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe((RequestEndReason)reason);
        strategy.Results.ShouldBe([(TryResult)result]);
    }

    /// <summary>The first try is silent for 30 seconds, and then its answer comes whole. That try has failed (decision 0093, point 3).</summary>
    [Fact]
    public async Task RunAsync_AnAnswerAfterTheLongestSilence_IsTooLate()
    {
        using RequestClock clock = new();
        AtOnce storage = new(failures: 0)
        {
            InSend = silence =>
            {
                if (clock.Now == TimeSpan.Zero)
                {
                    clock.Now = RequestWait.LongestSilence;
                    silence.BeginAnew();
                }
            },
        };
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        strategy.Results.ShouldBe([TryResult.Failed, TryResult.Answered]);
        request.Take().End.LastFailure.ShouldBe(RetryFailure.NoAnswer);
    }

    /// <summary>The end says that no answer came. So nothing of an earlier try stands beside it.</summary>
    [Theory]
    [InlineData(1, "what came with it")]
    [InlineData(2, null)]
    public async Task RunAsync_SilenceAfterAFailure_LeavesNothingOfTheEarlierTry(int tries, string? left)
    {
        using RequestClock clock = new();
        int sent = 0;
        AtOnce storage = new(failures: 2)
        {
            InSend = silence =>
            {
                if (++sent == 2)
                {
                    clock.Now += RequestWait.LongestSilence;
                    silence.BeginAnew();
                }
            },
        };
        NoWait strategy = new() { InEnded = () => clock.Now += sent == tries ? TimeSpan.FromHours(1) : TimeSpan.Zero };
        RequestRun<string> request = Request(storage, strategy, clock, TimeSpan.FromMinutes(5));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestResult<string> result = request.Take();
        (result.End.Reason, result.End.Tries).ShouldBe((RequestEndReason.TimeIsUp, tries));
        result.End.LastFailure.ShouldBe(tries == 1 ? RetryFailure.Busy : RetryFailure.NoAnswer);
        (result.HasAnswer(out _), result.LastFailed).ShouldBe((false, left));
    }

    /// <summary>The wait ends before the limit, but its timer comes after it. The token has run out, and nobody asks for a new one.</summary>
    [Fact]
    public async Task RunAsync_ATimerThatComesAfterTheLimit_SeeksNoToken()
    {
        using RequestClock clock = new();
        AtOnce storage = new(failures: 0) { IsTokenGood = false };
        Wait strategy = new() { InEnded = () => { }, Time = TimeSpan.FromSeconds(99) };
        RequestRun<string> request = Request(storage, strategy, clock, TimeSpan.FromSeconds(100));
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        clock.Now = TimeSpan.FromSeconds(101);
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ShouldBe(RequestEndReason.TimeIsUp);
        storage.Prepared.ShouldBe(1);
        strategy.HasEnded.ShouldBeTrue();
    }

    /// <summary>What the program's credential does when it is told to stop is its own matter. The request does not wait for it.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RunAsync_WorkThatDoesNotStop_IsNotWaitedFor(bool isInTry, bool throws)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        using ManualResetEventSlim isOver = new();
        using SemaphoreSlim isTold = new(0);
        Stubborn storage = new(isInTry, throws, isTold, isOver);
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock, program: program.Token);
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        await program.CancelAsync();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Results.ShouldBe(isInTry ? [TryResult.Abandoned] : []);
        (await isTold.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)).ShouldBeTrue();
        isOver.Set();
    }

    /// <summary>Work that never ends, and holds up whoever tells it to stop, or throws at them.</summary>
    private sealed class Stubborn(bool isInTry, bool throws, SemaphoreSlim isTold, ManualResetEventSlim isOver)
        : IRequestWork<string>
    {
        public bool HasToken => true;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) =>
            isInTry ? Task.FromResult(true) : NeverAsync<bool>(stop);

        public Task<TryAnswer<string>> SendAsync(ISilence silence, CancellationToken stop) =>
            NeverAsync<TryAnswer<string>>(stop);

        private Task<T> NeverAsync<T>(CancellationToken stop)
        {
            stop.Register(() =>
            {
                isTold.Release();
                if (throws)
                {
                    throw new InvalidOperationException("a credential's own");
                }
                isOver.Wait(s_longEnough);
            });
#pragma warning disable VSTHRD003 // No work stands behind this task that could need the test's thread.
            return new TaskCompletionSource<T>().Task;
#pragma warning restore VSTHRD003
        }
    }

    /// <summary>A credential that answers when the test says so.</summary>
    private sealed class Credential : IRequestWork<string>
    {
        private readonly TaskCompletionSource<TryAnswer<string>> _answer = new();

        public CancellationToken Stop { get; private set; }

        public int Asked { get; private set; }

        public bool HasToken => true;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<TryAnswer<string>> SendAsync(ISilence silence, CancellationToken stop)
        {
            Stop = stop;
            Asked++;
#pragma warning disable VSTHRD003 // The test ends it, on its own thread.
            return _answer.Task;
#pragma warning restore VSTHRD003
        }

        public void Answer() => _answer.SetResult(new TryAnswer<string>(new TryOutcome(null), "token"));
    }

    /// <summary>A fetch while an old token is there. So the hub has had one.</summary>
    private static RequestRun<string> Renewal(
        Credential credential,
        NoWait strategy,
        RequestClock clock,
        TimeSpan oldRunsOut,
        TimeSpan? limit = null,
        CancellationToken? program = null,
        Func<bool>? isOptional = null
    )
    {
        StorageMemory hub = new();
        hub.TokenCame();
        return new RequestRun<string>(
            RequestKind.GetToken,
            credential,
            strategy,
            hub,
            limit,
            clock,
            program ?? TestContext.Current.CancellationToken,
            optionalFor: oldRunsOut,
            isOptional: isOptional
        );
    }

    /// <summary>The old token is still good. So the new one has 30 seconds, and the credential is told to stop (decision 0107).</summary>
    [Fact]
    public async Task RunAsync_OptionalTryThatTakesTooLong_IsCutOff()
    {
        using RequestClock clock = new();
        Credential credential = new();
        NoWait strategy = new();
        RequestRun<string> request = Renewal(credential, strategy, clock, TimeSpan.FromMinutes(4));
        Task run = request.RunAsync();
        clock.Due.ShouldBe(TimeSpan.FromSeconds(30));

        clock.Now = TimeSpan.FromSeconds(30);
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request
            .Take()
            .End.ShouldBe(
                new RequestEnd(RequestEndReason.NotNeeded, TimeSpan.FromSeconds(30), 1, RetryFailure.NoToken)
            );
        strategy.Results.ShouldBe([TryResult.Failed]);
        credential.Stop.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>
    /// The old token is lost during the try. So nobody can go on without the new one, and the try has the time of the request's limit. An
    /// answer that comes after the 30 seconds counts too if their timer is late and has not fired yet.
    /// </summary>
    /// <param name="cameAt">When the token comes. Null for never.</param>
    /// <param name="isLate">The timer of the 30 seconds has not fired when the token comes.</param>
    /// <param name="reason">How the request ends.</param>
    [Theory]
    [InlineData(35, false, RequestEndReasonOf.Answered)]
    [InlineData(35, true, RequestEndReasonOf.Answered)]
    [InlineData(null, false, RequestEndReasonOf.TimeIsUp)]
    public async Task RunAsync_AnswerIsNeededMeanwhile_IsNotCutOff(int? cameAt, bool isLate, RequestEndReasonOf reason)
    {
        using RequestClock clock = new();
        Credential credential = new();
        bool isGood = true;
        RequestRun<string> request = Renewal(
            credential,
            new NoWait(),
            clock,
            TimeSpan.FromMinutes(4),
            TimeSpan.FromMinutes(1),
            isOptional: () => isGood
        );
        Task run = request.RunAsync();
        clock.ForgetWaits();
        isGood = false;

        if (!isLate)
        {
            clock.Now = TimeSpan.FromSeconds(30);
            clock.Fire();
            (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
            clock.Due.ShouldBe(TimeSpan.FromMinutes(1));
        }
        credential.Stop.IsCancellationRequested.ShouldBeFalse();
        clock.Now = TimeSpan.FromSeconds(cameAt ?? 60);
        if (cameAt is null)
        {
            clock.Fire();
        }
        else
        {
            credential.Answer();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ToString().ShouldBe(reason.ToString());
        credential.Asked.ShouldBe(1);
        credential.Stop.IsCancellationRequested.ShouldBe(cameAt is null);
    }

    /// <summary>The limit is over at the same moment as the 30 seconds. So the request has ended, and it doesn't wait once more.</summary>
    [Fact]
    public async Task RunAsync_AnswerIsNeededAndTheLimitIsUpWithTheCutOff_EndsAtOnce()
    {
        using RequestClock clock = new();
        Credential credential = new();
        bool isGood = true;
        RequestRun<string> request = Renewal(
            credential,
            new NoWait { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(10) },
            clock,
            TimeSpan.FromMinutes(4),
            TimeSpan.FromSeconds(40),
            isOptional: () => isGood
        );
        Task run = request.RunAsync();
        clock.ForgetWaits();
        isGood = false;

        clock.Now = TimeSpan.FromSeconds(40);
        clock.Fire();

        (await clock.WaitsAnewAsync(run)).ShouldBeFalse();
        request.Take().End.Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The old token is lost, and then the try fails. That is a failed try like any other, and the next one follows.</summary>
    [Fact]
    public async Task RunAsync_TryFailsAfterTheAnswerIsNeeded_IsTriedAgain()
    {
        using RequestClock clock = new();
        bool isGood = true;
        AtOnce work = new(failures: 1) { Failure = RetryFailure.NoToken, InSend = _ => isGood = false };
        NoWait strategy = new();
        StorageMemory hub = new();
        hub.TokenCame();
        RequestRun<string> request = new(
            RequestKind.GetToken,
            work,
            strategy,
            hub,
            limit: null,
            clock,
            TestContext.Current.CancellationToken,
            optionalFor: TimeSpan.FromMinutes(4),
            isOptional: () => isGood
        );

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        (request.Take().End.Reason, work.Sent).ShouldBe((RequestEndReason.Answered, 2));
        strategy.Results.ShouldBe([TryResult.Failed, TryResult.Answered]);
        strategy.Numbers.Count.ShouldBe(1);
    }

    /// <summary>
    /// The 30 seconds are over, and the wait goes on. It ends when the token comes, however late if there is no limit, or when the program
    /// cancels.
    /// </summary>
    /// <param name="isCancelled">The program cancels. Else the token comes after ten minutes.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_AnswerIsNeededAndThereIsNoLimit_WaitsForItOrACancellation(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Credential credential = new();
        bool isGood = true;
        RequestRun<string> request = Renewal(
            credential,
            new NoWait(),
            clock,
            TimeSpan.FromMinutes(4),
            limit: null,
            program.Token,
            () => isGood
        );
        Task run = request.RunAsync();
        clock.ForgetWaits();
        isGood = false;
        clock.Now = TimeSpan.FromSeconds(30);
        clock.Fire();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Due.ShouldBeNull();

        if (isCancelled)
        {
            await program.CancelAsync();
        }
        else
        {
            clock.Now = TimeSpan.FromMinutes(10);
            credential.Answer();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        (request.Take().End.Reason, credential.Asked).ShouldBe(
            (isCancelled ? RequestEndReason.Cancelled : RequestEndReason.Answered, 1)
        );
        credential.Stop.IsCancellationRequested.ShouldBe(isCancelled);
    }

    /// <summary>
    /// By the end of the 30 seconds, the old token will have run out. Somebody may be signing in then, and there is no limit but the
    /// request's own.
    /// </summary>
    [Theory]
    [InlineData(20, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public async Task RunAsync_AnswerThatIsNeededByThen_IsNotCutOff(int oldRunsOut, bool isCutOff)
    {
        using RequestClock clock = new();
        Credential credential = new();
        TimeSpan limit = TimeSpan.FromMinutes(10);
        RequestRun<string> request = Renewal(credential, new NoWait(), clock, TimeSpan.FromSeconds(oldRunsOut), limit);

        Task run = request.RunAsync();

        clock.Due.ShouldBe(isCutOff ? TimeSpan.FromSeconds(30) : limit);
        clock.Now = TimeSpan.FromSeconds(29);
        credential.Answer();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        (request.Take().End.Reason, AnswerOf(request)).ShouldBe((RequestEndReason.Answered, "token"));
        credential.Stop.IsCancellationRequested.ShouldBeFalse();
    }

    /// <summary>
    /// The try begins after ten seconds, so it is cut off at 40. The timer is late, and the token comes first. It counts by the moment when
    /// it came, and beside the limit, the one that was over first.
    /// </summary>
    [Theory]
    [InlineData(null, 40, RequestEndReasonOf.Answered, TryResultOf.Answered)]
    [InlineData(null, 41, RequestEndReasonOf.NotNeeded, TryResultOf.Failed)]
    [InlineData(45, 41, RequestEndReasonOf.NotNeeded, TryResultOf.Failed)]
    [InlineData(41, 42, RequestEndReasonOf.TimeIsUp, TryResultOf.Failed)]
    [InlineData(40, 41, RequestEndReasonOf.TimeIsUp, TryResultOf.Abandoned)]
    [InlineData(35, 41, RequestEndReasonOf.TimeIsUp, TryResultOf.Abandoned)]
    [InlineData(35, 37, RequestEndReasonOf.Answered, TryResultOf.Answered)]
    public async Task RunAsync_TokenBeforeALateTimer_CountsByWhenItCame(
        int? limit,
        int cameAt,
        RequestEndReasonOf reason,
        TryResultOf result
    )
    {
        using RequestClock clock = new();
        Credential credential = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(10) };
        RequestRun<string> request = Renewal(
            credential,
            strategy,
            clock,
            TimeSpan.FromMinutes(4),
            limit is { } seconds ? TimeSpan.FromSeconds(seconds) : null
        );
        Task run = request.RunAsync();

        clock.Now = TimeSpan.FromSeconds(cameAt);
        credential.Answer();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ToString().ShouldBe(reason.ToString());
        strategy.Results.Select(one => one.ToString()).ShouldBe([result.ToString()]);
        AnswerOf(request).ShouldBe(reason is RequestEndReasonOf.Answered ? "token" : null);
    }

    /// <summary>The token has come, and the request goes on only much later. What counts is when it came.</summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task RunAsync_RequestThatGoesOnLate_CountsTheTokenByWhenItCame(int cameAt, bool counts)
    {
        using RequestClock clock = new();
        Credential credential = new();
        RequestRun<string> request = Renewal(credential, new NoWait(), clock, TimeSpan.FromMinutes(4));
        Task run = request.RunAsync();
        clock.Now = TimeSpan.FromSeconds(cameAt);
        clock.AfterNextLook = () => clock.Now = TimeSpan.FromSeconds(99);

        credential.Answer();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        RequestEnd end = request.Take().End;
        end.Reason.ShouldBe(counts ? RequestEndReason.Answered : RequestEndReason.NotNeeded);
        // So the request did go on late.
        end.Elapsed.ShouldBe(TimeSpan.FromSeconds(99));
        credential.Stop.IsCancellationRequested.ShouldBe(!counts);
    }

    /// <summary>For the data of the tests here, which have to be public.</summary>
    public enum RequestEndReasonOf
    {
        Answered,
        NotNeeded,
        TimeIsUp,
    }

    /// <summary>The same for what the strategy hears.</summary>
    public enum TryResultOf
    {
        Answered,
        Failed,
        Abandoned,
    }

    /// <summary>
    /// The try was cut off, and the old token has run out before the request goes on. So the new one is needed, and that try counts as the
    /// first one that has failed.
    /// </summary>
    [Fact]
    public async Task RunAsync_OldTokenRunsOutJustAfterTheCutOff_IsTriedForAgain()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Credential credential = new();
        NoWait strategy = new();
        RequestRun<string> request = Renewal(
            credential,
            strategy,
            clock,
            TimeSpan.FromMilliseconds(30_500),
            program: program.Token
        );
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        CancellationToken first = credential.Stop;

        clock.Now = TimeSpan.FromSeconds(31);
        clock.Fire();

        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        (credential.Asked, first.IsCancellationRequested).ShouldBe((2, true));
        strategy.Results.ShouldBe([TryResult.Failed]);
        await program.CancelAsync();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
    }

    /// <summary>The 30 seconds are the try's own. What the strategy took before does not count.</summary>
    [Fact]
    public async Task RunAsync_StrategyThatTakesItsTime_TakesNothingFromTheTry()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(15) };
        TimeSpan limit = TimeSpan.FromSeconds(60);

        RequestRun<string> request = Renewal(
            new Credential(),
            strategy,
            clock,
            TimeSpan.FromMinutes(4),
            limit,
            program.Token
        );

        Task run = request.RunAsync();

        clock.Due.ShouldBe(TimeSpan.FromSeconds(45));
        await program.CancelAsync();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        // It is the program that has ended the try, and not the 30 seconds.
        request.Take().End.Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>The strategy has taken its time. So the request's own limit comes before the 30 seconds are over, and ends it as always.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_OptionalTryThatHasToStop_EndsForThatReason(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(15) };
        RequestRun<string> request = Renewal(
            new Credential(),
            strategy,
            clock,
            TimeSpan.FromMinutes(4),
            TimeSpan.FromSeconds(40),
            program.Token
        );
        Task run = request.RunAsync();
        clock.Due.ShouldBe(TimeSpan.FromSeconds(40));

        if (isCancelled)
        {
            await program.CancelAsync();
        }
        else
        {
            clock.Now = TimeSpan.FromSeconds(40);
            clock.Fire();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ShouldBe(isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>
    /// The try begins after ten seconds, so its 30 seconds end at 40. What is over first counts, also if the timer is late, and the limit
    /// if both are over at once.
    /// </summary>
    [Theory]
    [InlineData(40, 40, false)]
    [InlineData(41, 40, true)]
    [InlineData(41, 42, true)]
    public async Task RunAsync_LimitNearTheEndOfAnOptionalTry_WhatIsOverFirstCounts(int limit, int now, bool hasFailed)
    {
        using RequestClock clock = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(10) };
        RequestRun<string> request = Renewal(
            new Credential(),
            strategy,
            clock,
            TimeSpan.FromMinutes(4),
            TimeSpan.FromSeconds(limit)
        );
        Task run = request.RunAsync();
        clock.Due.ShouldBe(TimeSpan.FromSeconds(40));

        clock.Now = TimeSpan.FromSeconds(now);
        clock.Fire();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        strategy.Results.ShouldBe([hasFailed ? TryResult.Failed : TryResult.Abandoned]);
        request.Take().End.Reason.ShouldBe(now >= limit ? RequestEndReason.TimeIsUp : RequestEndReason.NotNeeded);
    }

    /// <summary>One second into the request, the end of such a wait is beyond all times.</summary>
    [Fact]
    public async Task RunAsync_TheLongestWaitOfAll_IsWaitedFor()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Wait strategy = new() { InEnded = () => { }, Time = TimeSpan.MaxValue };
        RequestRun<string> request = Request(new AtOnce(failures: 0), strategy, clock, program: program.Token);
        clock.Now = TimeSpan.FromSeconds(1);

        Task run = request.RunAsync();

        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Set.ShouldBe([RequestWait.LongestTimer]);
        clock.Now = clock.Due.ShouldNotBeNull();
        clock.Fire().ShouldBeFalse("it goes on with the next piece");
        await program.CancelAsync();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
    }

    /// <summary>Spruit's own strategy never gives up, so storage that always fails ends with the limit.</summary>
    [Fact]
    public async Task RunAsync_SpruitsOwnStrategyAndStorageThatFails_EndsWithTheLimit()
    {
        using RequestClock clock = new();
        AtOnce storage = new(failures: int.MaxValue);
        RequestRun<string> request = Request(storage, Backoff.Default, clock, TimeSpan.FromMinutes(5));

        Task run = request.RunAsync();
        while (await clock.WaitsAnewAsync(run))
        {
            clock.Now = clock.Due.ShouldNotBeNull();
            clock.Fire();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ShouldBeOneOf(RequestEndReason.TimeIsUp, RequestEndReason.WaitTooLong);
        // The longest waits together are 31 seconds for the first five, and 30 for each further one.
        storage.Sent.ShouldBeGreaterThanOrEqualTo(10);
        clock.Now.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    /// <summary>The program's thread is not kept busy with the request, and nothing of the strategy runs inside <c>Cancel</c>.</summary>
    [Fact]
    public async Task RunAsync_CancelledDuringAWait_GoesOnOnAnotherThread()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        int canceller = 0;
        bool isInside = false;
        Wait strategy = new()
        {
            InEnded = () => isInside = Environment.CurrentManagedThreadId == Volatile.Read(ref canceller),
        };
        Task run = Request(new AtOnce(failures: 0), strategy, clock, program: program.Token).RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        Volatile.Write(ref canceller, Environment.CurrentManagedThreadId);
#pragma warning disable VSTHRD103, CA1849, MA0042 // What the call itself does is what the test is about.
        program.Cancel();
#pragma warning restore VSTHRD103, CA1849, MA0042
        Volatile.Write(ref canceller, 0);

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        isInside.ShouldBeFalse();
        strategy.HasEnded.ShouldBeTrue();
    }

    private sealed class Wait : IRetryStrategy
    {
        public required Action InEnded { get; init; }

        public bool HasEnded { get; private set; }

        public TimeSpan Time { get; init; } = TimeSpan.FromHours(1);

        public TimeSpan? WaitBefore(RetryContext next) => Time;

        public void Ended(RetryContext what, TryResult result)
        {
            HasEnded = true;
            InEnded();
        }
    }
}
