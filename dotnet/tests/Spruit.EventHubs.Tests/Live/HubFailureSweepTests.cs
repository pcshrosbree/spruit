using System.Collections.Concurrent;
using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tokens;
using Xunit;

#pragma warning disable VSTHRD003 // The tests answer what waits here, and wait for nothing on a thread that would have to do it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Shows the time of another clock, and fails at the uses that a test names.</summary>
internal sealed class FailingClock(TimeProvider clock) : TimeProvider
{
    private int _uses;
    private int _failures;

    /// <summary>What the use with this number throws. The first one has the number 1. Null for nothing.</summary>
    public Func<int, Exception?>? Fails { get; set; }

    public int Uses => Volatile.Read(ref _uses);

    /// <summary>So many uses have failed.</summary>
    public int Failures => Volatile.Read(ref _failures);

    public override long TimestampFrequency => clock.TimestampFrequency;

    public override long GetTimestamp()
    {
        Use();
        return clock.GetTimestamp();
    }

    public override DateTimeOffset GetUtcNow()
    {
        Use();
        return clock.GetUtcNow();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Use();
#pragma warning disable IDISP004 // The other one owns it from here on, and disposes of it.
        return new FailingTimer(this, clock.CreateTimer(callback, state, dueTime, period));
#pragma warning restore IDISP004
    }

    private void Use()
    {
        if (Fails?.Invoke(Interlocked.Increment(ref _uses)) is { } failure)
        {
            Interlocked.Increment(ref _failures);
            throw failure;
        }
    }

    private sealed class FailingTimer(FailingClock clock, ITimer timer) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            clock.Use();
            return timer.Change(dueTime, period);
        }

#pragma warning disable IDISP007 // It was made for this one alone.
        public void Dispose() => timer.Dispose();

        public ValueTask DisposeAsync() => timer.DisposeAsync();
#pragma warning restore IDISP007
    }
}

/// <summary>
/// One read of a hub in short, again and again, and each time something else fails: first each use of the clock and each count of the receivers alone, then two of
/// them. Whatever fails, nobody waits for ever, and the renewal goes on or begins again with the next receiver.
/// </summary>
public sealed class HubFailureSweepTests
{
    private const string MadeUp = "made up";
    private const string PauseTooMany = "the renewal needs a pause too many";
    private const string SceneTooLong = "the scene has not ended";

    /// <summary>A mistake, and a lack of memory.</summary>
    private static readonly bool[] s_kinds = [false, true];

    /// <summary>Of the pairs, each build plays every one whose number is a multiple of this. The environment can ask for all, with a one.</summary>
    private static readonly int s_step = int.TryParse(
        Environment.GetEnvironmentVariable("SPRUIT_HUB_PAIRS_STEP"),
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out int step
    )
        ? step
        : 97;

#pragma warning disable CA2201 // It stands for the runtime's own.
    private static Exception Failure(bool lacksMemory) =>
        lacksMemory ? new OutOfMemoryException(MadeUp) : new InvalidOperationException(MadeUp);
#pragma warning restore CA2201

    /// <summary>What fails in one run. A number of zero is none.</summary>
    internal readonly record struct Plan(
        int First,
        bool FirstLacksMemory,
        int Second = 0,
        bool SecondLacksMemory = false
    )
    {
        public Exception? At(int use) =>
            use == First ? Failure(FirstLacksMemory)
            : use == Second ? Failure(SecondLacksMemory)
            : null;

        /// <summary>No lack of memory is among them.</summary>
        public bool OnlyMistakes => !FirstLacksMemory && !(Second > 0 && SecondLacksMemory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClockFailsOnce_NobodyWaitsForEver(bool closes)
    {
        int uses = (await new Scene(default, miscountsAt: 0, closes).PlayAsync()).Uses;
        uses.ShouldBeGreaterThan(40);
        // Not every run needs as many uses, so there are some more.
        await EachAsync(
            from use in Enumerable.Range(1, uses + 10)
            from lacksMemory in s_kinds
            select new Scene(new Plan(use, lacksMemory), miscountsAt: 0, closes)
        );
    }

    [Fact]
    public async Task ClockFailsTwice_NobodyWaitsForEver()
    {
        int uses = (await new Scene(default, miscountsAt: 0, closes: false).PlayAsync()).Uses;
        IEnumerable<Plan> all =
            from first in Enumerable.Range(1, uses)
            from second in Enumerable.Range(first + 1, uses + 10 - first)
            from firstLacksMemory in s_kinds
            from secondLacksMemory in s_kinds
            select new Plan(first, firstLacksMemory, second, secondLacksMemory);
        await EachAsync(
            all.Where(static (_, number) => number % s_step == 0)
                .Select(static plan => new Scene(plan, miscountsAt: 0, closes: false))
        );
    }

    [Fact]
    public async Task CountFails_NobodyWaitsForEver()
    {
        int counts = (await new Scene(default, miscountsAt: 0, closes: false).PlayAsync()).Counts;
        counts.ShouldBeGreaterThan(40);

        await EachAsync(
            Enumerable
                .Range(1, counts + 10)
                .Select(static count => new Scene(default, miscountsAt: count, closes: false))
        );
    }

    [Fact]
    public async Task CountAndClockFail_NobodyWaitsForEver()
    {
        Scene whole = await new Scene(default, miscountsAt: 0, closes: false).PlayAsync();
        IEnumerable<(int Count, Plan Plan)> all =
            from count in Enumerable.Range(1, whole.Counts)
            from use in Enumerable.Range(1, whole.Uses + 10)
            from lacksMemory in s_kinds
            select (count, new Plan(use, lacksMemory));
        await EachAsync(
            all.Where(static (_, number) => number % s_step == 0)
                .Select(static one => new Scene(one.Plan, one.Count, closes: false))
        );
    }

    /// <summary>
    /// The control for the scene's own waiting. After each failure of the credential the renewal waits for the clock, and the scene moves it on. It does so twice at most,
    /// so that a pause too many is noticed.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task CredentialFailsAtARenewal_SceneWaitsForTwoPausesAtMost(int times, bool isEnough)
    {
        Scene scene = new(default, miscountsAt: 0, closes: false) { CredentialFails = times };

        Exception? failure = await Record.ExceptionAsync(scene.PlayAsync);

        (failure is null).ShouldBe(isEnough, failure?.Message);
        if (!isEnough)
        {
            failure.ShouldNotBeNull().Message.ShouldContain(PauseTooMany);
        }
        scene.CredentialFailedAt.ShouldBe(new double[] { 6900, 6930, 6960 }.Take(times));
    }

    /// <summary>
    /// The control for the limit on a scene as a whole. The credential blocks its thread, and nothing goes on. No single wait of the scene would say so if it were the
    /// scene's own thread.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomethingBlocksAThread_SceneEndsByItsLimit(bool isTheScenesOwn)
    {
        using Blocked credential = new();
        SetClock clock = new();
        Scene scene = new(default, miscountsAt: 0, closes: false)
        {
            LimitClock = clock,
            Blocks = isRenewal => isRenewal != isTheScenesOwn ? credential : null,
        };

        Task<Scene> playing = scene.PlayAsync();
        await credential.Reached;
        clock.Advance(Scene.Limit);
        Exception? failure = await Record.ExceptionAsync(() => playing);

        credential.LetGo();
        failure.ShouldNotBeNull().Message.ShouldContain(SceneTooLong);
        // Nothing else has held it up.
        await SignInStage.SoonAsync(scene.Playing);
    }

    private static async Task EachAsync(IEnumerable<Scene> scenes)
    {
        ConcurrentBag<Scene> played = [];
        await Parallel.ForEachAsync(scenes, SignInStage.Cancel, async (scene, _) =>
            played.Add(await scene.PlayAsync())
        );
        played.ShouldNotBeEmpty();
        int all = played.Count(static one => one.HasFailedAsPlanned);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{played.Count} runs: in {all} all has failed that was to fail, in {played.Count(static one => one.HasFailed) - all} only the first"
        );
        foreach (Scene one in played.Where(static one => !one.HasFailed))
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"nothing has failed in {one}");
        }
        // The control: most of what was to fail has failed.
        played.Count(static one => one.HasFailed).ShouldBeGreaterThan(played.Count / 2);
    }

    /// <summary>
    /// Two connections with a receiver each, whose token is renewed. Then two openings on a third one, of which one gives up. Then a receiver leaves, and a
    /// connection ends. Before that, the hub refuses the token to one more opening. At the end the hub is closed, or somebody receives once more.
    /// </summary>
    internal sealed class Scene
    {
        private readonly Plan _plan;
        private readonly bool _closes;
        private readonly int _miscountsAt;
        private readonly SignInStage _stage;
        private readonly FailingClock _clock;
        private readonly MiscountedSeat _miscounted;
        private readonly List<HubReceiving> _receiving = [];
        private readonly List<StageLine> _lines = [];

        /// <summary>The tokens that the hub has refused at an opening. The credential gives each text once.</summary>
        private readonly ConcurrentDictionary<string, bool> _refused = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _outOnceMore = new();
        private string _at = "at the beginning";
        private bool _hasOpenedAgain;

        /// <summary>An opening has heard what was to fail.</summary>
        private bool _hasHeard;

        public Scene(Plan plan, int miscountsAt, bool closes)
        {
            (_plan, _closes, _miscountsAt) = (plan, closes, miscountsAt);
            SetClock time = new();
            _clock = new FailingClock(time);
            _stage = new SignInStage(time, ofTheSignIn: _clock) { GivesAtOnce = 3600 };
            _clock.Fails = plan.At;
            _miscounted = new MiscountedSeat { FailsAt = miscountsAt };
            _stage.SignIn.Rules.AddSeat(_miscounted);
            _stage.OnAsked = () =>
            {
                Blocks?.Invoke(_stage.Asked > 1)?.Wait();
            };
        }

        /// <summary>So often the credential fails at the last renewal. Each time, a pause follows.</summary>
        public int CredentialFails { get; init; }

        /// <summary>When it did, by the scene's clock.</summary>
        public ConcurrentQueue<double> CredentialFailedAt { get; } = new();

        /// <summary>
        /// For all of it. It is longer than that of one wait, which can say more. It holds as long as the pool has a thread left. If it has none, <see cref="HungRun"/>
        /// ends the run.
        /// </summary>
        public static readonly TimeSpan Limit = OwnThread.Limit + TimeSpan.FromMinutes(1);

        /// <summary>What the limit goes by.</summary>
        public TimeProvider LimitClock { get; init; } = TimeProvider.System;

        /// <summary>What blocks the thread on which the credential is called, if anything. It gets whether the renewal is what calls.</summary>
        public Func<bool, Blocked?>? Blocks { get; init; }

        /// <summary>The scene itself. After its limit it can still go on.</summary>
        public Task Playing { get; private set; } = Task.CompletedTask;

        public int Uses { get; private set; }

        public int Counts { get; private set; }

        public bool HasFailed => _clock.Failures > 0 || _miscounted.HasFailed;

        /// <summary>All has failed that was to fail.</summary>
        public bool HasFailedAsPlanned =>
            _clock.Failures == (_plan.First > 0 ? 1 : 0) + (_plan.Second > 0 ? 1 : 0)
            && _miscounted.HasFailed == _miscountsAt > 0;

        public override string ToString() => $"{_plan}, miscounts at {_miscountsAt}, closes: {_closes}";

        public async Task<Scene> PlayAsync()
        {
            try
            {
                // On another thread, so that this one can see the limit also if the scene blocks its own.
                Playing = Task.Run(PlayAllAsync, SignInStage.Cancel);
                try
                {
                    await Playing.WaitAsync(Limit, LimitClock, SignInStage.Cancel);
                }
                catch (TimeoutException limit) when (!Playing.IsCompleted)
                {
                    LeftBehind.Observe(Playing);
                    // It can still go on. So this looks at nothing else of it.
                    throw new InvalidOperationException($"In the run with {this}, {_at}: {SceneTooLong}", limit);
                }
            }
            catch (Exception exception) when (Playing.IsCompleted)
            {
                throw new InvalidOperationException($"In the run with {this}, {Now()}: {exception.Message}", exception);
            }
            return this;
        }

        private async Task PlayAllAsync()
        {
            (HubSeat first, StageLine firstLine) = Connection(takesAtOnce: true);
            (HubSeat second, StageLine secondLine) = Connection(takesAtOnce: true);
            await OpenAsync(first);
            await OpenAsync(second);
            _at = "at the renewal";
            _stage.GivesAtOnce = _closes ? null : 7200;
            _stage.At(3300);
            await UntilAsync(() => _closes ? _stage.Asked == 2 : firstLine.Count > 1 && secondLine.Count > 1);
            _at = "at two openings";
            await TwoOpeningsAsync();
            if (!_closes)
            {
                _at = "at a refusal";
                await ARefusalAsync();
            }
            _at = "at the departures";
            Try(() => _receiving.LastOrDefault()?.Dispose());
            Try(() => first.End(HubEndingKind.Other));
            (Uses, Counts) = (_clock.Uses, _miscounted.Counts);
            _at = "at the end";
            if (_closes)
            {
                _stage.SignIn.Close();
                await IsClosedAsync(second);
            }
            else
            {
                (_clock.Fails, _miscounted.FailsAt) = (null, 0);
                await BeginsAgainAsync();
            }
            _at = "at the calls that nobody waits for";
            await SignInStage.UntilAsync(() =>
                _lines.TrueForAll(static line =>
                    line.All.All(static one => one.Answer.IsCompleted || one.Stop.IsCancellationRequested)
                )
            );
            _outOnceMore.ShouldBeEmpty();
            if (_plan.OnlyMistakes)
            {
                _receiving.TrueForAll(static one => !one.HasToEnd.IsCompleted).ShouldBeTrue();
            }
        }

        /// <summary>Where it stands.</summary>
        private string Now()
        {
            HubTokenRules rules = _stage.SignIn.Rules;
            return $"{_at}, at {_stage.Clock.GetElapsedTime(0).TotalSeconds}: asked {_stage.Asked}, held until {rules.Held?.RunsOutAt:T}, "
                + $"an attempt: {rules.Attempt is not null}, a renewal: {rules.Renewal is not null}, stopped: {rules.IsStopped}, "
                + $"renews: {_stage.SignIn.IsRenewing}, went out: {string.Join(' ', _lines.Select(static line => line.Count))}, "
                + $"on: {string.Join(' ', rules.Seats.Select(static seat => $"{seat.Receiving.Count}/{seat.Current?.Openings}/{seat.Taken?.RunsOutAt:T}"))}";
        }

        private (HubSeat Seat, StageLine Line) Connection(bool takesAtOnce)
        {
            (HubSeat seat, StageLine line) = _stage.Connection();
            line.TakesAtOnce = takesAtOnce;
            line.Hears = one =>
            {
                if (_refused.ContainsKey(one.Token) && !WasGivenUpBefore(seat))
                {
                    _outOnceMore.Enqueue(one.Token);
                }
            };
            _lines.Add(line);
            return (seat, line);
        }

        /// <summary>
        /// The call was reserved before the hub refused its token elsewhere, and given up then. Its thread was only late. The real link sends nothing any more, but this one
        /// here notes each call. What the rules choose after the refusal is not given up.
        /// </summary>
        private bool WasGivenUpBefore(HubSeat seat)
        {
            lock (_stage.SignIn.Gate)
            {
                return seat.Current is { IsGivenUp: true };
            }
        }

        /// <summary>An opening from its token to its receiver. It ends in each case.</summary>
        private async Task<bool> OpenAsync(HubSeat seat, CancellationToken? stop = null)
        {
            try
            {
                HubTokenUse use = new();
                TokenFetch fetch = await SignInStage.SoonAsync(
                    _stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel)
                );
                if (!fetch.IsThere || !(await _stage.OpenAsync(seat, use, stop)).IsTaken)
                {
                    return false;
                }
                _receiving.Add(seat.Receives());
                return true;
            }
            catch (Exception exception) when (IsMadeUp(exception))
            {
                _hasHeard = true;
                return false;
            }
        }

        /// <summary>Both wait for one hand-over on a connection where the hub takes its time. One gives up, and then the hub answers.</summary>
        private async Task TwoOpeningsAsync()
        {
            (HubSeat seat, StageLine line) = Connection(takesAtOnce: false);
            using CancellationTokenSource stop = new();
            Task<bool> stays = OpenAsync(seat);
            Task<bool> leaves = OpenAsync(seat, stop.Token);
            await UntilAsync(() => seat.Current is { Openings: 2 });
            await stop.CancelAsync();
            await SignInStage.SoonAsync(leaves);
            line.TakesAtOnce = true;
            Task waits = Task.WhenAll(stays, leaves);
            await SignInStage.UntilAsync(() =>
            {
                foreach (WentOut one in line.All.Where(static one => !one.Answer.IsCompleted))
                {
                    one.TryTake();
                }
                return waits.IsCompleted;
            });
            await waits;
        }

        /// <summary>
        /// The hub refuses the token to an opening, which then asks for another one. Once that opening has ended, whatever has failed meanwhile, the refused one goes out
        /// nowhere again.
        /// </summary>
        private async Task ARefusalAsync()
        {
            (HubSeat seat, StageLine line) = Connection(takesAtOnce: false);
            Task<bool> opening = OpenAsync(seat);
            await SignInStage.UntilAsync(() => opening.IsCompleted || !line.All.IsEmpty);
            string? refused = null;
            if (line.All.TryPeek(out WentOut? first))
            {
                refused = first.Token;
                line.TakesAtOnce = true;
                first.TryRefuse();
            }
            await SignInStage.SoonAsync(opening);
            if (refused is not null)
            {
                _refused[refused] = true;
            }
        }

        /// <summary>
        /// A receiver opens once more. After a pause its token is a new one, and later it is renewed in time. The renewal can be fetching just now, and what was to fail
        /// can hit that fetch. All who wait for it hear that, and this opening too. It has to hear it, or nothing excuses it, and then it opens at the second go.
        /// </summary>
        private async Task BeginsAgainAsync()
        {
            _stage.GivesAtOnce = 7200;
            (HubSeat seat, _) = Connection(takesAtOnce: true);
            _hasHeard = false;
            bool isOpen = await OpenAsync(seat);
            if (!isOpen && _hasHeard)
            {
                isOpen = await OpenAsync(seat);
            }
            isOpen.ShouldBeTrue();
            await RenewsAsync(seat, until: 7200, pausesAtMost: 3);
            _stage.GivesAtOnce = 10800;
            int left = CredentialFails;
            _stage.OnAsked = () =>
            {
                if (Interlocked.Decrement(ref left) >= 0)
                {
                    CredentialFailedAt.Enqueue(_stage.Clock.GetElapsedTime(0).TotalSeconds);
                    throw new InvalidOperationException(MadeUp);
                }
            };
            _stage.At(6900);
            await RenewsAsync(seat, until: 10800, pausesAtMost: 2);
            _receiving[^1].HasToEnd.IsCompleted.ShouldBeFalse();
        }

        /// <summary>
        /// Until the hub has taken a token there that lasts so long. What had failed before can be noted only now: in the fetch, on another thread. Its pause begins then,
        /// so the time goes on by one more pause, and by so many at most. And it can have stopped the renewal, or ended this read too. Then a receiver opens once more, as
        /// it would in a program, and that is the last time.
        /// </summary>
        /// <remarks>
        /// The clock moves only once all is quiet, and then to the moment that the rules name. This ends only then too, so that nothing is left over for the scene's next
        /// step. So a machine that gives the renewal no thread for a while fails nothing here, and a renewal that stands still does. What runs never waits for the clock in
        /// this scene: the credential, the strategy and the hub answer at once.
        /// </remarks>
        private async Task RenewsAsync(HubSeat seat, double until, int pausesAtMost)
        {
            _at = $"while the clock stood still for a token until {until}";
            for (int pauses = 0; ; pauses++)
            {
                Look look = default;
                await SignInStage.UntilAsync(() =>
                {
                    look = LookAt(seat, until);
                    if (look.NeedsReceiver)
                    {
                        _hasOpenedAgain = true;
                        _receiving.Add(seat.Receives());
                        return false;
                    }
                    return look.IsQuiet && (look.IsRenewed || look.Next is not null);
                });
                if (look.IsRenewed)
                {
                    return;
                }
                TimeSpan wait = look.Next.ShouldNotBeNull();
                pauses.ShouldBeLessThan(pausesAtMost, PauseTooMany);
                wait.ShouldBeLessThanOrEqualTo(HubTokenRules.Pause);
                _stage.At((_stage.Clock.GetElapsedTime(0) + wait).TotalSeconds);
            }
        }

        /// <summary>
        /// How the renewal stands, seen in one step. All is quiet if no fetch and no call of the hub runs, nothing is due, and the renewal has set its timer for what comes
        /// next. An attempt alone can wait for the clock, so it does not count as running.
        /// </summary>
        private Look LookAt(HubSeat seat, double until)
        {
            lock (_stage.SignIn.Gate)
            {
                HubTokenRules rules = _stage.SignIn.Rules;
                TimeSpan? next = rules.NextIn(_stage.SignIn.Now);
                bool isRenewed = LastsUntil(seat, until);
                bool runs = rules.Renewal is not null || rules.Seats.Any(static one => one.Current is not null);
                bool sleeps =
                    next is not { } time || _stage.Clock.WaitsAtMostUntil(_stage.Clock.GetElapsedTime(0) + time);
                // Only a renewal that is still to come needs another receiver. If this read has ended although its token was renewed, that has to be seen.
                bool needsReceiver =
                    !isRenewed && !_hasOpenedAgain && (rules.IsStopped || _receiving[^1].HasToEnd.IsCompleted);
                return new Look(isRenewed, needsReceiver, !runs && !(next <= TimeSpan.Zero) && sleeps, next);
            }
        }

        private readonly record struct Look(bool IsRenewed, bool NeedsReceiver, bool IsQuiet, TimeSpan? Next);

        /// <summary>Nothing goes out any more, the renewal has left its fetch, and nobody can open.</summary>
        private async Task IsClosedAsync(HubSeat seat)
        {
            _clock.Fails = null;
            await SignInStage.UntilAsync(() => _stage.Pending.All(static one => one.Stop.IsCancellationRequested));
            int count = _lines.Sum(static line => line.Count);
            (await OpenAsync(seat)).ShouldBeFalse();
            foreach (AskedForToken one in _stage.Pending.Where(static one => !one.Answer.IsCompleted))
            {
                one.Give("late", 7200);
            }
            await _stage.FetchIsOverAsync();
            HubTokenRules rules = _stage.SignIn.Rules;
            (rules.Held, rules.Attempt, rules.IsReceiving, _stage.SignIn.IsRenewing).ShouldBe(
                (null, null, false, false)
            );
            _lines.Sum(static line => line.Count).ShouldBe(count);
        }

        private static bool LastsUntil(HubSeat seat, double end) =>
            seat.Taken?.RunsOutAt == DateTimeOffset.UnixEpoch.AddSeconds(end);

        /// <summary>Until this is so, or something has failed: then it may never be.</summary>
        private Task UntilAsync(Func<bool> isSo) => SignInStage.UntilAsync(() => HasFailed || isSo());

        private static void Try(Action act)
        {
            try
            {
                act();
            }
            catch (Exception exception) when (IsMadeUp(exception))
            {
                // Whoever leaves hears it, and is gone all the same.
            }
        }

        private static bool IsMadeUp(Exception exception) => exception.Message is MadeUp or MiscountedSeat.Miscounted;
    }
}
