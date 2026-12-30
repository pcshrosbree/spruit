using System.Runtime.ExceptionServices;
using Azure.Core;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tokens;

namespace Spruit.EventHubs.Live;

/// <summary>
/// The sign-in to one event hub, on all connections that read it: gets its token from the program's credential, hands it over before a receiver opens,
/// and renews it while one is open (decision 0110, points 4, 7, 14 and 18). <see cref="HubTokenRules"/> decides, and this does it.
/// </summary>
/// <remarks>
/// Each step on the rules is made under one lock, and calls nobody. The lock of the shared fetch is taken before this one, and never after it.
/// While a receiver is open, one loop begins what is due. Everything else only wakes it: a timer, and whoever has changed something.
/// <para>
/// Each fact stands in one place, in the rules or at the object that it is about. A step looks at the clock before it changes anything. If that fails, a step that
/// asks for something has changed nothing. One that says what has happened already notes it all the same.
/// </para>
/// </remarks>
internal sealed class HubSignIn
{
    /// <summary>What a token for Event Hubs is asked for.</summary>
    public const string Scope = "https://eventhubs.azure.net/.default";

    /// <summary>The time of day can be set anew, and no timer hears of that. So the loop looks at it at least this often.</summary>
    private static readonly TimeSpan s_longestSleep = TimeSpan.FromMinutes(1);

    private readonly string _hub;
    private readonly TimeProvider _clock;
    private readonly long _began;
    private readonly StorageMemory _memory;
    private readonly CredentialCalls _calls;
    private readonly SharedFetch<HubTokenAnswer> _fetch;
    private readonly Action<Func<Task>> _onAThread;

    /// <summary>Tells every fetch that somebody waits for that the hub was closed.</summary>
    private readonly HubClosingSignal _closing = new();

    /// <summary>The loop that renews. Null if none runs. One that finds another one here, or none, has been replaced or stopped, and only leaves.</summary>
    private Loop? _loop;

    /// <param name="credential">The program's. It stays the program's.</param>
    /// <param name="hub">The event hub's name.</param>
    /// <param name="memory">What is remembered of the live hub. It is never storage's.</param>
    /// <param name="strategy">Is asked before each fetch, but not about a token in the middle of a try.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="onAThread">
    /// Runs work on a thread of its own, and returns at once. It is here for the tests: they can refuse the work, hold it, and see when it is done. Null for the
    /// thread pool.
    /// </param>
    public HubSignIn(
        TokenCredential credential,
        string hub,
        StorageMemory memory,
        IRetryStrategy strategy,
        TimeProvider clock,
        Action<Func<Task>>? onAThread = null
    )
    {
        _hub = hub;
        _memory = memory;
        _clock = clock;
        _began = clock.GetTimestamp();
        _calls = new CredentialCalls(credential, Scope);
        _fetch = new SharedFetch<HubTokenAnswer>(RequestKind.GetToken, new Work(this), strategy, memory, clock);
        _onAThread = onAThread ?? OnThePool;
    }

    /// <summary>For each step on the rules.</summary>
    public Lock Gate { get; } = new();

    /// <summary>The loop runs, or is about to.</summary>
    public bool IsRenewing => _loop is not null;

    /// <summary>What is decided. Only under the lock.</summary>
    public HubTokenRules Rules { get; } = new();

    /// <summary>
    /// It begins with nothing of what the caller's thread carries along, such as the trace of one request: the work outlives the call that begins it.
    /// </summary>
    /// <exception cref="NotSupportedException">There is no thread pool here.</exception>
    private static void OnThePool(Func<Task> work) =>
#pragma warning disable MA0134 // Nothing comes out of it: all work here catches whatever is thrown in it.
        ThreadPool.UnsafeQueueUserWorkItem(static work => _ = work(), work, preferLocal: false);
#pragma warning restore MA0134

    /// <summary>This moment. For one step it is looked at once.</summary>
    public HubMoment Now => new(Elapsed, _clock.GetUtcNow());

    private TimeSpan Elapsed => _clock.GetElapsedTime(_began);

    /// <summary>This moment, for a step that says what has happened already. That is noted also if the clock fails.</summary>
    /// <param name="failure">Why there is none. Null if there is one.</param>
    private HubMoment? NowIfKnown(out Exception? failure)
    {
        failure = null;
        try
        {
            return Now;
        }
#pragma warning disable CA1031 // The step goes on without it, and then its caller says what has failed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = exception;
            return null;
        }
    }

    private static void ThrowIfAny(Exception? failure)
    {
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    /// <summary>A connection on which this hub is to be read.</summary>
    /// <param name="connection">The connection. It stays the caller's.</param>
    /// <param name="link">Hands tokens over on it.</param>
    public HubSeat On(HubConnection connection, HubTokenLink link)
    {
        HubSeat seat = new(this, (token, stop) => link.HandOverAsync(token, _hub, stop), connection.Number);
        // It hears of the connection's end through the thread pool, a moment later. If to ask for that fails, or it hears of the end before it is added, it never counts.
        // The connection can live on for other hubs. So when this one is closed, its token takes the callback off again, and nothing holds the hub.
        // And it keeps nothing of what the caller's thread carries along, such as the trace of one request.
        using AsyncFlowControl nothingAlong = ExecutionContext.SuppressFlow();
#pragma warning disable MA0134 // It ends with the connection or with the hub, and nobody waits for it.
        _ = connection.Ended.ContinueWith(
            static (ended, seat) =>
            {
                if (seat is HubSeat one)
                {
#pragma warning disable VSTHRD002, Ex0101 // It is over, so nobody waits, and it never fails.
                    HubConnectionEnd end = ended.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, Ex0101
                    one.End(end.Kind, end.Condition);
                }
            },
            seat,
            _closing.ToHandToACallThatWaits(),
            TaskContinuationOptions.DenyChildAttach,
            TaskScheduler.Default
        );
#pragma warning restore MA0134
        return Add(seat);
    }

    /// <param name="handOver">Hands a token over on the connection. It fails only for a lack of memory.</param>
    /// <param name="connection">The connection's number.</param>
    public HubSeat On(Func<AccessToken, CancellationToken, Task<HubEnding?>> handOver, long connection) =>
        Add(new HubSeat(this, handOver, connection));

    private HubSeat Add(HubSeat seat)
    {
        lock (Gate)
        {
            Rules.AddSeat(seat);
        }
        return seat;
    }

    /// <summary>
    /// Makes sure that a try to open has a token, before the strategy is asked about it, and again after a wait. A token that has not run out is
    /// enough. One that has run out when it comes is fetched once more, and then goes out all the same: the hub decides, since this machine's clock can be
    /// wrong.
    /// </summary>
    /// <param name="use">The try's token.</param>
    /// <param name="left">The time that is left for it. Null for no limit.</param>
    /// <param name="cancellationToken">The program's.</param>
    public async Task<TokenFetch> EnsureAsync(HubTokenUse use, TimeSpan? left, CancellationToken cancellationToken)
    {
        long began = _clock.GetTimestamp();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _closing.ToHandToACallThatWaits()
        );
        try
        {
            return await FindTokenAsync(use, left, began, stop.Token).ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the call goes on with nobody waiting for it, and the using may not let go of its stop.
            StopAndLetGo(stop);
            throw;
        }
    }

    /// <summary>Tells the work that nobody waits for it any more, and lets go of the source then. To do it twice does no harm.</summary>
    internal static void StopAndLetGo(CancellationTokenSource stop)
    {
        try
        {
#pragma warning disable MA0045 // It has to be done when this returns: after that, the source is let go of.
            stop.Cancel();
#pragma warning restore MA0045
        }
#pragma warning disable CA1031 // A best effort. An exception here would take the place of the lack of memory.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Whoever could be told has been told.
        }
        finally
        {
#pragma warning disable IDISP007 // Each caller has made it.
            stop.Dispose();
#pragma warning restore IDISP007
        }
    }

    /// <param name="use">The try's token.</param>
    /// <param name="left">The time that was left for it at the beginning. Null for no limit.</param>
    /// <param name="began">When that was.</param>
    /// <param name="stop">Fires if the program gives up, or the hub is closed.</param>
    private async Task<TokenFetch> FindTokenAsync(HubTokenUse use, TimeSpan? left, long began, CancellationToken stop)
    {
        RequestEnd? end = null;
        while (true)
        {
            bool isClosed = false;
            SharedEnd<HubTokenAnswer>? joined = await _fetch
                .JoinAsync(() => Need(use, out isClosed), () => Rest(left, began), stop)
                .ConfigureAwait(false);
            if (isClosed && joined is null)
            {
                TimeSpan waited = _clock.GetElapsedTime(began);
                return new TokenFetch(
                    IsThere: false,
                    new RequestEnd(RequestEndReason.Cancelled, waited, Tries: 0, LastFailure: null, Exception: null)
                );
            }
            if (joined is not { } part)
            {
                return new TokenFetch(IsThere: true, end);
            }
            end = new RequestEnd(part.End.Reason, part.End.Waited, part.Tries, part.LastFailure, part.End.Exception);
            if (part.End.Reason is not RequestEndReason.Answered)
            {
                return new TokenFetch(IsThere: false, end);
            }
            if (part.Answer?.Token is not { } token)
            {
                // A lack of memory ends the read, whatever token there is.
                return new TokenFetch(IsThere: false, end, LacksMemory: true);
            }
            lock (Gate)
            {
                use.TakeFetched(token, hadRunOut: token.LeftAt(Now) <= TimeSpan.Zero);
            }
        }
    }

    /// <summary>Whether this try needs a fetch. Another one can have brought a token just now, so this is asked under the fetch's lock.</summary>
    /// <param name="use">The try's token.</param>
    /// <param name="isClosed">The hub was closed, so none is needed. That is looked at here: whoever closes it stops the waits for a fetch a moment later.</param>
    private FetchNeed Need(HubTokenUse use, out bool isClosed)
    {
        lock (Gate)
        {
            isClosed = Rules.IsClosed;
            if (isClosed)
            {
                return FetchNeed.None;
            }
            HubMoment now = Now;
            if (HasTakenHeld(use, now))
            {
                return FetchNeed.None;
            }
            // What was fetched for this try is good for it, also if nobody holds it: the renewal that it was for can be over by now.
            bool hasItsOwn =
                use is { IsFetched: true, Token: { IsRefused: false } token }
                && (use.RunOut > 1 || token.LeftAt(now) > TimeSpan.Zero);
            return hasItsOwn ? FetchNeed.None : FetchNeed.ForGood;
        }
    }

    /// <summary>The try takes the token that is held, if that is good.</summary>
    public bool HasTakenHeld(HubTokenUse use)
    {
        lock (Gate)
        {
            return HasTakenHeld(use, Now);
        }
    }

    /// <summary>The same. Only under the lock.</summary>
    private bool HasTakenHeld(HubTokenUse use, HubMoment now)
    {
        if (Rules.GoodAt(now) is not { } held)
        {
            return false;
        }
        use.TakeHeld(held);
        return true;
    }

    private TimeSpan? Rest(TimeSpan? all, long began) =>
        all is { } limit ? TimeSpan.FromTicks(limit.Ticks - _clock.GetElapsedTime(began).Ticks) : null;

    /// <summary>
    /// Asks the credential for a token of one try, in the middle of it. The strategy is not asked, and nobody joins the call (decision 0090, point 6). As
    /// before a try, a token that has run out is fetched once more, and then goes out.
    /// </summary>
    /// <param name="stop">Tells the credential that nobody waits for it any more. It is the caller's own: what the credential does then can fail.</param>
    /// <returns>
    /// The token that was given, also if another one is held by now: the hub's word on this one is what the try is about. And whether it had run out when it came.
    /// Null if the credential has given none, and whether that was for a lack of memory.
    /// </returns>
    /// <param name="isOver">The try is over. It is looked at under the lock before the credential is asked once more, and goes by the facts.</param>
    public async Task<(HubToken? Token, bool HadRunOut, bool LacksMemory)> FetchForOneTryAsync(
        Func<bool> isOver,
        CancellationToken stop
    )
    {
        for (bool isLast = false; ; isLast = true)
        {
            AccessToken given;
            try
            {
                given = await _calls.AskAsync(demand: null, stop).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The program's credential runs here. Its exception can hold a secret, so it goes no further.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return (null, false, LackOfMemory.IsIn(exception));
            }
            _memory.TokenCame();
            lock (Gate)
            {
                HubToken token = new(given);
                bool hadRunOut = token.LeftAt(Now) <= TimeSpan.Zero;
                if (isLast || !hadRunOut || isOver())
                {
                    return (token, hadRunOut, false);
                }
            }
        }
    }

    /// <summary>A hand-over has ended. All that follows is decided in one step.</summary>
    /// <param name="handOver">It.</param>
    /// <param name="ending">Why the hub has not taken the token. Null if it has.</param>
    /// <param name="failure">What has failed, if there is no answer.</param>
    public void HandOverEnded(HubHandOver handOver, HubEnding? ending, Exception? failure)
    {
        bool lacksMemory = failure is not null && LackOfMemory.IsIn(failure);
        HubHandOverEnd end =
            lacksMemory ? HubHandOverEnd.LacksMemory
            : failure is not null ? HubHandOverEnd.Failed
            : ending is null ? HubHandOverEnd.Taken
            : ending is { Kind: HubEndingKind.TokenRefused } ? HubHandOverEnd.Refused
            : HubHandOverEnd.Failed;
        lock (Gate)
        {
            // What the hub has said is certain, whatever the rules make of it. So an opening goes on with it. It looks at them only once this lock is free.
            handOver.Tell(new HubTokenResult(ending, lacksMemory), lacksMemory ? null : failure);
            HubMoment? now = NowIfKnown(out Exception? mistake);
            try
            {
                Rules.HandOverEnded(handOver, end, now);
            }
#pragma warning disable CA1031 // Nobody stands above this. Without it, the renewal would not hear of its own mistake.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                mistake = exception;
            }
            // Only now: what was due by this moment decides whether the renewal waited for it.
            if (mistake is not null && handOver.BackgroundUntil is not null)
            {
                StopRenewing(mistake);
            }
            Wake();
        }
        TellAll();
    }

    /// <summary>An opening waits no longer for this hand-over, whether it has its answer or has given up.</summary>
    public void LeaveOpening(HubHandOver handOver)
    {
        Exception? failure;
        lock (Gate)
        {
            if (!HubTokenRules.IsUnderWay(handOver))
            {
                // It has ended. The clock could fail here, and must not take the place of what the hub has said.
                return;
            }
            HubMoment? now = NowIfKnown(out failure);
            Rules.LeaveOpening(handOver, now);
        }
        ThrowIfAny(failure);
    }

    /// <summary>
    /// A mistake of Spruit's own was made in the renewal. That could happen again and again, so it stops until the next receiver opens, and the reads go on with the
    /// token that they have. If memory was lacking, they end. It needs no memory, and looks at no clock. Only under the lock. The caller tells all once that is free.
    /// </summary>
    private void StopRenewing(Exception mistake)
    {
        Loop? loop = _loop;
        _loop = null;
        Rules.StopRenewing();
        if (LackOfMemory.IsIn(mistake))
        {
            EndReads();
        }
        Waiting.End(loop?.Sleeps);
    }

    /// <summary>
    /// The renewal has failed for want of memory. That ends every read that receives from this hub. An opening ends only if what it waits for itself has
    /// failed, and hears that from there. It needs no memory itself. Only under the lock.
    /// </summary>
    private void EndReads()
    {
        HubMoment? now = NowIfKnown(out _);
        try
        {
            Rules.DropReceivers(now);
        }
#pragma warning disable CA1031 // All have been told by now. Only the notes are left, and the next step writes those anew.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Nothing is left to do.
        }
    }

    /// <summary>This renewal has run out of memory. That ends the reads, once, also if it is over by now. Only under the lock.</summary>
    private void HasRunOut(HubRenewal renewal)
    {
        if (!renewal.HasRunOut)
        {
            renewal.HasRunOut = true;
            EndReads();
        }
    }

    /// <summary>The connection is over. Only under the lock.</summary>
    public void Leave(HubSeat seat)
    {
        if (seat.IsOver)
        {
            return;
        }
        HubMoment? now = NowIfKnown(out Exception? failure);
        try
        {
            Rules.EndSeat(seat, now);
        }
        finally
        {
            Wake();
        }
        ThrowIfAny(failure);
    }

    /// <summary>
    /// Closes the hub. Nobody waits for the credential or the hub then. A strategy that is being asked just now answers first, since an exception of its
    /// own goes before everything else. The connections stay for other hubs.
    /// </summary>
    public void Close()
    {
        lock (Gate)
        {
            Loop? loop = _loop;
            _loop = null;
            Rules.Close();
            // To go through it as a sequence would need memory.
            for (int i = 0; i < Rules.Seats.Count; i++)
            {
                (Rules.Seats[i] as HubSeat)?.HubIsClosed();
            }
            Waiting.End(loop?.Sleeps);
        }
        try
        {
            _closing.Tell();
        }
        finally
        {
            // Memory can be lacking to tell the one. The others hear it all the same.
            TellAll();
        }
    }

    /// <summary>
    /// Tells each call that nobody waits for any more to stop, and the renewal to leave its fetch if it has to. Whoever has changed something does this, once the
    /// lock is free. If memory is lacking to tell one of them, that one goes on until its own limit, and the others are told. So this never fails, and covers
    /// up nobody's answer.
    /// </summary>
    public void TellAll()
    {
        while (NextGivenUp() is { } givenUp)
        {
            TellIfItCan(givenUp.Stop);
        }
        if (WhoeverLeaves() is { } renewal)
        {
            TellIfItCan(renewal.Stop);
        }
    }

    /// <summary>Tells a call that nobody waits for it any more. If memory is lacking for that, whoever tells it goes on: the try does not wait for this.</summary>
    internal static void TellIfItCan(WorkStop stop)
    {
        try
        {
            stop.Tell();
        }
        catch (Exception exception) when (LackOfMemory.IsIn(exception))
        {
            // .NET puts it inside another exception if the work can't be queued. To tell it once more would do nothing: it counts as told by now, and nobody is called a
            // second time.
        }
    }

    /// <summary>The renewal, if it has to leave its fetch: nobody receives any more, or it has stopped. Null if there is none, or it goes on.</summary>
    private HubRenewal? WhoeverLeaves()
    {
        lock (Gate)
        {
            // A receiver can have come since the last one went, and then the renewal goes on.
            return Rules.Renewal is { } renewal && (renewal.HasToLeave || !Rules.IsReceiving) ? renewal : null;
        }
    }

    /// <summary>What is being handed over although nobody waits for it any more, and was not told yet. Null if there is nothing.</summary>
    private HubHandOver? NextGivenUp()
    {
        lock (Gate)
        {
            // To go through it as a sequence would need memory.
            for (int i = 0; i < Rules.Seats.Count; i++)
            {
                if ((Rules.Seats[i] as HubSeat)?.TakeGivenUp() is { } givenUp)
                {
                    return givenUp;
                }
            }
            return null;
        }
    }

    /// <summary>Something has changed, so the loop looks again. It needs no memory, and calls nobody.</summary>
    public void Wake()
    {
        lock (Gate)
        {
            Waiting.End(_loop?.Sleeps);
        }
    }

    /// <summary>A receiver is open on this connection. If no loop runs, one begins.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory. Then the receiver does not count.</exception>
    public void Opens(HubSeat seat, HubReceiving receiving)
    {
        Loop made = new();
        lock (Gate)
        {
            if (!Rules.AddReceiver(seat, receiving, Now))
            {
                return;
            }
            if (_loop is not null)
            {
                Wake();
                return;
            }
            _loop = made;
        }
        try
        {
            _onAThread(() => RenewAsync(made));
        }
#pragma warning disable CA1031 // It is the same for the reads as if the loop had begun and failed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            CannotRenew(made, exception);
        }
    }

    /// <summary>This receiver is over. The loop tells what nobody waits for any more.</summary>
    public void Closes(HubSeat seat, HubReceiving receiving)
    {
        Exception? failure;
        lock (Gate)
        {
            if (!seat.Receiving.Contains(receiving))
            {
                // All of them went for a lack of memory, or with the connection or the hub.
                return;
            }
            HubMoment? now = NowIfKnown(out failure);
            try
            {
                Rules.RemoveReceiver(seat, receiving, now);
            }
            finally
            {
                Wake();
            }
        }
        ThrowIfAny(failure);
    }

    /// <summary>This run of the loop could not begin, or has failed.</summary>
    private void CannotRenew(Loop loop, Exception exception)
    {
        lock (Gate)
        {
            HasFailed(loop, exception);
        }
        TellAll();
    }

    /// <summary>
    /// This run of the loop has failed. If it does not count any more, that is nobody's matter. A lack of memory ends the reads. After anything else, which is a
    /// mistake of Spruit's own, they go on with the token that they have. In both cases the next receiver begins another run. So this is noted in the step in which
    /// it fails: a receiver that opens after that must not rely on this run. Only under the lock.
    /// </summary>
    private void HasFailed(Loop loop, Exception exception)
    {
        if (!ReferenceEquals(_loop, loop))
        {
            return;
        }
        if (LackOfMemory.IsIn(exception))
        {
            _loop = null;
            EndReads();
        }
        else
        {
            StopRenewing(exception);
        }
    }

    /// <summary>One run of the loop.</summary>
    private sealed class Loop
    {
        /// <summary>Wakes it. It can be awake already, and null means that it has never slept.</summary>
        public TaskCompletionSource? Sleeps { get; set; }
    }

    /// <summary>Begins what is due, and sleeps until something else is, for as long as a receiver is open.</summary>
    private async Task RenewAsync(Loop loop)
    {
        ITimer? timer = null;
        try
        {
            timer = TimerOf(loop);
            while (BeginWhatIsDue(loop, timer) is { } sleeps)
            {
#pragma warning disable VSTHRD003 // Whoever wakes it needs no thread of this one.
                await sleeps.Task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            TellAll();
            LetGo(timer);
        }
#pragma warning disable CA1031 // The top of a task that belongs to nobody.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // It is here, and not in a using: if memory is lacking just as this method begins to wait, that may not let go of the timer.
            LetGo(timer);
            CannotRenew(loop, exception);
        }
    }

    /// <summary>Lets go of the timer of a run that is over. Why it is over is known, so nothing that goes wrong here counts.</summary>
    private static void LetGo(ITimer? timer)
    {
        try
        {
#pragma warning disable IDISP007 // The run has made it.
            timer?.Dispose();
#pragma warning restore IDISP007
        }
#pragma warning disable CA1031 // A best effort. An exception here would keep the reads from hearing why the run has failed.
        catch (Exception)
#pragma warning restore CA1031
        {
            // It has no period, so at most it wakes a later run once too often.
        }
    }

    /// <summary>What wakes this run when something is due by the time.</summary>
    private ITimer TimerOf(Loop loop)
    {
        lock (Gate)
        {
            try
            {
                return _clock.CreateTimer(_ => Wake(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            catch (Exception exception)
            {
                HasFailed(loop, exception);
                throw;
            }
        }
    }

    /// <summary>Begins all that is due by now.</summary>
    /// <returns>Ends when it is to be looked at again. Null if no receiver is open any more, or this loop has been stopped.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory to begin a renewal.</exception>
    private TaskCompletionSource? BeginWhatIsDue(Loop loop, ITimer timer)
    {
        TaskCompletionSource sleeps = new(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            // Whatever asks for memory comes first. What is reserved has to begin, or others would wait for it for ever.
            HubRenewal renewal = new();
            HubHandOver? givenUp;
            HubHandOver? due = null;
            bool begins = false;
            lock (Gate)
            {
                try
                {
                    if (!ReferenceEquals(_loop, loop))
                    {
                        return null;
                    }
                    HubMoment now = Now;
                    Rules.Settle(now);
                    givenUp = NextGivenUp();
                    if (givenUp is not null)
                    {
                        // It is told first, and then this looks again. So the loop never sleeps while a call goes on that nobody waits for.
                    }
                    else if ((due = Rules.TakeDue(now)) is not null)
                    {
                        // It begins once the lock is free.
                    }
                    else if (Rules.IsRenewalDue(now))
                    {
                        Rules.RenewalBegins(renewal);
                        begins = true;
                    }
                    else if (Rules.Receivers == 0)
                    {
                        _loop = null;
                        return null;
                    }
                    else
                    {
                        loop.Sleeps = sleeps;
                        TimeSpan next = Rules.NextIn(now) is { } time && time < s_longestSleep ? time : s_longestSleep;
                        timer.Change(RequestWait.DueIn(next), Timeout.InfiniteTimeSpan);
                    }
                }
                catch (Exception exception)
                {
                    HasFailed(loop, exception);
                    throw;
                }
            }
            if (givenUp is not null)
            {
                givenUp.Stop.Tell();
            }
            else if (due is not null)
            {
                (due.Seat as HubSeat)?.Begin(due);
            }
            else if (begins)
            {
                Begin(renewal, loop);
            }
            else
            {
                return sleeps;
            }
        }
    }

    /// <summary>
    /// Begins a renewal's fetch on a thread of its own. The strategy is the program's code and can block its thread, and the hand-overs do not wait for it.
    /// </summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory for that.</exception>
    private void Begin(HubRenewal renewal, Loop loop)
    {
        try
        {
            _onAThread(() => FetchAsync(renewal));
        }
        catch (Exception exception)
        {
            lock (Gate)
            {
                // Nobody else would ever say that this very one is over. Another run of the loop can count by now, or none.
                NoteOver(renewal, exception);
                // If it is this one, it has failed too. That is noted in the same step: a receiver that opens after it begins another run.
                HasFailed(loop, exception);
            }
            throw;
        }
    }

    /// <summary>One renewal's own part in the shared fetch. What comes of the fetch, the sign-in hears by itself.</summary>
    private async Task FetchAsync(HubRenewal renewal)
    {
        Exception? failure = null;
        try
        {
            if (
                await _fetch
                    .JoinAsync(() => Need(renewal), static () => null, renewal.Stop.Token, renewal)
                    .ConfigureAwait(false)
                is not null
            )
            {
                return;
            }
        }
#pragma warning disable CA1031 // The top of a task that belongs to nobody.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = exception;
        }
        // It had no part in any fetch, or its fetch has failed. In that case this was told already, and the next renewal can be under way by now.
        IsOver(renewal, failure);
        if (failure is not null)
        {
            // If memory is lacking just as this method begins to wait, its part in the fetch goes on. Now that it is over, nobody else would tell it.
            TellIfItCan(renewal.Stop);
        }
    }

    /// <summary>It is asked under the fetch's lock.</summary>
    private FetchNeed Need(HubRenewal renewal)
    {
        lock (Gate)
        {
            try
            {
                return !renewal.HasToLeave && Rules.IsRenewalNeeded(Now) ? FetchNeed.InBackground : FetchNeed.None;
            }
            catch (Exception exception) when (!LackOfMemory.IsIn(exception))
            {
                StopRenewing(exception);
                throw;
            }
        }
    }

    /// <summary>
    /// This renewal is over. If it was over before, that changes nothing, but for one thing: if it has run out of memory, the reads end, whoever says so first.
    /// </summary>
    private void IsOver(HubRenewal renewal, Exception? exception)
    {
        lock (Gate)
        {
            NoteOver(renewal, exception);
        }
        TellAll();
    }

    /// <summary>The same, without telling anybody. Only under the lock.</summary>
    private void NoteOver(HubRenewal renewal, Exception? exception)
    {
        if (exception is not null && LackOfMemory.IsIn(exception))
        {
            // It comes first: the renewal has not failed then, so there is no pause after it.
            HasRunOut(renewal);
        }
        if (!ReferenceEquals(Rules.Renewal, renewal))
        {
            return;
        }
        HubMoment? now = NowIfKnown(out Exception? mistake);
        try
        {
            Rules.RenewalIsOver(renewal, now);
        }
#pragma warning disable CA1031 // The shared fetch says this once, and nothing may come out of it there.
        catch (Exception another)
#pragma warning restore CA1031
        {
            mistake = another;
        }
        if (mistake is not null)
        {
            StopRenewing(mistake);
        }
        Wake();
    }

    /// <summary>What a call of the credential has brought.</summary>
    /// <param name="given">The token. Null if there was not enough memory for it.</param>
    /// <param name="sentAt">When the credential was asked.</param>
    /// <param name="cameAt">When it answered.</param>
    /// <param name="mistake">Why nobody knows when it answered: Spruit's clock has failed. Null if somebody does. It is never the credential's.</param>
    private sealed class HubTokenAnswer(AccessToken? given, TimeSpan sentAt, TimeSpan cameAt, Exception? mistake = null)
    {
        public AccessToken? Given => given;

        public Exception? Mistake => mistake;

        /// <summary>The token as the rules know it. Set in the step in which it counts, before anybody hears of it.</summary>
        public HubToken? Token { get; set; }

        /// <summary>
        /// A renewal has 30 seconds for the fetch and the hand-over. If an opening needed the token, the fetch could take as long as that had time,
        /// so the 30 seconds begin with the token.
        /// </summary>
        public TimeSpan DeliverBy(bool isNeeded) =>
            TimeSpan.FromTicks((isNeeded ? cameAt : sentAt).Ticks + HubTokenRules.LongestHandOver.Ticks);
    }

    /// <summary>One call of the credential as a try. An exception says that there is no token, and nothing else of it goes on.</summary>
    private sealed class Work(HubSignIn signIn) : ISharedWork<HubTokenAnswer>
    {
        /// <summary>Whoever begins a fetch needs it for good, but for the background. So no old token counts here.</summary>
        public TimeSpan? OptionalFor => null;

        /// <inheritdoc/>
        public async Task<TryAnswer<HubTokenAnswer>> SendAsync(CancellationToken stop)
        {
            TimeSpan sentAt = signIn.Elapsed;
            AccessToken given;
            try
            {
                given = await signIn._calls.AskAsync(demand: null, stop).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The program's credential runs here, and nothing else. Its exception can hold a secret, so it goes no further.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return LackOfMemory.IsIn(exception)
                    ? new TryAnswer<HubTokenAnswer>(
                        new TryOutcome(null),
                        new HubTokenAnswer(given: null, sentAt, sentAt)
                    )
                    : new TryAnswer<HubTokenAnswer>(new TryOutcome(RetryFailure.NoToken));
            }
            TimeSpan cameAt = sentAt;
            Exception? mistake = null;
            try
            {
                cameAt = signIn.Elapsed;
            }
#pragma warning disable CA1031 // The credential has answered, and the strategy hears that. After it, this is thrown as every mistake is when a token comes.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                mistake = exception;
            }
            return new TryAnswer<HubTokenAnswer>(
                new TryOutcome(null),
                new HubTokenAnswer(given, sentAt, cameAt, mistake)
            );
        }

        /// <inheritdoc/>
        /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
        public void Came(HubTokenAnswer answer, bool isUsed, FetchedFor whom)
        {
            lock (signIn.Gate)
            {
                Came(answer, isUsed, whom.IsNeeded, whom.Background as HubRenewal);
            }
        }

        /// <summary>The same, under the sign-in's lock.</summary>
        /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
        private void Came(HubTokenAnswer answer, bool isUsed, bool isNeeded, HubRenewal? renewal)
        {
            if (answer.Given is not { } given)
            {
                if (renewal is not null)
                {
                    signIn.HasRunOut(renewal);
                    signIn.Wake();
                }
                return;
            }
            signIn._memory.TokenCame();
            if (!isUsed)
            {
                return;
            }
            try
            {
                ThrowIfAny(answer.Mistake);
                answer.Token = signIn.Rules.TokenCame(given, answer.DeliverBy(isNeeded), signIn.Now, renewal);
            }
            catch (Exception mistake) when (!LackOfMemory.IsIn(mistake))
            {
                // The openings that wait for this token hear it from the fetch.
                if (renewal is not null && ReferenceEquals(signIn.Rules.Renewal, renewal))
                {
                    signIn.StopRenewing(mistake);
                }
                throw;
            }
            signIn.Wake();
        }

        /// <summary>Nothing: <see cref="Over"/> comes too, and says enough.</summary>
        public void FailedToRenew() { }

        /// <inheritdoc/>
        public void Over(Exception? exception, FetchedFor whom)
        {
            // Another fetch can be over at the same time, which was for openings alone, or for a renewal before this one.
            if (whom.Background is HubRenewal renewal)
            {
                signIn.IsOver(renewal, exception);
            }
            else
            {
                // The token that has come can have ended an attempt, and with it a call that only the renewal waited for.
                signIn.TellAll();
            }
        }
    }
}
