using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

#pragma warning disable VSTHRD003, MA0134, IDISP013 // The tests end the tasks themselves, and none of them needs a thread of the test's. Some are looked at and never end.
/// <summary>How a fetch that several requests share runs: its waits, its threads, and who hears what.</summary>
public sealed class SharedFetchTests : IDisposable
{
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);
    private readonly RequestClock _clock = new();
    private readonly Work _work = new();
    private readonly Strategy _strategy = new();
    private readonly StorageMemory _hub = new();
    private readonly SharedFetch<string> _fetch;

    public SharedFetchTests()
    {
        _hub.TokenCame();
        _fetch = new SharedFetch<string>(RequestKind.GetToken, _work, _strategy, _hub, _clock);
    }

    public void Dispose() => _clock.Dispose();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private Task<SharedEnd<string>?> JoinAsync(double? seconds = null, CancellationToken? stop = null) =>
        _fetch.JoinAsync(
            () => _work.IsOptional ? FetchNeed.Optional : FetchNeed.ForGood,
            () => seconds is { } time ? Seconds(time) : null,
            stop ?? Cancel
        );

    private static async Task<SharedEnd<string>> EndOfAsync(Task<SharedEnd<string>?> joined)
    {
        SharedEnd<string>? end = await joined.WaitAsync(s_longEnough, Cancel);
        return end.ShouldNotBeNull();
    }

    private static async Task<RequestEndReason> ReasonOfAsync(Task<SharedEnd<string>?> joined) =>
        (await EndOfAsync(joined)).End.Reason;

    [Fact]
    public async Task JoinAsync_SeveralRequests_ShareOneFetch()
    {
        Task<SharedEnd<string>?> first = JoinAsync(60);
        Task<SharedEnd<string>?> second = JoinAsync(10);
        (first.IsCompleted, second.IsCompleted, _work.Calls.Count).ShouldBe((false, false, 1));

        _work.Calls[0].Answer("token");

        (await EndOfAsync(first)).Answer.ShouldBe("token");
        (await EndOfAsync(second)).Answer.ShouldBe("token");
        _work.Came.ShouldBe([("token", true)]);
        _strategy.Heard.ShouldBe(["WaitBefore", "MaySend", "Ended Answered"]);
    }

    /// <summary>
    /// The first request's time is over during the pause after a no, and its timer is late. The next request sees that, and goes on with a fetch of its own
    /// or with none. The first one hears of its end all the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinAsync_NextOneFindsTheFirstOnesTimeOver_TheFirstOneHearsIt(bool needsOne)
    {
        _strategy.Yes = false;
        Task<SharedEnd<string>?> first = JoinAsync(0.05);
        (await _clock.WaitsAnewAsync(first)).ShouldBeTrue();
        _clock.Now = Seconds(0.05);
        _strategy.Yes = true;

        Task<SharedEnd<string>?> next = needsOne
            ? JoinAsync(60)
            : _fetch.JoinAsync(() => FetchNeed.None, () => null, Cancel);

        (await ReasonOfAsync(first)).ShouldBe(RequestEndReason.TimeIsUp);
        if (needsOne)
        {
            _work.Calls.Count.ShouldBe(1);
            _work.Calls[0].Answer("token");
        }
        (await next.WaitAsync(s_longEnough, Cancel) is not null).ShouldBe(needsOne);
    }

    /// <summary>The token comes in time, and the timer of the thirty seconds fires before the fetch has gone on. What came first counts.</summary>
    [Fact]
    public async Task JoinAsync_TokenJustBeforeTheTimer_Counts()
    {
        _work.IsOptional = true;
        Task<SharedEnd<string>?> joined = JoinAsync();
        Action timer = _clock.TimerOfNow();
        _clock.Now = Seconds(29);
        // On a thread without a context, whatever follows from the answer at once has happened when the timer fires.
        await Task.Run(
            () =>
            {
                _work.Calls[0].Answer("token");
                _clock.Now = Seconds(30);
                timer();
            },
            Cancel
        );

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.Answered);
        _work.Failures.ShouldBe(0);
    }

    /// <summary>
    /// An exception on a timer's thread ends the whole program. What a step itself needs is caught, and all who wait hear it. So nothing outside of
    /// that may need memory. A timer that is early shows it, since the step has nothing to do then.
    /// </summary>
    [Fact]
    public void JoinAsync_TimerIsEarly_NeedsNoMemory() =>
        LeastMemory(() =>
            {
                BareClock clock = new();
                Task<SharedEnd<string>?> joined = NewFetch(new Strategy(), clock)
                    .JoinAsync(() => FetchNeed.ForGood, () => Seconds(60), Cancel);
                clock.Now = Seconds(30);

                long needed = MemoryFor(() => clock.Callback!(clock.State));

                joined.IsCompleted.ShouldBeFalse();
                return needed;
            })
            .ShouldBe(0);

    /// <summary>A program can cancel by a timer too. While the strategy is asked, the step only takes note of it.</summary>
    [Fact]
    public void JoinAsync_IsCancelled_NeedsNoMemoryForIt() =>
        LeastMemory(() =>
            {
                long needed = 0;
                using CancellationTokenSource stop = new();
                Strategy strategy = new() { OnWaitBefore = () => needed = MemoryFor(stop.Cancel) };
                Task<SharedEnd<string>?> joined = NewFetch(strategy, new BareClock())
                    .JoinAsync(() => FetchNeed.ForGood, () => null, stop.Token);

                SpinWait.SpinUntil(() => joined.IsCompleted, s_longEnough).ShouldBeTrue();
                strategy.Heard.ShouldBe(["WaitBefore", "Ended Abandoned"]);
                return needed;
            })
            .ShouldBe(0);

    private static SharedFetch<string> NewFetch(Strategy strategy, TimeProvider clock) =>
        new(RequestKind.GetToken, new Work(), strategy, new StorageMemory(), clock);

    /// <summary>What it needs in each round. The runtime can need some for itself in a single one, on whichever thread.</summary>
    private static long LeastMemory(Func<long> round) => Enumerable.Range(0, 20).Min(_ => round());

    private static long MemoryFor(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>A clock that needs no memory while it is asked, and hands out the last timer's callback.</summary>
    private sealed class BareClock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public TimerCallback? Callback { get; private set; }

        public object? State { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (Callback, State) = (callback, state);
            return new BareTimer();
        }

        private sealed class BareTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private Task<SharedEnd<string>?> BackgroundAsync() =>
        _fetch.JoinAsync(() => FetchNeed.InBackground, () => null, Cancel);

    /// <summary>Nobody has an old token, so another request would need the fetch for good. The background's is cut off all the same.</summary>
    [Fact]
    public async Task JoinAsync_InBackgroundAlone_IsCutOffAfterThirtySeconds()
    {
        Task<SharedEnd<string>?> background = BackgroundAsync();
        _clock.Due.ShouldBe(Seconds(30));
        _clock.Now = Seconds(30);

        _clock.Fire();

        (await ReasonOfAsync(background)).ShouldBe(RequestEndReason.NotNeeded);
        await _strategy.HasHeardAsync("Ended Failed");
        await EndsAsync(1);
        _work.Failures.ShouldBe(1);
        _work.Ends.ShouldBe([null]);
    }

    /// <summary>
    /// A request takes the fetch over and then leaves. The background has gone before, so nobody is left, and the work still hears that the fetch is over.
    /// </summary>
    [Fact]
    public async Task JoinAsync_TakenOverFromTheBackgroundAndCancelled_EndsAndTheWorkHearsIt()
    {
        using CancellationTokenSource stop = new();
        Task<SharedEnd<string>?> background = BackgroundAsync();
        Task<SharedEnd<string>?> taker = JoinAsync(60, stop.Token);
        (await ReasonOfAsync(background)).ShouldBe(RequestEndReason.NotNeeded);
        _clock.Now = Seconds(31);
        taker.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        (await ReasonOfAsync(taker)).ShouldBe(RequestEndReason.Cancelled);
        await _strategy.HasHeardAsync("Ended Abandoned");
        await EndsAsync(1);
        (_work.Calls.Count, _work.Failures).ShouldBe((1, 0));
        _work.Ends.ShouldBe([null]);
    }

    /// <summary>The strategy holds the background back, so no attempt goes out and none can fail. The work hears of the end all the same.</summary>
    [Fact]
    public async Task JoinAsync_StrategyHoldsTheBackgroundBack_TheWorkHearsTheEnd()
    {
        _strategy.Wait = Seconds(5);

        (await ReasonOfAsync(BackgroundAsync())).ShouldBe(RequestEndReason.NotNeeded);

        await EndsAsync(1);
        (_work.Calls.Count, _work.Failures).ShouldBe((0, 0));
        _work.Ends.ShouldBe([null]);
    }

    /// <summary>The work hears what the strategy threw, or why the fetch failed by itself, and hears it once.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinAsync_FetchEndsByAnException_TheWorkHearsWhich(bool isTheStrategys)
    {
        InvalidOperationException failure = new("made up");
        if (isTheStrategys)
        {
            _strategy.OnEnded = () => throw failure;
        }
        else
        {
            _work.FailsAtOnce = failure;
        }
        Task<SharedEnd<string>?> joined = JoinAsync(60);
        if (isTheStrategys)
        {
            _work.Calls[0].Answer("token");
            (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.StrategyThrew);
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(joined));
        }

        await EndsAsync(1);
        _work.Ends.ShouldBe([failure]);
    }

    /// <summary>The loop can still be on its way there, on another thread.</summary>
    private async Task EndsAsync(int count)
    {
        SpinWait.SpinUntil(() => _work.Ends.Count >= count, s_longEnough).ShouldBeTrue();
        await Task.Yield();
    }

    /// <summary>Another request has brought it between this one's look and its joining.</summary>
    [Fact]
    public async Task JoinAsync_NeedsNothingByThen_FetchesNothing()
    {
        (
            await _fetch.JoinAsync(() => FetchNeed.None, () => null, Cancel).WaitAsync(s_longEnough, Cancel)
        ).ShouldBeNull();

        _strategy.Heard.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(30.0001, true)]
    public void JoinAsync_LittleTimeForARenewal_GoesOnWithTheOldOne(double seconds, bool joins)
    {
        _work.IsOptional = true;

        Task<SharedEnd<string>?> joined = JoinAsync(seconds);

        (joined.IsCompleted, _work.Calls.Count).ShouldBe((!joins, joins ? 1 : 0));
    }

    [Fact]
    public async Task JoinAsync_LimitEnds_OnlyThatRequestGoes()
    {
        Task<SharedEnd<string>?> little = JoinAsync(10);
        Task<SharedEnd<string>?> much = JoinAsync(60);
        _clock.Due.ShouldBe(Seconds(10));

        _clock.Now = Seconds(10);
        _clock.Fire().ShouldBeFalse(); // It goes on for the other one.

        (await EndOfAsync(little)).End.ShouldBe(new MemberEnd(RequestEndReason.TimeIsUp, Seconds(10)));
        (much.IsCompleted, _clock.Due).ShouldBe((false, Seconds(60)));
        _work.Calls[0].Answer("token");
        (await ReasonOfAsync(much)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>One that comes later can have less time than all others. The timer is set for it.</summary>
    [Fact]
    public void JoinAsync_WithLessTimeThanTheOthers_IsWokenAtItsLimit()
    {
        _ = JoinAsync(60);
        _clock.Now = Seconds(5);

        _ = JoinAsync(10);

        _clock.Due.ShouldBe(Seconds(15));
    }

    [Fact]
    public async Task JoinAsync_CancelledBefore_AsksNobody()
    {
        using CancellationTokenSource stop = new();
        await stop.CancelAsync();

        (await ReasonOfAsync(JoinAsync(60, stop.Token))).ShouldBe(RequestEndReason.Cancelled);

        (_strategy.Heard.Count, _work.Calls.Count).ShouldBe((0, 0));
    }

    /// <summary>The credential is asked to stop. The strategy hears of it, but not from the thread that cancels: that is the program's.</summary>
    [Fact]
    public async Task JoinAsync_TheLastOneIsCancelled_EndsTheFetchElsewhere()
    {
        using CancellationTokenSource stop = new();
        Task<SharedEnd<string>?> joined = JoinAsync(60, stop.Token);
        int own = Environment.CurrentManagedThreadId;
        bool isCancelling = true;
        bool wasInside = false;
        _strategy.OnEnded = () =>
            wasInside = Volatile.Read(ref isCancelling) && Environment.CurrentManagedThreadId == own;

#pragma warning disable VSTHRD103, CA1849, S6966 // A program can cancel in this way, and then runs all callbacks on its own thread.
        stop.Cancel();
#pragma warning restore VSTHRD103, CA1849, S6966
        Volatile.Write(ref isCancelling, false);

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.Cancelled);
        await _strategy.HasHeardAsync("Ended Abandoned");
        await _work.Calls[0].IsStoppedAsync();
        wasInside.ShouldBeFalse();
    }

    /// <summary>The first fetch lost its last request, and a second one is under way. What the first one still brings is nobody's.</summary>
    [Fact]
    public async Task JoinAsync_AnOldFetchBringsATokenLater_ItIsNotHeld()
    {
        using CancellationTokenSource stop = new();
        Task<SharedEnd<string>?> old = JoinAsync(60, stop.Token);
        await stop.CancelAsync();
        (await ReasonOfAsync(old)).ShouldBe(RequestEndReason.Cancelled);
        Task<SharedEnd<string>?> next = JoinAsync(60);
        _work.Calls.Count.ShouldBe(2);

        // On a thread without a context, the fetch has dealt with it when this returns.
        await Task.Run(() => _work.Calls[0].Answer("old"), Cancel);
        _work.Came.ShouldBeEmpty();
        _work.Calls[1].Answer("new");

        (await EndOfAsync(next)).Answer.ShouldBe("new");
        _work.Came.ShouldBe([("new", true)]);
    }

    [Fact]
    public async Task JoinAsync_StrategyThrows_AllHearTheSameException()
    {
        InvalidOperationException failure = new("made up");
        Task<SharedEnd<string>?>? second = null;
        _strategy.OnMaySend = () =>
        {
            second = JoinAsync(60);
            throw failure;
        };

        Task<SharedEnd<string>?> first = JoinAsync(60);

        foreach (Task<SharedEnd<string>?> joined in new[] { first, second.ShouldNotBeNull() })
        {
            MemberEnd end = (await EndOfAsync(joined)).End;
            (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, failure));
        }
        _strategy.Heard.ShouldBe(["WaitBefore", "MaySend", "Ended Abandoned"]);
    }

    /// <summary>Whoever holds it has to know: the pause can begin all the same.</summary>
    [Fact]
    public async Task JoinAsync_EndedThrowsAfterAToken_NobodyUsesIt()
    {
        _strategy.OnEnded = () => throw new InvalidOperationException("made up");
        Task<SharedEnd<string>?> joined = JoinAsync(60);

        _work.Calls[0].Answer("token");

        SharedEnd<string> end = await EndOfAsync(joined);
        (end.End.Reason, end.Answer).ShouldBe((RequestEndReason.StrategyThrew, null));
        _work.Came.ShouldBe([("token", false)]);
    }

    /// <summary>
    /// The old token was lost during the attempt, and seems good again later, for example since somebody has set the clock back. The fetch is needed all the
    /// same from then on, so a failure is followed by another try.
    /// </summary>
    [Fact]
    public async Task JoinAsync_OldTokenSeemsGoodAgain_StaysNeeded()
    {
        _work.IsOptional = true;
        Task<SharedEnd<string>?> first = JoinAsync();
        _work.IsOptional = false;
        Task<SharedEnd<string>?> second = JoinAsync();
        _work.IsOptional = true;
        TaskCompletionSource calledAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.OnSend = calledAgain.SetResult;

        _work.Calls[0].GiveNone();

        await calledAgain.Task.WaitAsync(s_longEnough, Cancel);
        _work.Calls[1].Answer("token");
        (await ReasonOfAsync(first)).ShouldBe(RequestEndReason.Answered);
        (await ReasonOfAsync(second)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>Whatever the program does after its request does not run inside its own <c>Cancel</c>.</summary>
    [Fact]
    public async Task JoinAsync_IsCancelled_GoesOnOnAnotherThread()
    {
        using CancellationTokenSource stop = new();
        int canceller = 0;
        Task<bool> isInside = JoinAsync(60, stop.Token)
            .ContinueWith(
                _ => Environment.CurrentManagedThreadId == Volatile.Read(ref canceller),
                Cancel,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );

        Volatile.Write(ref canceller, Environment.CurrentManagedThreadId);
#pragma warning disable VSTHRD103, CA1849, S6966, MA0042 // What the call itself does is what the test is about.
        stop.Cancel();
#pragma warning restore VSTHRD103, CA1849, S6966, MA0042
        Volatile.Write(ref canceller, 0);

        (await isInside.WaitAsync(s_longEnough, Cancel)).ShouldBeFalse();
    }

    /// <summary>
    /// The first try is cut off, and the old token runs out before the fetch goes on. So a second try is under way when the first one's token comes. That
    /// one is late, and must not end the second try.
    /// </summary>
    [Fact]
    public async Task JoinAsync_LateTokenDuringTheNextTry_IsDropped()
    {
        _work.IsOptional = true;
        _work.GoodFor = () => Seconds(30.5) - _clock.Now;
        Task<SharedEnd<string>?> joined = JoinAsync();
        TaskCompletionSource calledAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.OnSend = calledAgain.SetResult;
        _clock.ForgetWaits();
        _clock.Now = Seconds(31);
        _clock.Fire().ShouldBeTrue();
        await calledAgain.Task.WaitAsync(s_longEnough, Cancel);
        (await _clock.WaitsAnewAsync(joined)).ShouldBeTrue();

        // On a thread without a context, the fetch has dealt with it when this returns.
        await Task.Run(() => _work.Calls[0].Answer("late"), Cancel);
        _work.Calls[1].Answer("new");

        (await EndOfAsync(joined)).Answer.ShouldBe("new");
        _work.Came.ShouldBe([("new", true)]);
        _strategy.Heard.Count(what => what is "Ended Answered").ShouldBe(1);
    }

    /// <summary>The last request is cancelled while the credential is being called, and that call fails. The strategy still hears of the try's end, once.</summary>
    [Fact]
    public async Task JoinAsync_CancelledAndThenTheFetchFails_TheStrategyHearsTheEnd()
    {
        using CancellationTokenSource stop = new();
        _work.OnSend = () =>
        {
#pragma warning disable VSTHRD103, CA1849, S6966 // It happens inside the call.
            stop.Cancel();
#pragma warning restore VSTHRD103, CA1849, S6966
            throw new InvalidOperationException("made up");
        };

        (await ReasonOfAsync(JoinAsync(60, stop.Token))).ShouldBe(RequestEndReason.Cancelled);

        await _strategy.HasHeardAsync("Ended Abandoned");
        _strategy.Heard.ShouldBe(["WaitBefore", "MaySend", "Ended Abandoned"]);
    }

    /// <summary>
    /// Something fails after the fetch can be joined and before it has begun. The next request must not join it, since nobody would ever begin it.
    /// </summary>
    [Fact]
    public async Task JoinAsync_FailsBeforeItBegins_TheNextOneHasItsOwn()
    {
        InvalidOperationException failure = new("made up");
        // The first look is at when the fetch began. The second is in the callback, which runs at once: the request is cancelled already.
        _clock.AfterNextLook = () => _clock.AfterNextLook = () => throw failure;
        Task<SharedEnd<string>?> first = JoinAsync(60, new CancellationToken(canceled: true));
        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        _strategy.Heard.ShouldBeEmpty();

        Task<SharedEnd<string>?> next = JoinAsync(60);

        _work.Calls.Count.ShouldBe(1);
        _work.Calls[0].Answer("token");
        (await ReasonOfAsync(next)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>
    /// Something fails while a second request joins, in the step itself or right after it. The whole fetch has failed then: both hear it, nobody is left in
    /// it, and the next request begins its own.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(60d)]
    public async Task JoinAsync_FailsWhileOneJoins_AllHearIt(double? seconds)
    {
        InvalidOperationException failure = new("made up");
        Task<SharedEnd<string>?> first = JoinAsync(seconds);
        // It joins with the first look from here on. With a limit in the fetch, the second look is at the timer. Without one, it is in the callback, which
        // runs at once: the request is cancelled already.
        Task<SharedEnd<string>?> second = _fetch.JoinAsync(
            () => FetchNeed.ForGood,
            () =>
            {
                _clock.AfterNextLook = () => _clock.AfterNextLook = () => throw failure;
                return null;
            },
            new CancellationToken(canceled: true)
        );

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(second))).ShouldBeSameAs(failure);
        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        await _work.Calls[0].IsStoppedAsync();
        await _strategy.HasHeardAsync("Ended Abandoned");

        Task<SharedEnd<string>?> next = JoinAsync(60);
        _work.Calls[1].Answer("token");
        (await ReasonOfAsync(next)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>
    /// Something fails before the second request is in. It can be a lack of memory, and that ends a request that needs the token. So it hears that too, and
    /// does not begin a fetch of its own as if the first one were just over.
    /// </summary>
    [Fact]
    public async Task JoinAsync_JoiningItselfFails_AllHearIt()
    {
        InvalidOperationException failure = new("made up");
        Action? fails = () => throw failure;
        Task<SharedEnd<string>?> first = JoinAsync(60);
        Task<SharedEnd<string>?> second = _fetch.JoinAsync(
            () => FetchNeed.ForGood,
            () =>
            {
                // Only once: a fetch of its own could begin.
                (_clock.AfterNextLook, fails) = (fails, null);
                return null;
            },
            Cancel
        );

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(second))).ShouldBeSameAs(failure);
        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        _work.Calls.Count.ShouldBe(1);

        Task<SharedEnd<string>?> next = JoinAsync(60);
        _work.Calls[1].Answer("token");
        (await ReasonOfAsync(next)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>
    /// Another request finds that the attempt's thirty seconds are over, and to begin the pause fails. The one that waited hears that, although neither its
    /// own thread nor the timer had anything to do with it, and the strategy hears how the try ended.
    /// </summary>
    [Fact]
    public async Task JoinAsync_LookOfAnotherOneFails_TheOneThatWaitsHearsIt()
    {
        InvalidOperationException failure = new("made up");
        _work.IsOptional = true;
        Task<SharedEnd<string>?> first = JoinAsync();
        _work.OnFailedToRenew = () => throw failure;
        _clock.Now = Seconds(31);

        (
            await _fetch.JoinAsync(() => FetchNeed.None, () => null, Cancel).WaitAsync(s_longEnough, Cancel)
        ).ShouldBeNull();

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        await _strategy.HasHeardAsync("Ended Failed");
    }

    /// <summary>
    /// The first request's time is over, and its timer is late. The next one finds that, and then fails while it looks whether it needs a token. The first
    /// one hears of its end all the same.
    /// </summary>
    [Fact]
    public async Task JoinAsync_NextOneFailsAfterItsLook_TheFirstOneHearsItsEnd()
    {
        InvalidOperationException failure = new("made up");
        Task<SharedEnd<string>?> first = JoinAsync(5);
        Task<SharedEnd<string>?> other = JoinAsync();
        _clock.Now = Seconds(5);

        Task<SharedEnd<string>?> next = _fetch.JoinAsync(() => throw failure, () => null, Cancel);

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(next))).ShouldBeSameAs(failure);
        (await ReasonOfAsync(first)).ShouldBe(RequestEndReason.TimeIsUp);
        _work.Calls[0].Answer("token");
        (await ReasonOfAsync(other)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>The fetch fails right after the strategy has answered. It hears of the end of what it has granted, and never twice.</summary>
    [Theory]
    [InlineData(false, "WaitBefore, Ended Abandoned")]
    [InlineData(true, "WaitBefore, MaySend, Ended Answered")]
    public async Task JoinAsync_FailsAfterAnAnswerOfTheStrategy_ItHearsTheEndOnce(bool isAfterEnded, string heard)
    {
        InvalidOperationException failure = new("made up");
        TaskCompletionSource isOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Action fail = () => _clock.AfterNextLook = () => throw failure;
        if (isAfterEnded)
        {
            _strategy.OnEnded = fail;
        }
        else
        {
            _strategy.OnWaitBefore = fail;
            _strategy.OnEnded = () => isOver.TrySetResult();
        }
        Task<SharedEnd<string>?> joined = JoinAsync(60);
        if (isAfterEnded)
        {
            _work.Calls[0].Answer("token");
            isOver.SetResult();
        }

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(joined))).ShouldBeSameAs(failure);

        await isOver.Task.WaitAsync(s_longEnough, Cancel);
        await _strategy.HasHeardAsync(isAfterEnded ? "Ended Answered" : "Ended Abandoned");
        string.Join(", ", _strategy.Heard).ShouldBe(heard);
    }

    /// <summary>The token has come and cannot be kept. Whoever waited for it hears that, and does not wait for ever.</summary>
    [Fact]
    public async Task JoinAsync_TokenCannotBeKept_AllHearIt()
    {
        InvalidOperationException failure = new("made up");
        int tried = 0;
        _work.OnCame = () =>
        {
            tried++;
            throw failure;
        };
        Task<SharedEnd<string>?> first = JoinAsync(60);
        Task<SharedEnd<string>?> second = JoinAsync(60);

        _work.Calls[0].Answer("token");

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(second))).ShouldBeSameAs(failure);

        // The next request leaves the failed fetch alone.
        Task<SharedEnd<string>?> next = JoinAsync(60);
        (tried, _work.Calls.Count).ShouldBe((1, 2));
        _work.OnCame = null;
        _work.Calls[1].Answer("token");
        (await ReasonOfAsync(next)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>
    /// The request is cancelled while the credential is being called, and that call fails. The strategy blocks when it hears of the end. The request is
    /// gone, so it must not sit through that.
    /// </summary>
    [Fact]
    public async Task JoinAsync_FetchFailsAndEndedBlocks_TheOneThatIsGoneIsFree()
    {
        using CancellationTokenSource stop = new();
        using ManualResetEventSlim goesOn = new();
        _strategy.OnEnded = () => goesOn.Wait(s_longEnough, Cancel).ShouldBeTrue();
        _work.OnSend = () =>
        {
#pragma warning disable VSTHRD103, CA1849, S6966 // It happens inside the call.
            stop.Cancel();
#pragma warning restore VSTHRD103, CA1849, S6966
            throw new InvalidOperationException("made up");
        };

        try
        {
            Task<RequestEndReason> gone = Task.Run(() => ReasonOfAsync(JoinAsync(60, stop.Token)), Cancel);
            (await gone.WaitAsync(TimeSpan.FromSeconds(30), Cancel)).ShouldBe(RequestEndReason.Cancelled);
        }
        finally
        {
            goesOn.Set();
        }
        await _strategy.HasHeardAsync("Ended Abandoned");
    }

    /// <summary>The credential has been asked, and then the fetch fails. Nobody waits for the credential any more, so it hears that.</summary>
    [Fact]
    public async Task JoinAsync_FailsDuringATry_TheCredentialIsToldToStop()
    {
        InvalidOperationException failure = new("made up");
        _clock.OnTimer = () => throw failure;

        Task<SharedEnd<string>?> joined = JoinAsync(60);

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(joined))).ShouldBeSameAs(failure);
        await _work.Calls[0].IsStoppedAsync();
    }

    /// <summary>A mistake of Spruit's own. Without this, all of them would wait for ever.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task JoinAsync_TheFetchItselfFails_AllHearIt(bool isAtOnce)
    {
        InvalidOperationException failure = new("made up");
        _work.FailsAtOnce = isAtOnce ? failure : null;
        Task<SharedEnd<string>?>? second = null;
        _strategy.OnMaySend = () => second = JoinAsync(60);
        Task<SharedEnd<string>?> first = JoinAsync(60);
        if (!isAtOnce)
        {
            _work.Calls[0].Fail(failure);
        }

        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(first))).ShouldBeSameAs(failure);
        (await Should.ThrowAsync<InvalidOperationException>(() => EndOfAsync(second.ShouldNotBeNull()))).ShouldBeSameAs(
            failure
        );
        await _strategy.HasHeardAsync("Ended Abandoned");
    }

    [Fact]
    public async Task JoinAsync_WaitsAndNoes_TakeTheirTime()
    {
        Queue<bool> answers = new([false, true]);
        _strategy.Wait = Seconds(20);
        _strategy.OnMaySend = () => _strategy.Yes = answers.Dequeue();
        Task<SharedEnd<string>?> joined = JoinAsync(60);
        (_clock.Due, _strategy.Heard.Count).ShouldBe((Seconds(20), 1));
        _clock.ForgetWaits();

        _clock.Now = Seconds(20);
        _clock.Fire().ShouldBeTrue();
        (await _clock.WaitsAnewAsync(joined)).ShouldBeTrue();
        _clock.Due.ShouldBe(Seconds(20.1)); // The pause after a no.
        _strategy.Wait = TimeSpan.Zero;

        _clock.Now = Seconds(20.1);
        _clock.Fire().ShouldBeTrue();
        (await _clock.WaitsAnewAsync(joined)).ShouldBeTrue();
        _work.Calls[0].Answer("token");

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.Answered);
        _strategy.Heard.ShouldBe([
            "WaitBefore",
            "MaySend",
            "Ended Abandoned",
            "WaitBefore",
            "MaySend",
            "Ended Answered",
        ]);
    }

    /// <summary>The old token is good, so everybody goes on with it. The next attempt comes after a pause, and that begins once.</summary>
    [Fact]
    public async Task JoinAsync_RenewalAfterThirtySeconds_IsCutOff()
    {
        _work.IsOptional = true;
        Task<SharedEnd<string>?> joined = JoinAsync(240);
        _clock.Due.ShouldBe(Seconds(30));

        _clock.Now = Seconds(30);
        _clock.Fire().ShouldBeTrue();

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.NotNeeded);
        await _work.Calls[0].IsStoppedAsync();
        (_work.Failures, _work.Came.Count, _strategy.Heard[^1]).ShouldBe((1, 0, "Ended Failed"));
    }

    /// <summary>
    /// The thirty seconds and the only request's limit end at the same moment, and nobody has acted on that when the next request comes. It has time, but it was
    /// not there then. So the attempt was given up and has not failed, and the new request begins one of its own at once.
    /// </summary>
    [Fact]
    public async Task JoinAsync_AfterTheThirtySecondsAndTheLastLimit_BeginsItsOwn()
    {
        _work.IsOptional = true;
        _strategy.OnMaySend = () => _clock.Now = Seconds(10);
        Task<SharedEnd<string>?> first = JoinAsync(40);
        _strategy.OnMaySend = null;
        _clock.Now = Seconds(41);

        Task<SharedEnd<string>?> second = JoinAsync(240);

        (await ReasonOfAsync(first)).ShouldBe(RequestEndReason.TimeIsUp);
        await _work.Calls[0].IsStoppedAsync();
        await _strategy.HasHeardAsync("Ended Abandoned");
        (_work.Failures, _work.Calls.Count).ShouldBe((0, 2));
        _work.Calls[1].Answer("token");
        (await ReasonOfAsync(second)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>The credential blocks its thread beyond the only request's limit. So the try is over before anybody waits for it, and no timer is made.</summary>
    [Fact]
    public async Task JoinAsync_LimitEndsWhileTheTryGoesOut_EndsAtOnce()
    {
        _work.OnSend = () => _clock.Now = Seconds(41);

        Task<SharedEnd<string>?> joined = JoinAsync(40);

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.TimeIsUp);
        await _work.Calls[0].IsStoppedAsync();
        await _strategy.HasHeardAsync("Ended Abandoned");
        _clock.Set.ShouldBeEmpty();
    }

    /// <summary>It was needed for good for a moment. That does not go back.</summary>
    [Fact]
    public async Task JoinAsync_NeededForGoodInBetween_IsNotCutOff()
    {
        _work.IsOptional = true;
        Task<SharedEnd<string>?> joined = JoinAsync(240);
        _work.IsOptional = false;
        _ = JoinAsync(240);
        _work.IsOptional = true;

        _clock.Now = Seconds(30);
        _clock.Fire();
        joined.IsCompleted.ShouldBeFalse();
        _work.Calls[0].Answer("token");

        (await ReasonOfAsync(joined)).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>
    /// The first request goes while the strategy is asked for a wait, and gets one of no time. The next question is about the others alone, and
    /// blocks. So the first one, on whose thread all this began, must not sit through it.
    /// </summary>
    [Fact]
    public async Task JoinAsync_FirstOneIsGoneAndTheNextQuestionBlocks_IsFree()
    {
        using CancellationTokenSource stop = new();
        using ManualResetEventSlim goesOn = new();
        Task<SharedEnd<string>?>? other = null;
        _strategy.OnWaitBefore = () =>
        {
            other = JoinAsync(60);
#pragma warning disable VSTHRD103, CA1849, S6966 // It is the strategy that cancels here, and that cannot wait.
            stop.Cancel();
#pragma warning restore VSTHRD103, CA1849, S6966
        };
        _strategy.OnMaySend = () => goesOn.Wait(s_longEnough, Cancel).ShouldBeTrue();

        Task<Task<SharedEnd<string>?>> begins = Task.Run(
                () => (Task<SharedEnd<string>?>)JoinAsync(60, stop.Token),
                Cancel
            )
            .ContinueWith(static joined => joined, Cancel, TaskContinuationOptions.None, TaskScheduler.Default);

        try
        {
            (await ReasonOfAsync(await begins.WaitAsync(s_longEnough, Cancel))).ShouldBe(RequestEndReason.Cancelled);
        }
        finally
        {
            goesOn.Set();
        }
        await _strategy.HasHeardAsync("MaySend");
        await _work.WasCalledAsync();
        _work.Calls[0].Answer("token");
        (await ReasonOfAsync(other.ShouldNotBeNull())).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>One call, which a test ends.</summary>
    private sealed class Call(CancellationToken stop)
    {
        private readonly TaskCompletionSource<TryAnswer<string>> _ended = new();
        public Task<TryAnswer<string>> Ended => _ended.Task;

        /// <summary>Comes back when nobody waits for the call any more.</summary>
        public async Task IsStoppedAsync()
        {
            TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using CancellationTokenRegistration registration = stop.UnsafeRegister(
                _ => stopped.TrySetResult(),
                null
            );
            await stopped.Task.WaitAsync(s_longEnough, Cancel);
        }

        public void Answer(string token) => _ended.SetResult(new TryAnswer<string>(new TryOutcome(null), token));

        public void Fail(Exception exception) => _ended.SetException(exception);

        /// <summary>The credential gives none.</summary>
        public void GiveNone() => _ended.SetResult(new TryAnswer<string>(new TryOutcome(RetryFailure.NoToken)));
    }

    /// <summary>In the credential's place.</summary>
    private sealed class Work : ISharedWork<string>
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The old token is good for an hour.</summary>
        public bool IsOptional { get; set; }

        /// <summary>So long the old token is good from now on, if it is not an hour.</summary>
        public Func<TimeSpan>? GoodFor { get; set; }

        public TimeSpan? OptionalFor => IsOptional ? GoodFor?.Invoke() ?? TimeSpan.FromHours(1) : null;

        public Exception? FailsAtOnce { get; set; }

        public Action? OnSend { get; set; }

        public Action? OnCame { get; set; }

        public List<Call> Calls { get; } = [];

        public List<(string Token, bool IsUsed)> Came { get; } = [];

        public int Failures { get; private set; }

        public Task WasCalledAsync() => _called.Task.WaitAsync(s_longEnough, Cancel);

        public Task<TryAnswer<string>> SendAsync(CancellationToken stop)
        {
            if (FailsAtOnce is { } failure)
            {
                throw failure;
            }
            Call call = new(stop);
            Calls.Add(call);
            _called.TrySetResult();
            OnSend?.Invoke();
            return call.Ended;
        }

        void ISharedWork<string>.Came(string answer, bool isUsed, FetchedFor whom)
        {
            OnCame?.Invoke();
            Came.Add((answer, isUsed));
        }

        public Action? OnFailedToRenew { get; set; }

        public void FailedToRenew()
        {
            OnFailedToRenew?.Invoke();
            Failures++;
        }

        /// <summary>What each fetch ended with, in order.</summary>
        public List<Exception?> Ends { get; } = [];

        public void Over(Exception? exception, FetchedFor whom) => Ends.Add(exception);
    }

    /// <summary>Says yes to everything, unless a test wants something else, and notes what it hears.</summary>
    private sealed class Strategy : IRetryStrategy
    {
        private readonly Lock _gate = new();
        private readonly List<string> _heard = [];
        private readonly List<(string What, TaskCompletionSource Done)> _awaited = [];

        public TimeSpan? Wait { get; set; } = TimeSpan.Zero;

        public bool Yes { get; set; } = true;

        public Action? OnWaitBefore { get; set; }

        public Action? OnMaySend { get; set; }

        public Action? OnEnded { get; set; }

        public IReadOnlyList<string> Heard
        {
            get
            {
                lock (_gate)
                {
                    return [.. _heard];
                }
            }
        }

        public Task HasHeardAsync(string what)
        {
            lock (_gate)
            {
                TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_heard.Contains(what))
                {
                    done.SetResult();
                }
                _awaited.Add((what, done));
                return done.Task.WaitAsync(s_longEnough, Cancel);
            }
        }

        public TimeSpan? WaitBefore(RetryContext context)
        {
            Hear("WaitBefore");
            OnWaitBefore?.Invoke();
            return Wait;
        }

        public bool MaySend(RetryContext context)
        {
            Hear("MaySend");
            OnMaySend?.Invoke();
            return Yes;
        }

        public void Ended(RetryContext context, TryResult result)
        {
            try
            {
                OnEnded?.Invoke();
            }
            finally
            {
                Hear($"Ended {result}");
            }
        }

        private void Hear(string what)
        {
            lock (_gate)
            {
                _heard.Add(what);
                foreach ((string awaited, TaskCompletionSource done) in _awaited)
                {
                    if (string.Equals(awaited, what, StringComparison.Ordinal))
                    {
                        done.TrySetResult();
                    }
                }
            }
        }
    }
}
#pragma warning restore VSTHRD003, MA0134, IDISP013
