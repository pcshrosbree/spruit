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

        /// <summary>Runs before the outcome of a try is there.</summary>
        public Action<ISilence>? InSend { get; init; }

        public Task<bool> PrepareAsync(CancellationToken stop)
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
                    : new(new TryOutcome(RetryFailure.Busy, 503), "what came with it")
            );
        }
    }

    /// <summary>Grants no wait at all, and notes the numbers of the requests.</summary>
    private sealed class NoWait : IRetryStrategy
    {
        public HashSet<long> Numbers { get; } = [];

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

    [Fact]
    public async Task RunAsync_NothingToWaitFor_MakesNoTimerAndIsOverAtOnce()
    {
        using RequestClock clock = new();
        RequestRun<string> request = Request(new AtOnce(failures: 3), new NoWait(), clock);

        Task run = request.RunAsync();

        run.IsCompletedSuccessfully.ShouldBeTrue();
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().ShouldBe(new RequestEnd(RequestEndReason.Answered, TimeSpan.Zero, 4, RetryFailure.Busy));
        request.Answer.ShouldBe("whole");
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

        request.Take().Reason.ShouldBe(RequestEndReason.Cancelled);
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

        request.Take().Reason.ShouldBe(RequestEndReason.Cancelled);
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

        request.Take().Reason.ShouldBe((RequestEndReason)reason);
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
        request.Take().LastFailure.ShouldBe(RetryFailure.NoAnswer);
    }

    /// <summary>The end says that no answer came. So nothing of an earlier try stands beside it.</summary>
    [Theory]
    [InlineData(1, "what came with it")]
    [InlineData(2, null)]
    public async Task RunAsync_SilenceAfterAFailure_LeavesNothingOfTheEarlierTry(int tries, string? answer)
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

        RequestEnd end = request.Take();
        (end.Reason, end.Tries).ShouldBe((RequestEndReason.TimeIsUp, tries));
        end.LastFailure.ShouldBe(tries == 1 ? RetryFailure.Busy : RetryFailure.NoAnswer);
        request.Answer.ShouldBe(answer);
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
        request.Take().Reason.ShouldBe(RequestEndReason.TimeIsUp);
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
        request.Take().Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Results.ShouldBe(isInTry ? [TryResult.Abandoned] : []);
        (await isTold.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)).ShouldBeTrue();
        isOver.Set();
    }

    /// <summary>Work that never ends, and holds up whoever tells it to stop, or throws at them.</summary>
    private sealed class Stubborn(bool isInTry, bool throws, SemaphoreSlim isTold, ManualResetEventSlim isOver)
        : IRequestWork<string>
    {
        public bool HasToken => true;

        public Task<bool> PrepareAsync(CancellationToken stop) =>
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
        request.Take().Reason.ShouldBeOneOf(RequestEndReason.TimeIsUp, RequestEndReason.WaitTooLong);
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
