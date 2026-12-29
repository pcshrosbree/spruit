using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// What the shared cases do not show of a new token that is fetched while the old one is good: the 30 seconds of an attempt beside a limit, a
/// cancellation, a late timer and an old token that is lost meanwhile (decision 0107).
/// </summary>
public sealed class SharedRenewalTests
{
    /// <summary>Of real time. A fetch that does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>A credential that answers when the test says so.</summary>
    private sealed class Credential : ISharedWork<string>
    {
        private readonly TaskCompletionSource<TryAnswer<string>> _answer = new();
        private bool _failsFirst;

        public CancellationToken Stop { get; private set; }

        public int Asked { get; private set; }

        /// <summary>So long the old token is good from now on. Null if it was refused.</summary>
        public Func<TimeSpan?> OldIsGoodFor { get; set; } = () => null;

        /// <summary>Runs before the outcome of a try is there.</summary>
        public Action? InSend { get; init; }

        public TimeSpan? OptionalFor => OldIsGoodFor();

        public Task<TryAnswer<string>> SendAsync(CancellationToken stop)
        {
            Stop = stop;
            Asked++;
            InSend?.Invoke();
            if (_failsFirst)
            {
                return Task.FromResult<TryAnswer<string>>(
                    Asked > 1 ? new(new TryOutcome(null), "token") : new(new TryOutcome(RetryFailure.NoToken))
                );
            }
#pragma warning disable VSTHRD003 // The test ends it, on its own thread.
            return _answer.Task;
#pragma warning restore VSTHRD003
        }

        public void Answer() => _answer.SetResult(new TryAnswer<string>(new TryOutcome(null), "token"));

        /// <summary>The first try fails at once, and the next one brings a token.</summary>
        public void Fail() => _failsFirst = true;

        public void Came(string answer, bool isUsed, FetchedFor whom) { }

        public void FailedToRenew() { }

        public void Over(Exception? exception, FetchedFor whom) { }
    }

    /// <summary>The one request that needs the fetch.</summary>
    private sealed class Renewed(SharedFetch<string> fetch, NoWait strategy, TimeSpan? limit, CancellationToken program)
    {
        private SharedEnd<string>? _end;

        /// <summary>Ends when the strategy has heard of each try too. A request that leaves does not wait for that.</summary>
        public async Task RunAsync()
        {
            _end = await fetch.JoinAsync(() => FetchNeed.Optional, () => limit, program);
            await strategy.HasHeardOfAllAsync();
        }

        public string? Answer => _end.ShouldNotBeNull().Answer;

        public RequestEnd End
        {
            get
            {
                SharedEnd<string> end = _end.ShouldNotBeNull();
                return new RequestEnd(end.End.Reason, end.End.Waited, end.Tries, end.LastFailure, end.End.Exception);
            }
        }
    }

    /// <summary>A fetch while an old token is there. So the hub has had one.</summary>
    private static Renewed Renewal(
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
        credential.OldIsGoodFor = () => isOptional?.Invoke() ?? true ? oldRunsOut - clock.Now : null;
        return new Renewed(
            new SharedFetch<string>(RequestKind.GetToken, credential, strategy, hub, clock),
            strategy,
            limit,
            program ?? TestContext.Current.CancellationToken
        );
    }

    /// <summary>The old token is still good. So the new one has 30 seconds, and the credential is told to stop (decision 0107).</summary>
    [Fact]
    public async Task JoinAsync_OptionalTryThatTakesTooLong_IsCutOff()
    {
        using RequestClock clock = new();
        Credential credential = new();
        NoWait strategy = new();
        Renewed request = Renewal(credential, strategy, clock, TimeSpan.FromMinutes(4));
        Task run = request.RunAsync();
        clock.Due.ShouldBe(TimeSpan.FromSeconds(30));

        clock.Now = TimeSpan.FromSeconds(30);
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.End.ShouldBe(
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
    public async Task JoinAsync_AnswerIsNeededMeanwhile_IsNotCutOff(int? cameAt, bool isLate, RequestEndReasonOf reason)
    {
        using RequestClock clock = new();
        Credential credential = new();
        bool isGood = true;
        Renewed request = Renewal(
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
        request.End.Reason.ToString().ShouldBe(reason.ToString());
        credential.Asked.ShouldBe(1);
        credential.Stop.IsCancellationRequested.ShouldBe(cameAt is null);
    }

    /// <summary>The limit is over at the same moment as the 30 seconds. So the request has ended, and it doesn't wait once more.</summary>
    [Fact]
    public async Task JoinAsync_AnswerIsNeededAndTheLimitIsUpWithTheCutOff_EndsAtOnce()
    {
        using RequestClock clock = new();
        Credential credential = new();
        bool isGood = true;
        Renewed request = Renewal(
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
        request.End.Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The old token is lost, and then the try fails. That is a failed try like any other, and the next one follows.</summary>
    [Fact]
    public async Task JoinAsync_TryFailsAfterTheAnswerIsNeeded_IsTriedAgain()
    {
        using RequestClock clock = new();
        bool isGood = true;
        Credential credential = new() { InSend = () => isGood = false };
        credential.Fail();
        NoWait strategy = new();
        Renewed request = Renewal(credential, strategy, clock, TimeSpan.FromMinutes(4), isOptional: () => isGood);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        (request.End.Reason, credential.Asked).ShouldBe((RequestEndReason.Answered, 2));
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
    public async Task JoinAsync_AnswerIsNeededAndThereIsNoLimit_WaitsForItOrACancellation(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Credential credential = new();
        bool isGood = true;
        Renewed request = Renewal(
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
        (request.End.Reason, credential.Asked).ShouldBe(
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
    public async Task JoinAsync_AnswerThatIsNeededByThen_IsNotCutOff(int oldRunsOut, bool isCutOff)
    {
        using RequestClock clock = new();
        Credential credential = new();
        TimeSpan limit = TimeSpan.FromMinutes(10);
        Renewed request = Renewal(credential, new NoWait(), clock, TimeSpan.FromSeconds(oldRunsOut), limit);

        Task run = request.RunAsync();

        clock.Due.ShouldBe(isCutOff ? TimeSpan.FromSeconds(30) : limit);
        clock.Now = TimeSpan.FromSeconds(29);
        credential.Answer();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        (request.End.Reason, request.Answer).ShouldBe((RequestEndReason.Answered, "token"));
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
    public async Task JoinAsync_TokenBeforeALateTimer_CountsByWhenItCame(
        int? limit,
        int cameAt,
        RequestEndReasonOf reason,
        TryResultOf result
    )
    {
        using RequestClock clock = new();
        Credential credential = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(10) };
        Renewed request = Renewal(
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
        request.End.Reason.ToString().ShouldBe(reason.ToString());
        strategy.Results.Select(one => one.ToString()).ShouldBe([result.ToString()]);
        request.Answer.ShouldBe(reason is RequestEndReasonOf.Answered ? "token" : null);
    }

    /// <summary>The token has come, and the request goes on only much later. What counts is when it came.</summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public async Task JoinAsync_RequestThatGoesOnLate_CountsTheTokenByWhenItCame(int cameAt, bool counts)
    {
        using RequestClock clock = new();
        Credential credential = new();
        Renewed request = Renewal(credential, new NoWait(), clock, TimeSpan.FromMinutes(4));
        Task run = request.RunAsync();
        clock.Now = TimeSpan.FromSeconds(cameAt);
        clock.AfterNextLook = () => clock.Now = TimeSpan.FromSeconds(99);

        credential.Answer();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        RequestEnd end = request.End;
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
    public async Task JoinAsync_OldTokenRunsOutJustAfterTheCutOff_IsTriedForAgain()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Credential credential = new();
        NoWait strategy = new();
        Renewed request = Renewal(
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
    public async Task JoinAsync_StrategyThatTakesItsTime_TakesNothingFromTheTry()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(15) };
        TimeSpan limit = TimeSpan.FromSeconds(60);

        Renewed request = Renewal(new Credential(), strategy, clock, TimeSpan.FromMinutes(4), limit, program.Token);

        Task run = request.RunAsync();

        clock.Due.ShouldBe(TimeSpan.FromSeconds(45));
        await program.CancelAsync();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        // It is the program that has ended the try, and not the 30 seconds.
        request.End.Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>The strategy has taken its time. So the request's own limit comes before the 30 seconds are over, and ends it as always.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinAsync_OptionalTryThatHasToStop_EndsForThatReason(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(15) };
        Renewed request = Renewal(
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
        request.End.Reason.ShouldBe(isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp);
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
    public async Task JoinAsync_LimitNearTheEndOfAnOptionalTry_WhatIsOverFirstCounts(int limit, int now, bool hasFailed)
    {
        using RequestClock clock = new();
        NoWait strategy = new() { InWaitBefore = () => clock.Now = TimeSpan.FromSeconds(10) };
        Renewed request = Renewal(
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
        request.End.Reason.ShouldBe(now >= limit ? RequestEndReason.TimeIsUp : RequestEndReason.NotNeeded);
    }
}
