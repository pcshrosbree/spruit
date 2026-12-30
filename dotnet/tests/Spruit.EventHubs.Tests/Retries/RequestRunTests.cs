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

        /// <summary>There is not enough memory for a try.</summary>
        public bool LacksMemory { get; init; }

        /// <summary>Runs before the outcome of a try is there.</summary>
        public Action<ITryReport>? InSend { get; init; }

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

        public RequestEnd? NotPrepared => null;

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop)
        {
            InSend?.Invoke(report);
            Sent++;
            Sent.ShouldBeLessThan(MostTries);
            return Task.FromResult<TryAnswer<string>>(
                Sent > failures
                    ? new(new TryOutcome(null, LacksMemory: LacksMemory), "whole")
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
            InSend = report =>
            {
                if (clock.Now == TimeSpan.Zero)
                {
                    clock.Now = RequestWait.LongestSilence;
                    report.BeginAnew();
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
            InSend = report =>
            {
                if (++sent == 2)
                {
                    clock.Now += RequestWait.LongestSilence;
                    report.BeginAnew();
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_WorkThatDoesNotStop_IsNotWaitedFor(bool throws)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        using ManualResetEventSlim isOver = new();
        using SemaphoreSlim isTold = new(0);
        Stubborn storage = new(throws, isTold, isOver);
        NoWait strategy = new();
        RequestRun<string> request = Request(storage, strategy, clock, program: program.Token);
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        await program.CancelAsync();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        request.Take().End.Reason.ShouldBe(RequestEndReason.Cancelled);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
        (await isTold.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)).ShouldBeTrue();
        isOver.Set();
    }

    /// <summary>Its try never ends, and holds up whoever tells it to stop, or throws at them.</summary>
    private sealed class Stubborn(bool throws, SemaphoreSlim isTold, ManualResetEventSlim isOver) : IRequestWork<string>
    {
        public bool HasToken => true;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public RequestEnd? NotPrepared => null;

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop)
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
            return new TaskCompletionSource<TryAnswer<string>>().Task;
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

    /// <summary>Its try goes on until the test ends it.</summary>
#pragma warning disable VSTHRD003 // The test ends it, and needs no thread for that.
    private sealed class GoesOn : IRequestWork<string>
    {
        private readonly TaskCompletionSource _isStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<TryAnswer<string>> _sent = new();

        /// <summary>Is over when it hears that nobody waits for it any more.</summary>
        public Task IsStopped => _isStopped.Task;

        /// <summary>Whether each end of the try has counted.</summary>
        public List<bool> Over { get; } = [];

        /// <summary>What happens as the try is given up.</summary>
        public Action? AsItIsGivenUp { get; init; }

        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public void TryIsOver(bool counts)
        {
            Over.Add(counts);
            AsItIsGivenUp?.Invoke();
        }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop)
        {
            stop.Register(() => _isStopped.TrySetResult());
            return _sent.Task;
        }

        public void Fails(Exception exception) => _sent.SetException(exception);
    }
#pragma warning restore VSTHRD003

    /// <summary>Notes what each question and each end was about.</summary>
    private sealed class NotesQuestions : IRetryStrategy
    {
        public RetryContext? Granted { get; private set; }

        public RetryContext? OfTheEnd { get; private set; }

        public int Ends { get; private set; }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Granted = next;
            return TimeSpan.FromSeconds(1);
        }

        public bool MaySend(RetryContext next) => throw new InvalidOperationException("it is never asked");

        public void Ended(RetryContext what, TryResult result)
        {
            OfTheEnd = what;
            Ends++;
        }
    }

    /// <summary>The token is good before the wait and has to be fetched after it. That takes a second.</summary>
    private sealed class FetchesAfterAWait(Task<bool> fetched, Action onFetch) : IRequestWork<string>
    {
        public bool HasToken => false;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

#pragma warning disable VSTHRD003 // The test ends it.
        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop)
        {
            onFetch();
            return fetched;
        }
#pragma warning restore VSTHRD003

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
            throw new InvalidOperationException("nothing goes out");
    }

    /// <summary>
    /// The token is there after the wait, and then the clock fails. The strategy has not been asked whether the try may go out. So it hears of the end with
    /// what it was told when it granted the wait (decision 0093, point 16).
    /// </summary>
    [Fact]
    public async Task RunAsync_ClockFailsBehindTheTokenAfterAWait_EndedHasTheValuesOfTheLastQuestion()
    {
        using RequestClock clock = new();
        NotesQuestions strategy = new();
        TaskCompletionSource<bool> fetched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FetchesAfterAWait work = new(fetched.Task, () =>
        {
            clock.Now = TimeSpan.FromSeconds(2);
            clock.AfterNextLook = static () => throw new InvalidOperationException("the clock");
        });
        Task run = Request(work, strategy, clock, TimeSpan.FromMinutes(1)).RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Now = TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();

        fetched.SetResult(true);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );
        strategy.OfTheEnd.ShouldNotBeNull();
        strategy.OfTheEnd.ShouldBe(strategy.Granted);
        strategy.Ends.ShouldBe(1);
    }

    /// <summary>
    /// The limit or a cancellation ends the wait, and the try is over before the request looks. Then what it has brought counts. All happens while the timer is made, so the
    /// order is the same each time.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_TheWaitEndsFirstAndThenTheTry_TheAnswerCounts(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TaskCompletionSource<TryAnswer<string>> answer = new();
        Reports work = new(answer.Task);
        clock.OnTimer = () =>
        {
            if (isCancelled)
            {
#pragma warning disable VSTHRD103 // This is no async code.
                program.Cancel();
#pragma warning restore VSTHRD103
            }
            else
            {
                clock.Now = TimeSpan.FromSeconds(10);
                work.Report.ShouldNotBeNull().BeginAnew();
            }
            answer.SetResult(new TryAnswer<string>(new TryOutcome(null), "whole"));
        };
        NoWait strategy = new();
        RequestRun<string> request = Request(work, strategy, clock, TimeSpan.FromSeconds(10), program.Token);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        AnswerOf(request).ShouldBe("whole");
        strategy.Results.ShouldBe([TryResult.Answered]);
        work.Over.ShouldBe([true]);
    }

    /// <summary>Its try is a task of the test's. It keeps what the try would report to, and what the request has decided.</summary>
    private sealed class Reports(Task<TryAnswer<string>> answer) : IRequestWork<string>
    {
        public ITryReport? Report { get; private set; }

        public CancellationToken? Stop { get; private set; }

        public List<bool> Over { get; } = [];

        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public void TryIsOver(bool counts) => Over.Add(counts);

#pragma warning disable VSTHRD003 // The test ends it.
        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop)
        {
            Report = report;
            Stop = stop;
            return answer;
        }
#pragma warning restore VSTHRD003
    }

    /// <summary>The try's own task fails for lack of memory, which it should never do. Then the request ends with that, and gives the try up once.</summary>
    [Fact]
    public async Task RunAsync_TheTryItselfFailsForLackOfMemory_IsGivenUpOnce()
    {
        using RequestClock clock = new();
#pragma warning disable CA2201 // It stands in for the runtime's.
        Reports work = new(Task.FromException<TryAnswer<string>>(new OutOfMemoryException()));
#pragma warning restore CA2201
        NoWait strategy = new();
        RequestRun<string> request = Request(work, strategy, clock, TimeSpan.FromMinutes(1));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.LacksMemory);
        strategy.Results.ShouldBe([TryResult.Abandoned]);
        work.Over.ShouldBe([false]);
    }

    /// <summary>The timer for a wait can't be made. The try that the request would have waited for hears that nobody does.</summary>
    [Fact]
    public async Task RunAsync_TheWaitCannotBegin_TheTryIsToldToStop()
    {
        using RequestClock clock = new() { OnTimer = static () => throw new InvalidOperationException("the timer") };
        GoesOn work = new();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Request(work, new NoWait(), clock, TimeSpan.FromMinutes(1))
                .RunAsync()
                .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );

        await work.IsStopped.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
    }

    /// <summary>Its preparation is over at once.</summary>
    /// <param name="prepare">What happens in it, and whether there is a token then. It hears whether it comes after a wait, and what it was given.</param>
    /// <param name="why">Why there is none.</param>
    private sealed class Prepares(Func<bool, TimeSpan?, CancellationToken, bool> prepare, RequestEnd? why = null)
        : IRequestWork<string>
    {
        /// <summary>What happens as the request looks for the token after a wait.</summary>
        public Action? InHasToken { get; init; }

        public bool HasToken
        {
            get
            {
                InHasToken?.Invoke();
                return false;
            }
        }

        public RequestEnd? NotPrepared => why;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) =>
            Task.FromResult(prepare(false, left, stop));

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            Task.FromResult(prepare(true, left, stop));

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
            throw new InvalidOperationException("nothing goes out");
    }

    /// <summary>
    /// The program cancels just as the preparation ends well, or the limit ends then. The strategy isn't asked any more, and hears of the end if it had granted a wait.
    /// </summary>
    [Theory]
    [InlineData(false, "Cancelled")]
    [InlineData(true, "Cancelled")]
    [InlineData(false, "TimeIsUp")]
    [InlineData(true, "TimeIsUp")]
    public async Task RunAsync_IsOverAsThePreparationEndsWell_AsksNothingMore(bool isAfterTheWait, string reason)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TimeSpan limit = TimeSpan.FromMinutes(1);
        Prepares work = new(
            (afterAWait, _, _) =>
            {
                if (afterAWait == isAfterTheWait && reason is "Cancelled")
                {
                    program.Cancel();
                }
                else if (afterAWait == isAfterTheWait)
                {
                    clock.Now = limit;
                }
                return true;
            }
        );
        NotesQuestions strategy = new();
        RequestRun<string> request = Request(work, strategy, clock, limit, program.Token);
        Task run = request.RunAsync();
        if (isAfterTheWait)
        {
            clock.Now = TimeSpan.FromSeconds(1);
            clock.Fire().ShouldBeTrue();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ToString().ShouldBe(reason);
        (strategy.Granted is not null, strategy.Ends).ShouldBe((isAfterTheWait, isAfterTheWait ? 1 : 0));
    }

    /// <summary>The preparation ends by itself at the limit and at a cancellation. So it hears how much of the limit is left then, and gets the program's own cancellation.</summary>
    [Fact]
    public async Task RunAsync_Prepares_WithWhatIsLeftAndTheProgramsCancellation()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        List<(bool IsAfterAWait, TimeSpan? Left, bool IsTheProgramsOwn)> given = [];
        Prepares work = new(
            (afterAWait, left, stop) =>
            {
                given.Add((afterAWait, left, stop == program.Token));
                return !afterAWait;
            }
        )
        {
            InHasToken = () => clock.AfterNextLook = () => clock.Now += TimeSpan.FromSeconds(2),
        };
        RequestRun<string> request = Request(work, new NotesQuestions(), clock, TimeSpan.FromMinutes(1), program.Token);
        clock.Now = TimeSpan.FromSeconds(10);
        // Some time passes between the look whether the request goes on at all and the preparation: here, and after the wait too.
        clock.AfterNextLook = () => clock.Now += TimeSpan.FromSeconds(3);
        Task run = request.RunAsync();
        clock.Now = clock.Due.ShouldNotBeNull();
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        given.ShouldBe([(false, TimeSpan.FromSeconds(47), true), (true, TimeSpan.FromSeconds(44), true)]);
        request.Take().End.Reason.ShouldBe(RequestEndReason.NoToken);
    }

    /// <summary>
    /// The wait is over. Just as the request looks for its token, the limit ends, so that no time is left at all, or the program cancels. Nothing more is prepared.
    /// </summary>
    [Theory]
    [InlineData("TimeIsUp")]
    [InlineData("Cancelled")]
    public async Task RunAsync_IsOverRightAfterTheWait_PreparesNothing(string reason)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TimeSpan limit = TimeSpan.FromMinutes(1);
        List<bool> prepared = [];
        Prepares work = new(
            (afterAWait, _, _) =>
            {
                prepared.Add(afterAWait);
                return true;
            }
        )
        {
            InHasToken = () =>
            {
                if (reason is "Cancelled")
                {
                    program.Cancel();
                }
                else
                {
                    clock.Now = limit;
                }
            },
        };
        NotesQuestions strategy = new();
        RequestRun<string> request = Request(work, strategy, clock, limit, program.Token);
        Task run = request.RunAsync();
        clock.Now = TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        prepared.ShouldBe([false]);
        request.Take().End.Reason.ToString().ShouldBe(reason);
        strategy.Ends.ShouldBe(1);
    }

    /// <summary>
    /// The preparation after a wait brings nothing, and why it did is the end. What the strategy threw and a lack of memory count also if the limit has ended meanwhile, or if
    /// the program has cancelled (decision 0130, points 13 and 15). Without a reason, there was no token, also if the request looks only after its limit: the work has kept the time.
    /// </summary>
    [Theory]
    [InlineData("StrategyThrew", "the limit ends")]
    [InlineData("StrategyThrew", "the program cancels")]
    [InlineData("LacksMemory", "the limit ends")]
    [InlineData("LacksMemory", "the program cancels")]
    [InlineData("Cancelled", "nothing")]
    [InlineData("NoToken", "the limit ends")]
    public async Task RunAsync_NoTokenAfterAWaitAndAReason_ThatIsTheEnd(string reason, string meanwhile)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        TimeSpan limit = TimeSpan.FromMinutes(1);
        InvalidOperationException? thrown = reason is "StrategyThrew" ? new("the strategy's") : null;
        RequestEnd? why = reason is "NoToken"
            ? null
            : new RequestEnd(Enum.Parse<RequestEndReason>(reason), TimeSpan.Zero, 0, LastFailure: null, thrown);
        Prepares work = new(
            (afterAWait, _, _) =>
            {
                if (afterAWait && meanwhile is "the limit ends")
                {
                    clock.Now = limit;
                }
                if (afterAWait && meanwhile is "the program cancels")
                {
                    program.Cancel();
                }
                return !afterAWait;
            },
            why
        );
        NotesQuestions strategy = new();
        RequestRun<string> request = Request(work, strategy, clock, limit, program.Token);
        Task run = request.RunAsync();
        clock.Now = TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestEnd end = request.Take().End;
        (end.Reason.ToString(), end.Exception, strategy.Ends).ShouldBe((reason, thrown, 1));
    }

    /// <summary>The strategy threw during the look for a token, and then the clock fails. What came first counts (decision 0137, point 2).</summary>
    [Fact]
    public async Task RunAsync_ClockFailsAfterTheStrategyThrewForTheToken_TheProgramGetsWhatItThrew()
    {
        using RequestClock clock = new();
        InvalidOperationException thrown = new("the strategy's");
        RequestEnd why = new(RequestEndReason.StrategyThrew, TimeSpan.Zero, 0, LastFailure: null)
        {
            Exception = thrown,
        };
        Prepares work = new(
            (_, _, _) =>
            {
                clock.AfterNextLook = static () => throw new InvalidOperationException("the clock");
                return false;
            },
            why
        );
        RequestRun<string> request = Request(work, new NoWait(), clock, TimeSpan.FromMinutes(1));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestEnd end = request.Take().End;
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, thrown));
    }

    /// <summary>
    /// Each wait lasts as long as the strategy has granted: a very short one, one like the pause after a no, and one that is longer than storage may be silent. Nothing is
    /// asked of storage meanwhile, so no silence ends it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(40_000)]
    public async Task RunAsync_WaitIsGranted_LastsAsLongAsGranted(int milliseconds)
    {
        using RequestClock clock = new();
        TimeSpan granted = TimeSpan.FromMilliseconds(milliseconds);
        NoWait strategy = new() { Wait = granted };
        RequestRun<string> request = Request(new AtOnce(failures: 0), strategy, clock, TimeSpan.FromMinutes(5));
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        clock.Due.ShouldBe(granted);

        clock.Now = granted;
        clock.Fire().ShouldBeTrue();

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        AnswerOf(request).ShouldBe("whole");
        strategy.Results.ShouldBe([TryResult.Answered]);
    }

    /// <summary>
    /// The try is over and counts. Then something else fails, here the clock behind the strategy's last call. The try doesn't hear of its end again, and isn't told to
    /// stop.
    /// </summary>
    [Fact]
    public async Task RunAsync_SomethingFailsAfterTheTryIsOver_TheTryHearsOfItsEndOnce()
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("the clock");
        Reports work = new(Task.FromResult(new TryAnswer<string>(new TryOutcome(null), "whole")));
        NoWait strategy = new() { InEnded = () => clock.AfterNextLook = () => throw failure };

        (
            await Should.ThrowAsync<InvalidOperationException>(() =>
                Request(work, strategy, clock, TimeSpan.FromMinutes(1))
                    .RunAsync()
                    .WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
            )
        ).ShouldBeSameAs(failure);

        work.Over.ShouldBe([true]);
        work.Stop.ShouldNotBeNull().IsCancellationRequested.ShouldBeFalse();
        strategy.Results.ShouldBe([TryResult.Answered]);
    }

    /// <summary>The time of a wait that the strategy has granted is over. Its timer goes before the try begins to wait, and not only with the request.</summary>
    [Fact]
    public async Task RunAsync_AGrantedWaitIsOver_LetsGoOfItsTimerFirst()
    {
        using RequestClock clock = new();
        int over = 0;
        clock.OnTimerOver = () => over++;
        InvalidOperationException failure = new("made up");
        GoesOn work = new();
        Wait strategy = new() { InEnded = static () => { }, Time = TimeSpan.FromSeconds(1) };
        Task run = Request(work, strategy, clock).RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        over.ShouldBe(0);

        clock.Now += TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();
        // This timer is the try's.
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        over.ShouldBe(1);
        work.Fails(failure);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );
    }

    /// <summary>The try's own task fails during the wait, which no rule foresees. The wait's timer goes too, and what is left of the work hears that nobody waits.</summary>
    [Fact]
    public async Task RunAsync_TheTryFailsDuringTheWait_LetsGoOfTheTimerAndTellsTheWork()
    {
        using RequestClock clock = new();
        InvalidOperationException failure = new("made up");
        GoesOn work = new();
        Task run = Request(work, new NoWait(), clock, TimeSpan.FromMinutes(1)).RunAsync();
        clock.Due.ShouldNotBeNull();

        work.Fails(failure);

        (
            await Should.ThrowAsync<InvalidOperationException>(() =>
                run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
            )
        ).ShouldBeSameAs(failure);
        clock.Due.ShouldBeNull();
        await work.IsStopped.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
    }

    private static Exception MadeUp(string what) =>
#pragma warning disable CA2201 // It stands in for the runtime's.
        what is "a mistake" ? new InvalidOperationException(what) : new OutOfMemoryException(what);
#pragma warning restore CA2201

    /// <summary>
    /// The try's own task fails, and then so does what the work does as the try is given up. The try is told to stop all the same, and the timer goes. What failed first
    /// counts, but a lack of memory goes before a mistake (decision 0130, point 15), wherever it is.
    /// </summary>
    [Theory]
    [InlineData("a mistake", null)]
    [InlineData("a mistake", "a lack of memory")]
    [InlineData("a lack of memory", null)]
    [InlineData("a lack of memory", "a mistake")]
    public async Task RunAsync_GivingTheTryUpFails_ItIsToldToStopAndTheTimerGoes(string work, string? timer)
    {
        using RequestClock clock = new();
        InvalidOperationException first = new("the first");
        GoesOn goesOn = new() { AsItIsGivenUp = () => throw MadeUp(work) };
        RequestRun<string> request = Request(goesOn, new NoWait(), clock, TimeSpan.FromMinutes(1));
        Task run = request.RunAsync();
        clock.Due.ShouldNotBeNull();
        clock.OnTimerOver = timer is null ? null : () => throw MadeUp(timer);

        goesOn.Fails(first);

        if (work is "a mistake" && timer is null)
        {
            (
                await Should.ThrowAsync<InvalidOperationException>(() =>
                    run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
                )
            ).ShouldBeSameAs(first);
        }
        else
        {
            await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
            request.Take().End.Reason.ShouldBe(RequestEndReason.LacksMemory);
        }
        goesOn.Over.ShouldBe([false]);
        clock.Due.ShouldBeNull();
        await goesOn.IsStopped.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
    }

    /// <summary>Its preparation after a wait fails, as if memory were lacking.</summary>
    private sealed class FailsAfterAWait(Exception failure) : IRequestWork<string>
    {
        public bool HasToken => false;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            Task.FromException<bool>(failure);

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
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

    /// <summary>
    /// Storage has answered, and the run fails before the strategy hears of that. After a mistake, it hears of the answer. If memory was lacking, it hears that nothing
    /// came of the wait. What it throws then changes nothing, unless that is the lack of memory (decision 0130, points 13 and 15).
    /// </summary>
    [Theory]
    [InlineData("mistake", "nothing", "mistake", nameof(TryResult.Answered))]
    [InlineData("mistake", "mistake", "mistake", nameof(TryResult.Answered))]
    [InlineData("mistake", "lack", "lack in Ended", nameof(TryResult.Answered))]
    [InlineData("mistake", "lack inside", "lack in Ended", nameof(TryResult.Answered))]
    [InlineData("lack", "nothing", "lack", nameof(TryResult.Abandoned))]
    [InlineData("lack inside", "nothing", "lack", nameof(TryResult.Abandoned))]
    [InlineData("lack", "mistake", "lack", nameof(TryResult.Abandoned))]
    [InlineData("lack", "lack", "lack", nameof(TryResult.Abandoned))]
    public async Task RunAsync_FailsAfterTheAnswer_TheLackOfMemoryCountsAndIsTold(
        string first,
        string thrownInEnded,
        string heard,
        string told
    )
    {
        using RequestClock clock = new();
        Exception? failure = Made(first);
        Exception? another = Made(thrownInEnded);
        TaskCompletionSource<TryAnswer<string>> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NoWait strategy = new()
        {
            InEnded = () =>
            {
                clock.OnTimerOver = null;
                if (another is not null)
                {
                    throw another;
                }
            },
        };
        RequestRun<string> request = Request(new Later(answer.Task), strategy, clock, TimeSpan.FromMinutes(5));
        Task run = request.RunAsync();
        clock.OnTimerOver = () => throw failure!; // Each first failure is one.

        answer.SetResult(new TryAnswer<string>(new TryOutcome(null), "whole"));

        Exception? came = await Record.ExceptionAsync(() =>
            run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken)
        );
        came.ShouldBeSameAs(heard is "mistake" ? failure : null);
        if (heard is not "mistake")
        {
            RequestEnd end = request.Take().End;
            (end.Reason, end.Exception).ShouldBe(
                heard is "lack" ? (RequestEndReason.LacksMemory, null) : (RequestEndReason.StrategyThrew, another)
            );
        }
        strategy.Results.Select(static result => result.ToString()).ShouldBe([told]);

        static Exception? Made(string what)
        {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
            return what switch
            {
                "nothing" => null,
                "mistake" => new InvalidOperationException("made up"),
                "lack" => new OutOfMemoryException(),
                _ => new InvalidOperationException("made up", new OutOfMemoryException()),
            };
#pragma warning restore CA2201, MA0012
        }
    }

    /// <summary>Storage that answers when the test says so.</summary>
    private sealed class Later(Task<TryAnswer<string>> answer) : IRequestWork<string>
    {
        /// <summary>Runs when the request has decided about the try, before it notes that.</summary>
        public Action? InTryIsOver { get; init; }

        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public void TryIsOver(bool counts) => InTryIsOver?.Invoke();

#pragma warning disable VSTHRD003 // The test ends it, and needs no thread for that.
        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) => answer;
#pragma warning restore VSTHRD003
    }

    private static void ThrowLack()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
    }

    /// <summary>
    /// The try has ended for lack of memory. Whatever fails after that does not take its place: Spruit's own timer or clock, or the strategy when it hears of it. And
    /// the strategy hears of it once.
    /// </summary>
    [Theory]
    [InlineData("the timer")]
    [InlineData("the timer, and Ended throws")]
    [InlineData("the timer, and Ended lacks memory")]
    [InlineData("the clock after Ended")]
    [InlineData("the clock at the end")]
    [InlineData("the clock at once")]
    public async Task RunAsync_SomethingFailsAfterALackOfMemory_TheLackStays(string fails)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        void FailNext() => clock.AfterNextLook = static () => throw new InvalidOperationException("the clock");
        TaskCompletionSource<TryAnswer<string>> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Later work = new(answer.Task) { InTryIsOver = fails is "the clock at once" ? FailNext : null };
        NoWait strategy = new()
        {
            InEnded = () =>
            {
                clock.OnTimerOver = null;
                if (fails is "the clock after Ended")
                {
                    FailNext();
                }
                if (fails.EndsWith("Ended throws", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Ended");
                }
                if (fails.EndsWith("Ended lacks memory", StringComparison.Ordinal))
                {
                    ThrowLack();
                }
            },
        };
        RequestRun<string> request = Request(work, strategy, clock, TimeSpan.FromMinutes(5), program.Token);
        Task run = request.RunAsync();
        if (fails.StartsWith("the timer", StringComparison.Ordinal))
        {
            clock.OnTimerOver = static () => throw new InvalidOperationException("the timer");
        }

        answer.SetResult(new TryAnswer<string>(new TryOutcome(null, LacksMemory: true), "what came"));
        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        if (fails is "the clock at the end")
        {
            await program.CancelAsync();
            FailNext();
        }
        RequestResult<string> result = request.Take();
        (result.End.Reason, result.HasAnswer(out _)).ShouldBe((RequestEndReason.LacksMemory, false));
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>
    /// The strategy throws, and right after that Spruit's clock fails, or once the strategy has heard the end. The program gets what the strategy threw, since that came
    /// first.
    /// </summary>
    [Theory]
    [InlineData("WaitBefore", 0)]
    [InlineData("MaySend", 1)]
    [InlineData("MaySend, and Ended lacks memory", 1)]
    [InlineData("MaySend, and the clock again after Ended", 1)]
    [InlineData("Ended", 1)]
    public async Task RunAsync_ClockFailsAfterTheStrategyThrew_TheProgramGetsWhatItThrew(string call, int ended)
    {
        using RequestClock clock = new();
        InvalidOperationException thrown = new("the strategy's");
        void FailNext() => clock.AfterNextLook = static () => throw new InvalidOperationException("the clock");
        void Throw()
        {
            FailNext();
            throw thrown;
        }
        NoWait strategy = new()
        {
            InWaitBefore = call is "WaitBefore" ? Throw : null,
            InMaySend = call.StartsWith("MaySend", StringComparison.Ordinal) ? Throw : null,
            InEnded = call switch
            {
                "Ended" => Throw,
                "MaySend, and Ended lacks memory" => ThrowLack,
                "MaySend, and the clock again after Ended" => FailNext,
                _ => null,
            },
        };
        RequestRun<string> request = Request(new AtOnce(failures: 0), strategy, clock);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestEnd end = request.Take().End;
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, thrown));
        strategy.Results.Count.ShouldBe(ended);
    }

    /// <summary>The strategy throws, and then takes a minute to hear of the end. The end's time is that of the exception.</summary>
    [Fact]
    public async Task RunAsync_EndedTakesLongAfterTheStrategyThrew_TheTimeIsThatOfTheException()
    {
        using RequestClock clock = new();
        NoWait strategy = new()
        {
            InMaySend = () =>
            {
                clock.Now += TimeSpan.FromSeconds(2);
                throw new InvalidOperationException("the strategy's");
            },
            InEnded = () => clock.Now += TimeSpan.FromMinutes(1),
        };
        RequestRun<string> request = Request(new AtOnce(failures: 0), strategy, clock);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        strategy.Results.ShouldBe([TryResult.Abandoned]);
        request.Take().End.Elapsed.ShouldBe(TimeSpan.FromSeconds(2));
    }

    /// <summary>Memory was lacking for the try, and the program cancels or the limit is over before the request hears of that. What is there first counts.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_CancelledOrLateWhenALackOfMemoryIsThere_EndsWithTheLack(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        AtOnce work = new(failures: 0)
        {
            InSend = _ =>
            {
                if (isCancelled)
                {
#pragma warning disable VSTHRD103 // The work is no async code here.
                    program.Cancel();
#pragma warning restore VSTHRD103
                }
                else
                {
                    clock.Now += TimeSpan.FromMinutes(6);
                }
            },
            LacksMemory = true,
        };
        RequestRun<string> request = Request(work, new NoWait(), clock, TimeSpan.FromMinutes(5), program.Token);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        request.Take().End.Reason.ShouldBe(RequestEndReason.LacksMemory);
    }

    /// <summary>
    /// Memory was lacking when the token was fetched after a wait. That is what ends the request, and the strategy hears that nothing came of the wait. A lack of
    /// memory in `Ended` is only the second one.
    /// </summary>
    [Fact]
    public async Task RunAsync_LackOfMemoryForTheTokenAfterAWait_StaysTheFirst()
    {
        using RequestClock clock = new();
        NoWait strategy = new() { InEnded = ThrowLack };
        RequestRun<string> request = Request(new LacksItAfterAWait(), strategy, clock);

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestEnd end = request.Take().End;
        (end.Reason, end.Exception, end.Tries).ShouldBe((RequestEndReason.LacksMemory, null, 0));
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>There is a token before the wait. After it, there is not enough memory to get the next one.</summary>
    private sealed class LacksItAfterAWait : IRequestWork<string>
    {
        public bool HasToken => false;

        public RequestEnd? NotPrepared => new(RequestEndReason.LacksMemory, TimeSpan.Zero, 0, LastFailure: null);

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(false);

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
            throw new InvalidOperationException("nothing goes out without a token");
    }

    /// <summary>Memory is lacking for the timer of the wait. Then the wait can't be let go of either, by a mistake. The lack of memory stays.</summary>
    [Fact]
    public async Task RunAsync_LackOfMemoryForTheTimerAndThenAMistake_TheLackStays()
    {
        using RequestClock clock = new();
        clock.OnTimer = ThrowLack;
        NoWait strategy = new();
        int over = 0;
        Later work = new(new TaskCompletionSource<TryAnswer<string>>().Task)
        {
            InTryIsOver = () =>
            {
                over++;
                clock.AfterNextLook = static () => throw new InvalidOperationException("the clock");
            },
        };
        RequestRun<string> request = Request(work, strategy, clock, TimeSpan.FromMinutes(5));

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        (request.Take().End.Reason, over).ShouldBe((RequestEndReason.LacksMemory, 1));
        strategy.Results.ShouldBe([TryResult.Abandoned]);
    }

    /// <summary>What the try has left stays for the error, and is no answer.</summary>
    [Fact]
    public async Task Take_LackOfMemoryInTheTry_IsNoAnswer()
    {
        using RequestClock clock = new();
        NoWait strategy = new();
        RequestRun<string> request = Request(
            new Later(Task.FromResult(new TryAnswer<string>(new TryOutcome(null, LacksMemory: true), "what came"))),
            strategy,
            clock
        );

        await request.RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        RequestResult<string> result = request.Take();
        (result.End.Reason, result.HasAnswer(out _), result.LastFailed).ShouldBe(
            (RequestEndReason.LacksMemory, false, "what came")
        );
        strategy.Results.ShouldBe([TryResult.Abandoned]);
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
        /// <summary>It has one before the first question, and none after the wait.</summary>
        public bool HasOneBefore { get; init; }

        public bool HasToken => false;

        public RequestEnd? NotPrepared =>
            why is { } reason ? new RequestEnd(reason, TimeSpan.Zero, 0, LastFailure: null) : null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(HasOneBefore);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(false);

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) =>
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

    /// <summary>Work that notes when the request has decided about a try.</summary>
    private sealed class Noted(List<string> seen, Func<int, CancellationToken, Task<TryAnswer<string>>> send)
        : IRequestWork<string>
    {
        private int _sent;

        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            seen.Add("prepared");
            return Task.FromResult(true);
        }

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public Task<TryAnswer<string>> SendAsync(ITryReport report, CancellationToken stop) => send(++_sent, stop);

        public void TryIsOver(bool counts) => seen.Add(counts ? "counts" : "given up");
    }

    private static readonly TryAnswer<string> s_good = new(new TryOutcome(null), "whole");
    private static readonly TryAnswer<string> s_brokeOff = new(new TryOutcome(RetryFailure.BrokenOff));

    /// <summary>The work hears of each decision before the strategy does, and so before all that follows from it.</summary>
    [Fact]
    public async Task RunAsync_TryIsAnsweredOrFails_TheWorkHearsItBeforeTheStrategy()
    {
        using RequestClock clock = new();
        List<string> seen = [];
        NoWait strategy = new() { InEnded = () => seen.Add("ended") };
        Noted work = new(seen, (number, _) => Task.FromResult(number == 1 ? s_brokeOff : s_good));

        await Request(work, strategy, clock).RunAsync().WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        seen.ShouldBe(["prepared", "counts", "ended", "prepared", "counts", "ended"]);
    }

    /// <summary>Work whose first try ends when the test says so. The second is good at once.</summary>
    private static Noted LateAtFirst(List<string> seen, Task<TryAnswer<string>> first) =>
#pragma warning disable VSTHRD003 // No work stands behind this task that could need the test's thread.
        new(seen, (number, _) => number == 1 ? first : Task.FromResult(s_good));
#pragma warning restore VSTHRD003

    public enum GivesUp
    {
        Silence,
        Limit,
        Cancellation,
    }

    /// <summary>The try is still under way when the request gives it up. Its answer comes after all.</summary>
    [Theory]
    [InlineData(GivesUp.Silence)]
    [InlineData(GivesUp.Limit)]
    [InlineData(GivesUp.Cancellation)]
    public async Task RunAsync_TryIsGivenUp_TheWorkHearsItBeforeTheStrategyAndOnce(GivesUp why)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        List<string> seen = [];
        TaskCompletionSource<TryAnswer<string>> late = new();
        NoWait strategy = new() { InEnded = () => seen.Add("ended") };
        Noted work = LateAtFirst(seen, late.Task);
        TimeSpan? limit = why is GivesUp.Limit ? TimeSpan.FromSeconds(10) : null;
        RequestRun<string> request = Request(work, strategy, clock, limit, program.Token);
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();

        if (why is GivesUp.Cancellation)
        {
            await program.CancelAsync();
        }
        else
        {
            clock.Now = limit ?? RequestWait.LongestSilence;
            clock.Fire().ShouldBeTrue();
        }

        await run.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);
        late.SetResult(s_good);
        seen.ShouldBe(
            why is GivesUp.Silence
                ? ["prepared", "given up", "ended", "prepared", "counts", "ended"]
                : ["prepared", "given up", "ended"]
        );
    }

    /// <summary>The answer is there before anybody has acted on the limit or the cancellation. So it counts (decision 0093, point 8).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_AnswerIsThereBeforeTheEndIsActedOn_TheTryCounts(bool isLimit)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        List<string> seen = [];
        Noted work = new(seen, (_, _) =>
        {
            if (isLimit)
            {
                clock.Now = TimeSpan.FromSeconds(11);
            }
            else
            {
#pragma warning disable CA1849, VSTHRD103, MA0042 // It has to have happened when the answer comes.
                program.Cancel();
#pragma warning restore CA1849, VSTHRD103, MA0042
            }
            return Task.FromResult(s_good);
        });

        await Request(work, new NoWait(), clock, isLimit ? TimeSpan.FromSeconds(10) : null, program.Token)
            .RunAsync()
            .WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

        seen.ShouldBe(["prepared", "counts"]);
    }

    /// <summary>Memory can be lacking for the timer. The try goes on then, and hears that nobody waits for it. That comes before the strategy hears of it.</summary>
    [Fact]
    public async Task RunAsync_TimerForATryCannotBeMade_TheTryIsClosedAndToldToStop()
    {
        using RequestClock clock = new() { OnTimer = () => throw new TimeZoneNotFoundException() };
        List<string> seen = [];
        CancellationToken stops = default;
        TaskCompletionSource<TryAnswer<string>> never = new();
        NoWait strategy = new()
        {
            InEnded = () => seen.Add(stops.IsCancellationRequested ? "ended, told to stop" : "ended"),
        };
        Noted work = Hears(seen, never.Task, stop => stops = stop);

        await Should.ThrowAsync<TimeZoneNotFoundException>(() => Request(work, strategy, clock).RunAsync());

        seen.ShouldBe(["prepared", "given up", "ended, told to stop"]);
    }

    /// <summary>
    /// Sending never fails by its contract, but memory can be lacking anywhere. The exception comes out as it is, and what the try has begun hears that nobody waits for it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_SendingFails_TheTryIsClosedAndToldToStop(bool atOnce)
    {
        using RequestClock clock = new();
        List<string> seen = [];
        CancellationToken stops = default;
        TimeZoneNotFoundException failure = new();
        NoWait strategy = new()
        {
            InEnded = () => seen.Add(stops.IsCancellationRequested ? "ended, told to stop" : "ended"),
        };
        Noted work = FailsToSend(seen, failure, atOnce, stop => stops = stop);

        TimeZoneNotFoundException thrown = await Should.ThrowAsync<TimeZoneNotFoundException>(() =>
            Request(work, strategy, clock).RunAsync()
        );

        thrown.ShouldBeSameAs(failure);
        seen.ShouldBe(["prepared", "given up", "ended, told to stop"]);
    }

    /// <summary>Work whose try throws at once, or whose task fails. It hands out its signal to stop first.</summary>
    private static Noted FailsToSend(
        List<string> seen,
        Exception failure,
        bool atOnce,
        Action<CancellationToken> hears
    ) => new(seen, (_, stop) =>
        {
            hears(stop);
            return atOnce ? throw failure : Task.FromException<TryAnswer<string>>(failure);
        });

    /// <summary>Work whose try never ends by itself, and that hands out its signal to stop.</summary>
    private static Noted Hears(List<string> seen, Task<TryAnswer<string>> comes, Action<CancellationToken> hears) =>
        new(seen, (_, stop) =>
        {
            hears(stop);
#pragma warning disable VSTHRD003 // No work stands behind this task that could need the test's thread.
            return comes;
#pragma warning restore VSTHRD003
        });
}
