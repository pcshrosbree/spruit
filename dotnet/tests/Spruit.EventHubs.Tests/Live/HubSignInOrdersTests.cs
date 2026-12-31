using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tokens;
using Xunit;

#pragma warning disable VSTHRD003 // The tests answer what waits here, and wait for nothing on a thread that would have to do it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Runs the sign-in's own work: each run of the loop, and each renewal.</summary>
internal sealed class WatchedThreads
{
    private readonly ConcurrentDictionary<int, Task> _done = new();
    private int _count;

    /// <summary>Runs before the work with this number, on the thread that asks for it. If it throws, the work is refused.</summary>
    public Action<int>? Before { get; set; }

    /// <summary>The work with this number waits until this has ended.</summary>
    public Func<int, Task>? Holds { get; set; }

    public int Count => Volatile.Read(ref _count);

    public void Run(Func<Task> work)
    {
        int number = Interlocked.Increment(ref _count);
        Before?.Invoke(number);
        _done[number] = Task.Run(async () =>
        {
            await (Holds?.Invoke(number) ?? Task.CompletedTask);
            await work();
        });
    }

    /// <summary>Until the work with this number is done, with all that it does when it fails.</summary>
    public async Task DoneAsync(int number)
    {
        await SignInStage.UntilAsync(() => _done.ContainsKey(number));
        await SignInStage.SoonAsync(_done[number]);
    }
}

/// <summary>What fails in an order that luck would seldom bring about.</summary>
public sealed class HubSignInOrdersTests
{
    private const string MadeUp = "made up";

    private readonly WatchedThreads _threads = new();
    private readonly SignInStage _stage;

    public HubSignInOrdersTests() => _stage = new SignInStage(onAThread: _threads.Run);

    /// <summary>
    /// The last receiver has gone, and the loop leaves. Meanwhile a new receiver begins another one, and then the old one fails. That is nobody's matter: the new one
    /// goes on, and it is the only one.
    /// </summary>
    [Fact]
    public async Task Renewal_AnOldLoopFailsAfterTheNextHasBegun_ChangesNothing()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        TaskCompletionSource<HubReceiving> came = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stage.Clock.OnDispose = () =>
        {
            _stage.Clock.OnDispose = null;
#pragma warning disable IDISP004 // Whoever waits for it disposes of it.
            came.SetResult(all[0].Seat.Receives());
#pragma warning restore IDISP004
            throw new InvalidOperationException(MadeUp);
        };

        all[0].Receiving.Dispose();

        using HubReceiving next = await SignInStage.SoonAsync(came.Task);
        await _threads.DoneAsync(1);
        (_stage.SignIn.IsRenewing, _stage.SignIn.Rules.IsStopped, _threads.Count).ShouldBe((true, false, 2));
        await _stage.SleepsUntilAsync(60);
        _stage.Clock.TimersFor(TimeSpan.FromSeconds(60)).ShouldBe(1);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        (await all[0].Line.NextAsync()).Take();
        next.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// Memory is lacking when the renewal's own thread looks whether the fetch is still needed. The reads end with that. The renewal's part in the fetch hears that nobody
    /// waits for it: it could go on if memory had been lacking to wait for it. Nobody else tells it, since the renewal is over in the same step as the reads.
    /// </summary>
    [Fact]
    public async Task Renewal_LacksMemoryBeforeItsFetch_TellsItsPartToStop()
    {
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _threads.Holds = number => number == 2 ? goesOn.Task : Task.CompletedTask;
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await _stage.SleepsUntilAsync(3360);
        HubRenewal renewal = _stage.SignIn.Rules.Renewal.ShouldNotBeNull();
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        _stage.Clock.NextLookFailsWith = new OutOfMemoryException(MadeUp);
#pragma warning restore CA2201, MA0012

        goesOn.SetResult();
        await _threads.DoneAsync(2);

        _stage.Clock.NextLookFailsWith.ShouldBeNull();
        (_stage.SignIn.Rules.Renewal, _stage.Asked).ShouldBe((null, 1));
        renewal.Stop.Token.IsCancellationRequested.ShouldBeTrue();
        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
    }

    /// <summary>
    /// The loop fails while a token is being handed over for the renewal alone, and then its timer can't be let go of. The call is given up all the same, and nothing
    /// comes out of the loop.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsAndItsTimerToo_GivesTheCallUp()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        // At once, so that this hand-over has told all before the opening goes on.
        line.TakesAtOnce = true;
        (await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())).IsTaken.ShouldBeTrue();
        await line.NextAsync();
        line.TakesAtOnce = false;
        using HubReceiving receiving = seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut renewed = await line.NextAsync();
        // The fetch's thread has told all that it tells, too. So nobody can give the call up in the loop's place.
        await _threads.DoneAsync(2);
        await _stage.SleepsUntilAsync(3330);
        int fails = 0;
        _stage.Clock.OnDispose = () =>
        {
            _stage.Clock.OnDispose = null;
            fails++;
            throw new InvalidOperationException(MadeUp);
        };
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await _threads.DoneAsync(1);
        fails.ShouldBe(1);
        renewed.Stop.IsCancellationRequested.ShouldBeTrue();
        receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// The clock fails when the renewal's own thread looks whether the fetch is still needed, while the loop sleeps. Then a second mistake follows, when the next
    /// receiver opens. The renewal that never fetched is over all the same, or no other would ever begin.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsBeforeItsFetchAndOnceMore_IsNotStuck()
    {
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _threads.Holds = number => number == 2 ? goesOn.Task : Task.CompletedTask;
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await _stage.SleepsUntilAsync(3360);
        _stage.Clock.LookFailsIn = "Need";
        goesOn.SetResult();
        await _threads.DoneAsync(2);
        (_stage.SignIn.Rules.IsStopped, _stage.SignIn.Rules.Renewal, _stage.Asked).ShouldBe((true, null, 1));
        _stage.Clock.FailsAt = _stage.Clock.Made + 1;
        using HubReceiving second = all[0].Seat.Receives();
        await _threads.DoneAsync(3);
        _stage.SignIn.Rules.IsStopped.ShouldBeTrue();

        using HubReceiving third = all[0].Seat.Receives();

        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        AskedForToken asked = await _stage.AskedAsync();
        asked.At.ShouldBe(3330);
        asked.Give("two", 7200);
        (await all[0].Line.NextAsync()).Take();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// A renewal is decided. Before it is on a thread, a mistake elsewhere stops the renewal, and then the thread pool takes no work. That very renewal is over, although
    /// the loop that wanted it does not count any more. So the next receiver's token is renewed: at once after a lack of memory, and otherwise after the pause.
    /// </summary>
    [Theory]
    [InlineData(true, 4200)]
    [InlineData(false, 4230)]
    public async Task Renewal_ThePoolTakesNoWorkJustAfterAStop_TheNextOneBegins(bool lacksMemory, double next)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat late, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(late, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await opening;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 4500);
        (await all[0].Line.NextAsync()).Take();
        await _stage.IsOverAsync(all[0].Seat);
        await _stage.SleepsUntilAsync(3360);
        _stage.At(4190);
        await _stage.SleepsUntilAsync(4200);
        using HubReceiving receiving = late.Receives();
        WentOut silent = await line.NextAsync();
        int refused = _threads.Count + 1;
        _threads.Before = number =>
        {
            if (number == refused)
            {
                _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);
                _stage.SignIn.HandOverEnded(
                    late.Current.ShouldNotBeNull(),
                    new HubEnding(HubEndingKind.Other, HubStep.SignIn),
                    failure: null
                );
                _stage.SignIn.Rules.IsStopped.ShouldBeTrue();
#pragma warning disable CA2201 // It stands for the runtime's own.
                throw lacksMemory ? new OutOfMemoryException(MadeUp) : new InvalidOperationException(MadeUp);
#pragma warning restore CA2201
            }
        };

        _stage.At(4200);

        await SignInStage.UntilAsync(() => _threads.Count == refused);
        await _threads.DoneAsync(1);
        _stage.SignIn.Rules.Renewal.ShouldBeNull();
        (all[0].Receiving.HasToEnd.IsCompleted, receiving.HasToEnd.IsCompleted).ShouldBe((lacksMemory, lacksMemory));
        using HubReceiving another = all[0].Seat.Receives();
        if (next > 4200)
        {
            await _stage.SleepsUntilAsync(next);
            _stage.At(next);
        }
        AskedForToken asked = await _stage.AskedAsync();
        asked.At.ShouldBe(next);
        asked.Give("three", 9000);
        silent.TryTake();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The loop cannot make its timer. That is noted in the same step: whoever takes the lock next finds that this run counts no more. So a receiver that opens then
    /// does not rely on it, but begins another one. If it were noted a step later, there would be less than a microsecond in between. So three threads look, and this is
    /// done often.
    /// </summary>
    [Fact]
    public async Task Receives_AfterTheLoopFailsToBegin_BeginsAnother()
    {
        for (int round = 0; round < 200; round++)
        {
            WatchedThreads threads = new();
            await ReceivesAfterTheLoopFailsToBeginAsync(new SignInStage(onAThread: threads.Run), threads);
        }
    }

    private static async Task ReceivesAfterTheLoopFailsToBeginAsync(SignInStage stage, WatchedThreads threads)
    {
        await stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = stage.Connection();
        line.TakesAtOnce = true;
        await stage.OpenAsync(seat, await stage.WithTheHeldOneAsync());
        int looking = 0;
        bool allLook = false;
        Task<bool[]>? counted = null;
        stage.Clock.FailsAt = stage.Clock.Made + 1;
        stage.Clock.OnFails = () =>
        {
            counted = Task.WhenAll(
                Enumerable
                    .Range(0, 3)
                    .Select(_ =>
                        OwnThread.RunAsync(() =>
                            CountsAtTheNextLook(stage.SignIn, () => Interlocked.Increment(ref looking))
                        )
                    )
            );
            allLook = SpinWait.SpinUntil(() => Volatile.Read(ref looking) == 3, OwnThread.Limit);
        };

        using HubReceiving first = seat.Receives();

        await threads.DoneAsync(1);
        allLook.ShouldBeTrue("the three threads have not all begun to look");
        (await SignInStage.SoonAsync(counted.ShouldNotBeNull())).ShouldBe([false, false, false]);
        using HubReceiving second = seat.Receives();
        (stage.SignIn.Rules.IsStopped, threads.Count).ShouldBe((false, 2));
        await stage.SleepsUntilAsync(60);
        stage.At(3300);
        (await stage.AskedAsync()).At.ShouldBe(3300);
    }

    private static bool CountsAtTheNextLook(HubSignIn signIn, Action looks)
    {
        TakesAtOnce(signIn.Gate, looks);
        try
        {
            return signIn.IsRenewing;
        }
        finally
        {
            signIn.Gate.Exit();
        }
    }

    /// <summary>
    /// The renewal is stopped while its loop sleeps, and a receiver opens before the loop has woken. The old run finds another one in its place, and leaves. It does
    /// not go on beside that one.
    /// </summary>
    [Fact]
    public async Task Renewal_AnotherRunBeganBeforeTheStoppedOneWoke_TheOldOneLeaves()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        all[0].Line.IsDeaf = true;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        await all[0].Line.NextAsync();
        await _threads.DoneAsync(2);
        HubReceiving next;
        lock (_stage.SignIn.Gate)
        {
            _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);
            _stage.SignIn.HandOverEnded(
                all[0].Seat.Current.ShouldNotBeNull(),
                new HubEnding(HubEndingKind.Other, HubStep.SignIn),
                failure: null
            );
            _stage.SignIn.IsRenewing.ShouldBeFalse();
            next = all[0].Seat.Receives();
        }

        await _threads.DoneAsync(1);

        _stage.SignIn.IsRenewing.ShouldBeTrue();
        next.Dispose();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// From the step on in which a receiver opens, a loop counts for it. So whoever looks next finds both, or neither, and a second receiver begins no second loop. No
    /// test can stand between two steps, so here a thread looks all the time, and this is done often.
    /// </summary>
    [Fact]
    public async Task Receives_SomebodyLooksAllTheTime_TheLoopCountsAtOnce()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        line.TakesAtOnce = true;
        await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        for (int round = 0; round < 2000; round++)
        {
            using ManualResetEventSlim looks = new();
            Task<bool> watching = OwnThread.RunAsync(() => IsRenewingOnceSomebodyReceives(looks));
            looks.Wait(OwnThread.Limit, SignInStage.Cancel).ShouldBeTrue("the thread that looks has not begun");

            using (seat.Receives())
            {
                (await SignInStage.SoonAsync(watching)).ShouldBeTrue();
            }
            await _stage.RenewsNoMoreAsync();
        }
    }

    private bool IsRenewingOnceSomebodyReceives(ManualResetEventSlim looks)
    {
        long began = TimeProvider.System.GetTimestamp();
        while (TimeProvider.System.GetElapsedTime(began) < OwnThread.Limit)
        {
            TakesAtOnce(_stage.SignIn.Gate);
            try
            {
                if (_stage.SignIn.Rules.IsReceiving)
                {
                    return _stage.SignIn.IsRenewing;
                }
            }
            finally
            {
                _stage.SignIn.Gate.Exit();
            }
            looks.Set();
        }
        throw new TimeoutException("nobody has received");
    }

    /// <summary>Takes the lock at the moment at which it is free. Whoever only waits for it is woken later than that.</summary>
    /// <param name="gate">The lock.</param>
    /// <param name="tries">Is called once this has tried in vain. Before that, it can still be slow.</param>
    private static void TakesAtOnce(Lock gate, Action? tries = null)
    {
        if (gate.TryEnter())
        {
            return;
        }
        tries?.Invoke();
        long began = TimeProvider.System.GetTimestamp();
        for (uint tried = 1; !gate.TryEnter(); tried++)
        {
            // The lock can be free for less than a microsecond. So this does nothing else, not even a pause, and looks at the time only once in a million tries.
            if (tried % 1_000_000 == 0 && TimeProvider.System.GetElapsedTime(began) > OwnThread.Limit)
            {
                throw new TimeoutException("the lock was never free");
            }
        }
    }

    /// <summary>
    /// The renewal has to leave its fetch before it has joined one, and nobody has told it yet. A receiver opens meanwhile, so a token is wanted again. This renewal
    /// asks for none all the same: the next one does, after the pause.
    /// </summary>
    [Fact]
    public async Task Renewal_HasToLeaveBeforeItJoins_AsksForNothing()
    {
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _threads.Holds = number => number == 2 ? goesOn.Task : Task.CompletedTask;
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await _stage.SleepsUntilAsync(3360);
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.StopRenewing();
        }
        using HubReceiving next = all[0].Seat.Receives();

        goesOn.SetResult();

        await _threads.DoneAsync(2);
        (_stage.Asked, _stage.SignIn.Rules.Renewal, _stage.SignIn.Rules.IsStopped).ShouldBe((1, null, false));
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        (await _stage.AskedAsync()).At.ShouldBe(3330);
    }

    /// <summary>
    /// Spruit's clock fails when a token comes that only an opening waited for. The opening hears it. The renewal had no part in that fetch: it does not stop, and
    /// comes when its pause is over.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AMistakeWhenItsOwnTokenComes_LeavesTheRenewal()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        (await _stage.AskedAsync()).Fail();
        await _stage.FetchIsOverAsync();
        await SignInStage.UntilAsync(() =>
            _stage.Clock.Waiting == 1 && _stage.Clock.WaitsFor(TimeSpan.FromSeconds(3620))
        );
        _stage.At(3600);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        AskedForToken asked = await _stage.AskedAsync();
        _stage.Clock.LookFailsIn = "Came";

        asked.Give("two", 7200);

        (await Should.ThrowAsync<InvalidOperationException>(fetching)).Message.ShouldBe(SetClock.NoTimer);
        (_stage.SignIn.Rules.IsStopped, _stage.SignIn.IsRenewing).ShouldBe((false, true));
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3620);
        (await _stage.AskedAsync()).At.ShouldBe(3620);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// Memory is lacking where the renewal notes the hub's yes. The connection has the new token then, but the renewal has failed for want of memory all the same, so
    /// the reads end.
    /// </summary>
    [Fact]
    public async Task Renewal_LacksMemoryWhereTheYesIsNoted_EndsTheReads()
    {
        SetClock time = new();
        FailingClock clock = new(time);
        SignInStage stage = new(time, ofTheSignIn: clock);
        Reading[] all = await stage.ReadingAsync(connections: 2);
        await stage.SleepsUntilAsync(60);
        stage.At(3300);
        (await stage.AskedAsync()).Give("two", 7200);
        WentOut sent = await all[0].Line.NextAsync();
        await all[1].Line.NextAsync();
        await stage.FetchIsOverAsync();
        await stage.SleepsUntilAsync(3330);
        // The end of the fetch and the loop use this clock too, so this goes by who asks.
        int uses = 0;
#pragma warning disable CA2201 // It stands for the runtime's own.
        clock.Fails = _ =>
            SetClock.IsIn(nameof(HubSignIn.HandOverEnded)) && Interlocked.Increment(ref uses) == 1
                ? new OutOfMemoryException(MadeUp)
                : null;
#pragma warning restore CA2201

        sent.Take();

        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
        await SignInStage.SoonAsync(all[1].Receiving.HasToEnd);
        clock.Failures.ShouldBe(1);
        (all[0].Seat.Taken?.Token.Token, stage.SignIn.Rules.Held?.Token.Token).ShouldBe(("two", "two"));
    }

    /// <summary>
    /// Memory is lacking for a hand-over of the renewal, so nobody waits any more for the one on the other connection. Whoever says so tells that call to stop. It
    /// does not leave it to the loop: to wake that needs memory. Here the loop cannot do it, since this test holds the lock.
    /// </summary>
    [Fact]
    public async Task HandOverEnded_NobodyWaitsForTheOtherOne_TellsItItself()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        all[0].Line.IsDeaf = true;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        await all[0].Line.NextAsync();
        WentOut other = await all[1].Line.NextAsync();

        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.HandOverEnded(
                all[0].Seat.Current.ShouldNotBeNull(),
                ending: null,
#pragma warning disable CA2201 // It stands for the runtime's own.
                new OutOfMemoryException(MadeUp)
#pragma warning restore CA2201
            );
            other.Stop.IsCancellationRequested.ShouldBeTrue();
        }
    }

    /// <summary>
    /// The same if a mistake stops the renewal while it fetches: it is told to leave its fetch by whoever has made the stop, also if no run of the loop could do it.
    /// </summary>
    [Fact]
    public async Task HandOverEnded_AMistakeWhileTheRenewalFetches_TellsThatItself()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat late, StageLine line) = _stage.Connection();
        line.IsDeaf = true;
        line.TakesAtOnce = true;
        await _stage.OpenAsync(late, await _stage.WithTheHeldOneAsync());
        await line.NextAsync();
        line.TakesAtOnce = false;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 4500);
        (await all[0].Line.NextAsync()).Take();
        await _stage.IsOverAsync(all[0].Seat);
        await _stage.SleepsUntilAsync(3360);
        _stage.At(4190);
        await _stage.SleepsUntilAsync(4200);
        _stage.At(4200);
        AskedForToken asked = await _stage.AskedAsync();
        using HubReceiving receiving = late.Receives();
        await line.NextAsync();

        lock (_stage.SignIn.Gate)
        {
            HubRenewal renewal = _stage.SignIn.Rules.Renewal.ShouldNotBeNull();
            renewal.Stop.Token.IsCancellationRequested.ShouldBeFalse();
            _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);
            _stage.SignIn.HandOverEnded(
                late.Current.ShouldNotBeNull(),
                new HubEnding(HubEndingKind.Other, HubStep.SignIn),
                failure: null
            );
            _stage.SignIn.Rules.IsStopped.ShouldBeTrue();
            renewal.Stop.Token.IsCancellationRequested.ShouldBeTrue();
        }

        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>The same when a connection ends, for the call on it.</summary>
    [Fact]
    public async Task End_ARenewalsCallIsUnderWay_TellsItItself()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut sent = await all[0].Line.NextAsync();

        lock (_stage.SignIn.Gate)
        {
            all[0].Seat.End(HubEndingKind.Other);
            sent.Stop.IsCancellationRequested.ShouldBeTrue();
        }
    }

    /// <summary>
    /// The same when a token comes that only an opening waited for. It lasts longer than the one that is being handed over for the renewal, so nobody waits for that
    /// call any more. When the opening hears of its token, somebody tells that call, or has done so: the fetch, or the loop if that was quicker. If it were left to the
    /// loop, it could be late: so this is done often.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_ItsTokenEndsAnAttempt_TheCallIsTold()
    {
        for (int round = 0; round < 100; round++)
        {
            SignInStage stage = new();
            Reading[] all = await stage.ReadingAsync(connections: 1);
            await stage.SleepsUntilAsync(60);
            stage.At(3590);
            (await stage.AskedAsync()).Give("two", 3601);
            WentOut sent = await all[0].Line.NextAsync();
            HubHandOver underWay = all[0].Seat.Current.ShouldNotBeNull();
            await stage.FetchIsOverAsync();
            await SignInStage.UntilAsync(() =>
                stage.Clock.Waiting == 1 && stage.Clock.WaitsFor(TimeSpan.FromSeconds(3620))
            );
            stage.At(3602);
            Task<TokenFetch> fetching = stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
            AskedForToken asked = await stage.AskedAsync();
            IsTold(stage, underWay).ShouldBeFalse();

            asked.Give("three", 7200);

            (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
            IsTold(stage, underWay).ShouldBeTrue();
            await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
            WentOut next = await all[0].Line.NextAsync();
            next.Token.ShouldBe("three");
            next.Take();
        }
    }

    /// <summary>
    /// The same when a renewal makes a mistake before it has joined a fetch. That stops the renewal, and with it the call that only the renewal waited for. When the
    /// renewal's own work is done, somebody tells that call, or has done so. This is done often too.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsBeforeItsFetch_TheCallIsTold()
    {
        for (int round = 0; round < 100; round++)
        {
            TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            WatchedThreads threads = new() { Holds = number => number == 3 ? goesOn.Task : Task.CompletedTask };
            SignInStage stage = new(onAThread: threads.Run);
            Reading[] all = await stage.ReadingAsync(connections: 1);
            (HubSeat late, StageLine line) = stage.Connection();
            line.TakesAtOnce = true;
            await stage.OpenAsync(late, await stage.WithTheHeldOneAsync());
            await line.NextAsync();
            line.TakesAtOnce = false;
            await stage.SleepsUntilAsync(60);
            stage.At(3300);
            (await stage.AskedAsync()).Give("two", 4500);
            (await all[0].Line.NextAsync()).Take();
            await stage.IsOverAsync(all[0].Seat);
            await stage.SleepsUntilAsync(3360);
            stage.At(4190);
            await stage.SleepsUntilAsync(4200);
            stage.At(4200);
            await stage.SleepsUntilAsync(4260);
            using HubReceiving receiving = late.Receives();
            WentOut sent = await line.NextAsync();
            HubHandOver underWay = late.Current.ShouldNotBeNull();
            await stage.SleepsUntilAsync(4230);
            IsTold(stage, underWay).ShouldBeFalse();
            stage.Clock.LookFailsIn = "Need";

            goesOn.SetResult();

            await threads.DoneAsync(3);
            IsTold(stage, underWay).ShouldBeTrue();
            stage.SignIn.Rules.IsStopped.ShouldBeTrue();
            await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
            stage.Clock.LookFailsIn.ShouldBeNull();
        }
    }

    private static bool IsTold(SignInStage stage, HubHandOver call)
    {
        lock (stage.SignIn.Gate)
        {
            return call.IsToldToStop;
        }
    }

    /// <summary>The call to the hub fails before it has begun. The opening hears it, and nothing stays reserved.</summary>
    [Fact]
    public async Task SignInAsync_TheCallCannotBegin_HearsIt()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        line.OnOut = static () => throw new InvalidOperationException(MadeUp);

        (
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())
            )
        ).Message.ShouldBe(MadeUp);

        seat.Current.ShouldBeNull();
        line.OnOut = null;
        Task<HubTokenResult> again = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        (await again).IsTaken.ShouldBeTrue();
    }

    /// <summary>The same for the renewal alone. It was in vain there, and comes again after the pause.</summary>
    [Fact]
    public async Task Renewal_TheCallCannotBegin_ComesAgainAfterThePause()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        all[0].Line.OnOut = static () => throw new InvalidOperationException(MadeUp);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        await SignInStage.UntilAsync(() => all[0].Line.Count == 2);
        await _stage.IsOverAsync(all[0].Seat);
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3330);
        all[0].Line.OnOut = null;

        _stage.At(3330);

        (await _stage.AskedAsync()).Give("three", 7300);
        WentOut sent = await all[0].Line.NextAsync();
        (sent.Token, sent.At).ShouldBe(("three", 3330));
        sent.Take();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// The credential has answered, and right after that Spruit's clock fails. The strategy hears that the try was answered, since it was. The opening hears Spruit's
    /// mistake, and nothing of the token.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_TheClockFailsAfterTheAnswer_IsNoFailureOfTheCredential()
    {
        SetClock time = new();
        FailingClock clock = new(time);
        SignInStage stage = new(time, ofTheSignIn: clock);
        Task<TokenFetch> fetching = stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        AskedForToken asked = await stage.AskedAsync();
        await SignInStage.UntilAsync(() => time.Made > 0);
        FailsNext(clock);

        asked.Give("a secret", 3600);

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(fetching);
        clock.Failures.ShouldBe(1);
        heard.Message.ShouldBe(MadeUp);
        heard.ToString().ShouldNotContain("a secret");
        stage.Heard.Last().ShouldContain("Answered");
        stage.SignIn.Rules.Held.ShouldBeNull();
    }

    /// <summary>The credential fails with a text that nobody may see, and Spruit's clock fails right after. That text is in nothing that comes out.</summary>
    [Fact]
    public async Task EnsureAsync_TheClockFailsAfterTheCredential_SaysNothingOfIt()
    {
        SetClock time = new();
        FailingClock clock = new(time);
        SignInStage stage = new(time, ofTheSignIn: clock);
        Task<TokenFetch> fetching = stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        AskedForToken asked = await stage.AskedAsync();
        await SignInStage.UntilAsync(() => time.Made > 0);
        FailsNext(clock);

        asked.Fail(new InvalidOperationException("a secret"));

        InvalidOperationException heard = await Should.ThrowAsync<InvalidOperationException>(fetching);
        clock.Failures.ShouldBe(1);
        heard.Message.ShouldBe(MadeUp);
        heard.ToString().ShouldNotContain("a secret");
    }

    /// <summary>Whoever hands over throws before there is a task to wait for. The opening hears that, and nothing stays reserved.</summary>
    [Fact]
    public async Task SignInAsync_TheCallThrowsAtOnce_HearsIt()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        HubSeat seat = _stage.SignIn.On(static (_, _) => throw new InvalidOperationException(MadeUp), connection: 7);

        (
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())
            )
        ).Message.ShouldBe(MadeUp);

        seat.Current.ShouldBeNull();
    }

    /// <summary>The same for the renewal alone: it was in vain there, and the loop goes on.</summary>
    [Fact]
    public async Task Renewal_TheCallThrowsAtOnce_GoesOn()
    {
        bool throws = false;
        await _stage.WithAFetchedOneAsync("one", 3600);
        HubSeat seat = _stage.SignIn.On(
            (_, _) => throws ? throw new InvalidOperationException(MadeUp) : Task.FromResult<HubEnding?>(null),
            connection: 7
        );
        await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        using HubReceiving receiving = seat.Receives();
        await _stage.SleepsUntilAsync(60);
        throws = true;
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3330);
        throws = false;

        _stage.At(3330);

        (await _stage.AskedAsync()).Give("three", 7300);
        await SignInStage.UntilAsync(() => string.Equals(seat.Taken?.Token.Token, "three", StringComparison.Ordinal));
        (_stage.SignIn.Rules.IsStopped, receiving.HasToEnd.IsCompleted).ShouldBe((false, false));
    }

    /// <summary>
    /// The hub has taken the token, and the opening has heard it. Then the opening leaves the hand-over, which has ended by now, and the clock would fail. It is not asked:
    /// nothing may take the place of what the hub has said.
    /// </summary>
    [Fact]
    public async Task SignInAsync_TheClockWouldFailOnceItHasItsAnswer_KeepsThat()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        int looks = _stage.Clock.Looks;

        sent.Take();

        (await opening).IsTaken.ShouldBeTrue();
        // That is the one for the note of the answer. Nobody else is there who could look.
        _stage.Clock.Looks.ShouldBe(looks + 1);
    }

    /// <summary>A receiver that does not count any more is disposed of, and a connection ends that is over already. Neither asks the clock, so neither can fail by it.</summary>
    [Fact]
    public async Task Leaving_WhatIsOverAlready_AsksNoClock()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        all[0].Seat.End(HubEndingKind.Other);
        await _threads.DoneAsync(1);
        int looks = _stage.Clock.Looks;

        all[0].Receiving.Dispose();
        all[0].Seat.End(HubEndingKind.Other);

        _stage.Clock.Looks.ShouldBe(looks);
    }

    /// <summary>
    /// The thread pool refuses a renewal. Before the loop's run has ended, a receiver opens. It does not rely on that run, but begins another one: the failure was noted in
    /// the same step as the end of the renewal.
    /// </summary>
    [Fact]
    public async Task Receives_JustAfterThePoolRefusedARenewal_BeginsAnother()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        TaskCompletionSource<HubReceiving> came = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _stage.Clock.OnDispose = () =>
        {
            _stage.Clock.OnDispose = null;
#pragma warning disable IDISP004 // Whoever waits for it disposes of it.
            came.SetResult(all[0].Seat.Receives());
#pragma warning restore IDISP004
        };
        _threads.Before = static number =>
        {
            if (number == 2)
            {
                throw new InvalidOperationException(MadeUp);
            }
        };

        _stage.At(3300);

        using HubReceiving next = await SignInStage.SoonAsync(came.Task);
        await _threads.DoneAsync(1);
        (_stage.SignIn.Rules.IsStopped, _stage.SignIn.IsRenewing, _threads.Count).ShouldBe((false, true, 3));
    }

    /// <summary>
    /// The renewal's loop fails while the new token is being handed over on two connections, and neither call reacts to its stop. All others that tell such calls have
    /// come by before. So nobody comes by a second time, and whoever tells the one has to tell the other too.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsDuringTwoHandOvers_TellsBothCalls()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        HubReceiving[] receiving = new HubReceiving[2];
        StageLine[] lines = new StageLine[2];
        for (int i = 0; i < 2; i++)
        {
            (HubSeat seat, lines[i]) = _stage.Connection();
            // At once, so that this hand-over has told all before the opening goes on.
            lines[i].TakesAtOnce = true;
            (await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())).IsTaken.ShouldBeTrue();
            (await lines[i].NextAsync()).Token.ShouldBe("one");
            (lines[i].TakesAtOnce, lines[i].IsDeaf) = (false, true);
            receiving[i] = seat.Receives();
        }
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut first = await lines[0].NextAsync();
        WentOut second = await lines[1].NextAsync();
        // The loop has number 1, and this is the fetch.
        await _threads.DoneAsync(2);
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await SignInStage.UntilAsync(() => first.Stop.IsCancellationRequested && second.Stop.IsCancellationRequested);
        first.GiveUp();
        second.GiveUp();
        await _threads.DoneAsync(1);
        receiving[0].Dispose();
        receiving[1].Dispose();
    }

    /// <summary>
    /// The thread pool refuses the loop's very first run. After a mistake the read goes on, and after a lack of memory it ends. In both cases the next receiver begins
    /// another run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Receives_ThePoolRefusesTheRun_TheNextOneBegins(bool lacksMemory)
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        line.TakesAtOnce = true;
        await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        _threads.Before = number =>
        {
            if (number == 1)
            {
#pragma warning disable CA2201 // It stands for the runtime's own.
                throw lacksMemory ? new OutOfMemoryException(MadeUp) : new InvalidOperationException(MadeUp);
#pragma warning restore CA2201
            }
        };

        using HubReceiving first = seat.Receives();

        (first.HasToEnd.IsCompleted, _stage.SignIn.IsRenewing).ShouldBe((lacksMemory, false));
        using HubReceiving next = seat.Receives();
        (next.HasToEnd.IsCompleted, _stage.SignIn.IsRenewing, _threads.Count).ShouldBe((false, true, 2));
        await _stage.SleepsUntilAsync(60);
    }

    /// <summary>
    /// A repeat for the renewal falls due while an opening hands the same token over there, and nobody has looked since. So the renewal has waited for that too by the time
    /// it ends. If a mistake is made then, the renewal stops. Whether it waited is decided in that very step, so this breaks it off at each place.
    /// </summary>
    [Fact]
    public async Task HandOverEnded_ARepeatFellDueMeanwhile_AMistakeIsTheRenewals()
    {
        int stopped = 0;
        int place = 0;
        bool breaksOff = true;
        while (breaksOff)
        {
            place++;
            SignInStage stage = new();
            Reading[] all = await stage.ReadingAsync(connections: 2);
            all[1].Line.IsDeaf = true;
            MiscountedSeat odd = new();
            lock (stage.SignIn.Gate)
            {
                stage.SignIn.Rules.AddSeat(odd);
            }
            await stage.SleepsUntilAsync(60);
            stage.At(3300);
            (await stage.AskedAsync()).Give("two", 7200);
            (await all[1].Line.NextAsync()).Refuse(HubEndingKind.Other);
            (await all[0].Line.NextAsync()).Take();
            await stage.IsOverAsync(all[0].Seat);
            await stage.IsOverAsync(all[1].Seat);
            await stage.FetchIsOverAsync();
            await stage.SleepsUntilAsync(3330);
            Task<HubTokenResult> opening = stage.OpenAsync(all[1].Seat, await stage.WithTheHeldOneAsync());
            await all[1].Line.NextAsync();
            HubHandOver handOver = all[1].Seat.Current.ShouldNotBeNull();
            handOver.BackgroundUntil.ShouldBeNull();

            lock (stage.SignIn.Gate)
            {
                stage.Clock.Advance(TimeSpan.FromSeconds(31));
                odd.FailsAt = odd.Counts + place;
                stage.SignIn.HandOverEnded(handOver, new HubEnding(HubEndingKind.Other, HubStep.SignIn), failure: null);
                breaksOff = odd.HasFailed;
                odd.FailsAt = 0;
                if (breaksOff)
                {
                    stage.SignIn.Rules.IsStopped.ShouldBe(handOver.BackgroundUntil is not null);
                    stopped += stage.SignIn.Rules.IsStopped ? 1 : 0;
                }
            }
            (await opening).IsTaken.ShouldBeFalse();
        }
        stopped.ShouldBeGreaterThan(0);
    }

    /// <summary>The hub is closed, and whoever closed it keeps the sign-in. No token can be reached from that any more, and the last fetch keeps none.</summary>
    [Fact]
    public async Task Close_TheSignInIsKept_NoTokenIs()
    {
        SignInStage stage = new() { GivesAtOnce = 3600 };
        WeakReference token = await FetchedAsync(stage);

        stage.SignIn.Close();

        await SignInStage.UntilAsync(() =>
        {
            GC.Collect();
            return !token.IsAlive;
        });
        GC.KeepAlive(stage);
    }

    /// <summary>The same for a token that the credential gives only after that. The sign-in drops it, and keeps nothing of it.</summary>
    [Fact]
    public async Task Close_TheTokenComesLater_IsNotKept()
    {
        SignInStage stage = new();
        await stage.ReadingAsync(connections: 1);
        await stage.SleepsUntilAsync(60);
        stage.At(3300);
        WeakReference token = await GivesAfterTheEndAsync(stage);

        await SignInStage.UntilAsync(() =>
        {
            GC.Collect();
            return !token.IsAlive;
        });

        await stage.FetchIsOverAsync();
        GC.KeepAlive(stage);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> GivesAfterTheEndAsync(SignInStage stage)
    {
        AskedForToken asked = await stage.AskedAsync();
        // The stage keeps none of it itself.
        stage.Pending.Clear();
        stage.SignIn.Close();
        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        string token = new('t', 40);
        asked.Give(token, 9000);
        return new WeakReference(token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> FetchedAsync(SignInStage stage)
    {
        HubTokenUse use = new();
        (await stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel)).IsThere.ShouldBeTrue();
        return new WeakReference(use.Token.ShouldNotBeNull().Token.Token);
    }

    /// <summary>
    /// The hub is closed, and those who wait for a fetch are not told yet. An opening that comes in between begins none: neither the strategy nor the credential is asked for
    /// a hub that is closed.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_JustAfterTheHubWasClosed_AsksNobody()
    {
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.Close();
        }

        TokenFetch fetch = await SignInStage.SoonAsync(
            _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel)
        );

        (fetch.IsThere, fetch.End?.Reason, _stage.Asked).ShouldBe((false, RequestEndReason.Cancelled, 0));
        _stage.Heard.ShouldBeEmpty();
    }

    /// <summary>
    /// A renewal's fetch has brought nothing, and the strategy has not returned yet from hearing that. Meanwhile an opening begins the next fetch. Then the first one is
    /// over. Whoever comes after that joins the second one, and begins no third.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_TheFetchBeforeIsOverOnlyNow_JoinsTheNextOne()
    {
        await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken renewals = await _stage.AskedAsync();
        using Blocked ended = new();
        _stage.OnEnded = () =>
        {
            _stage.OnEnded = null;
            ended.Wait();
        };
        renewals.Fail();
        await ended.Reached;
        _stage.At(3600);
        Task<TokenFetch> second = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        AskedForToken asked = await _stage.AskedAsync();
        HubRenewal before = _stage.SignIn.Rules.Renewal.ShouldNotBeNull();
        ended.LetGo();
        await SignInStage.UntilAsync(() =>
        {
            lock (_stage.SignIn.Gate)
            {
                return !ReferenceEquals(_stage.SignIn.Rules.Renewal, before);
            }
        });

        Task<TokenFetch> third = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);

        asked.Give("two", 7200);
        (await SignInStage.SoonAsync(second)).IsThere.ShouldBeTrue();
        (await SignInStage.SoonAsync(third)).IsThere.ShouldBeTrue();
        // The first token, the renewal's and the second fetch's.
        _stage.Asked.ShouldBe(3);
    }

    /// <summary>
    /// The hub has refused a token to an opening, and is closed just then. Nobody has been woken yet. The opening looks at the fact, and not at a signal, and does not ask the
    /// credential for a hub that is closed.
    /// </summary>
    [Fact]
    public async Task SignInAsync_RefusedJustAfterTheHubWasClosed_AsksNobody()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.Close();
        }

        sent.Refuse();

        ((await opening).Ending?.Kind, _stage.Asked).ShouldBe((HubEndingKind.GivenUp, 1));
    }

    /// <summary>The same while the credential is being asked. It fails only after the hub was closed. The opening does not say then that there was no token.</summary>
    [Fact]
    public async Task SignInAsync_TheCredentialFailsAfterTheHubWasClosed_SaysThatItIsClosed()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.Close();
        }

        asked.Fail();

        ((await opening).Ending?.Kind).ShouldBe(HubEndingKind.GivenUp);
    }

    /// <summary>
    /// A renewal's fetch has brought nothing, and takes nobody any more, but the strategy has not returned yet. An opening comes, and Spruit's clock would fail in the step in
    /// which it tries to join. It does not try: it begins a fetch of its own, and hears nothing of one that is no matter of its own.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_TheFetchBeforeTakesNobodyAnyMore_HearsNothingOfIt()
    {
        SetClock time = new();
        FailingClock clock = new(time);
        SignInStage stage = new(time, ofTheSignIn: clock);
        await stage.ReadingAsync(connections: 1);
        await stage.SleepsUntilAsync(60);
        stage.At(3300);
        AskedForToken renewals = await stage.AskedAsync();
        using Blocked ended = new();
        stage.OnEnded = () =>
        {
            stage.OnEnded = null;
            ended.Wait();
        };
        renewals.Fail();
        await ended.Reached;
        stage.At(3600);
        await stage.SleepsUntilAsync(3660);
        // The opening looks at the time of day once, for the held token. The very next use of the clock is the one in the joining step, if there is such a step.
        // Otherwise it belongs to the opening's own new fetch, which no step of the old one has begun.
        int looks = time.Looks;
        bool isOver = false;
        clock.Fails = _ =>
        {
            if (isOver || time.Looks == looks)
            {
                return null;
            }
            isOver = true;
            return Environment.StackTrace.Contains(".Do(", StringComparison.Ordinal)
                ? new InvalidOperationException(MadeUp)
                : null;
        };

        Task<TokenFetch> fetching = stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);

        (await stage.AskedAsync()).Give("two", 7200);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        clock.Failures.ShouldBe(0);
        clock.Fails = null;
        ended.LetGo();
    }

    private static void FailsNext(FailingClock clock)
    {
        int next = clock.Uses + 1;
        clock.Fails = use => use == next ? new InvalidOperationException(MadeUp) : null;
    }

    /// <summary>A receiver that opens after the hub was closed does not count, and no loop begins for it. Otherwise the renewal would go on for a closed hub.</summary>
    [Fact]
    public async Task Receives_AfterTheHubWasClosed_DoesNotCount()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.SignIn.Close();
        await _threads.DoneAsync(1);

        using HubReceiving late = all[0].Seat.Receives();

        (_stage.SignIn.Rules.IsReceiving, _stage.SignIn.IsRenewing, _threads.Count).ShouldBe((false, false, 1));
    }

    /// <summary>
    /// The hub is closed while a renewal waits for the credential. The credential is told, and once it has returned, nothing holds the sign-in any more, nor what it
    /// knew.
    /// </summary>
    [Fact]
    public async Task Close_DuringARenewal_NothingHoldsTheSignIn()
    {
        (WeakReference signIn, AskedForToken asked) = await CloseDuringARenewalAsync();

        asked.Stop.IsCancellationRequested.ShouldBeTrue();
        asked.Give("late", 9000);

        await SignInStage.UntilAsync(() =>
        {
            GC.Collect();
            return !signIn.IsAlive;
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference SignIn, AskedForToken Asked)> CloseDuringARenewalAsync()
    {
        SignInStage stage = new();
        await stage.ReadingAsync(connections: 1);
        await stage.SleepsUntilAsync(60);
        stage.At(3300);
        AskedForToken asked = await stage.AskedAsync();
        stage.SignIn.Close();
        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        return (new WeakReference(stage.SignIn), asked);
    }
}
