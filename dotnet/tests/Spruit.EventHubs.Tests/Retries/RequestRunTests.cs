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

        /// <summary>How many of these were after a wait.</summary>
        public int PreparedAfterWait { get; private set; }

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

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop)
        {
            PreparedAfterWait++;
            return PrepareAsync(left, stop);
        }

        public bool KeepsTime => false;

        public RequestEnd? NotPrepared => null;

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

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public bool KeepsTime => false;

        public RequestEnd? NotPrepared => null;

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

    /// <summary>After a wait, a token with little time left is enough (decision 0107, point 6). So the work has to know which of the two it is.</summary>
    [Fact]
    public async Task RunAsync_TokenIsGoneAfterAWait_PreparesAsAfterAWait()
    {
        using RequestClock clock = new();
        AtOnce work = new(failures: 0) { IsTokenGood = false };

        await Request(work, new NoWait(), clock)
            .RunAsync()
            .WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        (work.Prepared, work.PreparedAfterWait).ShouldBe((2, 1));
    }

    /// <summary>Its preparation after a wait fails, as if memory were lacking.</summary>
    private sealed class FailsAfterAWait(Exception failure) : IRequestWork<string>
    {
        public bool HasToken => false;

        public bool KeepsTime => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            Task.FromException<bool>(failure);

        public Task<TryAnswer<string>> SendAsync(ISilence silence, CancellationToken stop) =>
            throw new InvalidOperationException("nothing goes out without a token");
    }

    /// <summary>Whoever waits hears the failure, and the strategy hears that nothing came of the wait. What it throws then hides nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_TokenAfterAWaitFailsUnforeseen_TheStrategyHearsTheEnd(bool throws)
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        NoWait strategy = new()
        {
            InEnded = () =>
            {
                if (throws)
                {
                    throw new InvalidOperationException("another one");
                }
            },
        };

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(new FailsAfterAWait(failure), strategy, clock)
                .RunAsync()
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        heard.ShouldBeSameAs(failure);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>The same if Spruit fails right after the strategy has granted the wait, and right after the look at the token.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_NextLookAtTheClockFails_TheStrategyHearsTheEnd(bool isAfterTheGrant)
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        void Fail() => clock.AfterNextLook = () => throw failure;
        NoWait strategy = new() { InWaitBefore = isAfterTheGrant ? Fail : null };
        AtOnce work = new(failures: 0) { InHasToken = isAfterTheGrant ? null : Fail };

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(work, strategy, clock).RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        heard.ShouldBeSameAs(failure);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
        work.Sent.ShouldBe(0);
    }

    /// <summary>Spruit fails right after the strategy has heard of the end. It does not hear of it again.</summary>
    [Fact]
    public async Task RunAsync_FailsAfterEnded_TheStrategyHearsTheEndOnce()
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        NoWait strategy = new() { InEnded = () => clock.AfterNextLook = () => throw failure };

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(new AtOnce(failures: 0), strategy, clock)
                .RunAsync()
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        heard.ShouldBeSameAs(failure);
        strategy.Results.ShouldBe([TryResult.Answered]);
    }

    /// <summary>The same if already the wait fails, since its timer cannot be made.</summary>
    [Fact]
    public async Task RunAsync_WaitItselfFails_TheStrategyHearsTheEnd()
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        clock.OnTimer = () => throw failure;
        int ended = 0;
        Wait strategy = new() { InEnded = () => ended++, Time = TimeSpan.FromSeconds(1) };

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(new AtOnce(failures: 0), strategy, clock)
                .RunAsync()
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        (heard, ended).ShouldBe((failure, 1));
    }

    /// <summary>The same if already the look at the token fails.</summary>
    [Fact]
    public async Task RunAsync_LookAtTheTokenFails_TheStrategyHearsTheEnd()
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        NoWait strategy = new();

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(new AtOnce(failures: 0) { InHasToken = () => throw failure }, strategy, clock)
                .RunAsync()
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        heard.ShouldBeSameAs(failure);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>Work that gets no token, and says why.</summary>
    private sealed class NoToken(RequestEndReason? why) : IRequestWork<string>
    {
        public bool HasToken => false;

        public bool KeepsTime => true;

        public RequestEnd? NotPrepared =>
            why is { } reason ? new RequestEnd(reason, TimeSpan.Zero, 0, LastFailure: null) : null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(false);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(false);

        public Task<TryAnswer<string>> SendAsync(ISilence silence, CancellationToken stop) =>
            throw new InvalidOperationException("nothing goes out without a token");
    }

    /// <summary>
    /// The strategy has granted a wait for the token that is longer than the request's own time. So the request ends as when its limit is over, at once,
    /// and not for want of a token (ITEM-24). By the clock, there is time left.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_WaitForTheTokenIsTooLong_EndsAsByTheLimit(bool isTooLong)
    {
        using RequestClock clock = new();
        NoToken work = new(isTooLong ? RequestEndReason.WaitTooLong : null);
        RequestRun<string> request = Request(work, new NoWait(), clock, TimeSpan.FromMinutes(5));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(isTooLong ? RequestEndReason.TimeIsUp : RequestEndReason.NoToken);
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
