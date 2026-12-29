using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>How a request's part in a shared fetch ended.</summary>
/// <param name="Reason">
/// The fetch's own end, or the request's: <see cref="RequestEndReason.TimeIsUp"/>, <see cref="RequestEndReason.WaitTooLong"/> or
/// <see cref="RequestEndReason.Cancelled"/>.
/// </param>
/// <param name="Waited">From when it joined until this was decided. It can hear of it later.</param>
/// <param name="Exception">What the strategy threw. It is the same one for all.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct MemberEnd(RequestEndReason Reason, TimeSpan Waited, Exception? Exception = null);

/// <summary>A request that waits for a shared fetch.</summary>
/// <param name="left">The time that it has. Null for no limit.</param>
/// <param name="background">
/// What the background wants, as it knows it itself. Then this only begins a fetch that nobody needs for good, and goes when somebody does. Null for everybody else.
/// </param>
internal class FetchMember(TimeSpan? left, object? background = null)
{
    /// <summary>It only begins a fetch that nobody needs for good, and goes when somebody does.</summary>
    public bool IsInBackground => background is not null;

    /// <summary>What the background wants, as it knows it itself. Null for everybody else.</summary>
    public object? Background => background;

    /// <summary>The time that it has from when it joins. Null for no limit.</summary>
    public TimeSpan? Limit => left;

    /// <summary>How it ended. Null while it waits.</summary>
    public MemberEnd? End { get; private set; }

    /// <summary>How many tries the fetch had made by its end.</summary>
    public long Tries { get; private set; }

    /// <summary>Why the fetch's last failed try had failed by then. Null if none had.</summary>
    public RetryFailure? LastFailure { get; private set; }

    /// <summary>When it joined, counted from the fetch's beginning.</summary>
    public TimeSpan JoinedAt { get; set; }

    /// <summary>Why it has to go, as soon as the strategy has returned. Null if it need not.</summary>
    public RequestEndReason? Mark { get; set; }

    /// <summary>What it has left at this moment. Null for no limit.</summary>
    public TimeSpan? LeftAt(TimeSpan elapsed) =>
        left is { } all ? TimeSpan.FromTicks(all.Ticks - (elapsed.Ticks - JoinedAt.Ticks)) : null;

    /// <summary>Ends its part.</summary>
    public void Finish(RequestEndReason reason, TimeSpan elapsed, RequestSteps fetch, Exception? exception = null)
    {
        End = new MemberEnd(reason, TimeSpan.FromTicks(elapsed.Ticks - JoinedAt.Ticks), exception);
        (Tries, LastFailure) = (fetch.Tries, fetch.LastFailure);
    }
}

/// <summary>
/// The requests that wait for one fetch, and all that is decided about it: who joins and who goes, how long a wait fits, and when the fetch
/// is over (decisions 0093, 0104 and 0107). For the strategy it is one request, whose order <see cref="RequestSteps"/> has.
/// </summary>
/// <remarks>
/// It has no clock, waits for nothing and calls nobody. Not for several threads at once: whoever uses it holds one lock for each step, and reads
/// the clock inside. So what one step has decided stays, and no other thread can decide it again.
/// <para>
/// While the strategy is being called, nobody goes. An exception of its goes before a limit or a cancellation that comes meanwhile, and nobody
/// knows of it before the call has returned.
/// </para>
/// </remarks>
/// <param name="number">The fetch's number.</param>
/// <param name="kind">What it is for.</param>
/// <param name="hub">What the hub remembers of the service.</param>
/// <param name="first">The request for which it begins. Without one, the first look would find a fetch that nobody needs.</param>
internal sealed class FetchMembers(long number, RequestKind kind, StorageMemory hub, FetchMember first)
{
    private readonly RequestSteps _steps = new(number, kind, hub);
    private readonly List<FetchMember> _members = [first];
    private readonly List<FetchMember> _gone = [];

    /// <summary>When the last wait that the strategy has granted began.</summary>
    private TimeSpan _waitsFrom;

    /// <summary>What to do now.</summary>
    public RequestStep Step => _steps.Step;

    /// <summary>What the strategy is told with the next call.</summary>
    public RetryContext Context => _steps.Context;

    /// <summary>What came of the wait that was granted, in <see cref="RequestStep.TellEnded"/>.</summary>
    public TryResult Result => _steps.Result;

    /// <summary>When the wait that was granted is over, in <see cref="RequestStep.Wait"/>.</summary>
    public TimeSpan WaitsUntil => Later(_waitsFrom, _steps.Wait);

    /// <summary>When the try is cut off, unless it is needed for good by then. Null if it is not.</summary>
    public TimeSpan? CutOffAt { get; private set; }

    /// <summary>Only the background has asked for it so far. Once another request has joined, it is needed for good, and this never comes back.</summary>
    public bool IsInBackground { get; private set; } = first.IsInBackground;

    /// <summary>
    /// What the background wants, if it has begun this, or has found it under way: the last one, if it came more than once. This stays, also once others need it.
    /// </summary>
    public object? Background { get; private set; } = first.Background;

    /// <summary>What the strategy threw, if that has ended the fetch.</summary>
    public Exception? Thrown => _steps.End?.Exception;

    /// <summary>Nobody joins any more. The strategy can still have to hear how the last wait ended.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>What was fetched has come, and the strategy has let it count.</summary>
    public bool HasAnswer => _steps.End?.Reason is RequestEndReason.Answered;

    /// <summary>The attempt to renew a token went out, and has brought nothing. So the next one comes only after a pause.</summary>
    public bool HasFailedToRenew { get; private set; }

    /// <summary>The strategy is being called, or is to be called next. What it says or throws goes before whatever comes meanwhile.</summary>
    private bool IsCalling => Step is RequestStep.AskWaitBefore or RequestStep.AskMaySend or RequestStep.TellEnded;

    /// <summary>The next moment at which something is over by the time alone. Null if there is none.</summary>
    public TimeSpan? NextLimit
    {
        get
        {
            TimeSpan? next = null;
            foreach (FetchMember member in _members)
            {
                if (member.Mark is null && member.Limit is { } limit)
                {
                    TimeSpan until = Later(member.JoinedAt, limit);
                    next = next < until ? next : until;
                }
            }
            return next;
        }
    }

    /// <summary><see cref="Abort"/> was called.</summary>
    private bool _hasFailed;

    /// <summary>One that has ended and has not been taken yet, in the order in which they ended. It can be told now. Null if there is none.</summary>
    /// <remarks>It needs no memory: a timer calls this, and if it threw there, the whole program would end.</remarks>
    public FetchMember? TakeGone()
    {
        List<FetchMember> from = _gone.Count == 0 && _hasFailed ? _members : _gone;
        if (from.Count == 0)
        {
            return null;
        }
        FetchMember gone = from[0];
        from.RemoveAt(0);
        return gone;
    }

    /// <summary>Lets a request join. If its time is up or a wait that is under way does not fit it, its part is over at once.</summary>
    /// <returns>False if the fetch is over, so that this request needs another one.</returns>
    public bool TryJoin(FetchMember member, RequestTime now)
    {
        // The end of a fetch is no matter of a request that comes after it, and neither is its last wait.
        Settle(now);
        if (IsClosed)
        {
            return false;
        }
        member.JoinedAt = now.Elapsed;
        Background = member.Background ?? Background;
        if (member.IsInBackground && !IsInBackground)
        {
            // Others need it for good already, and it comes without the background.
            Remove(member, RequestEndReason.NotNeeded, now);
        }
        else if (member.Limit <= TimeSpan.Zero)
        {
            Remove(member, RequestEndReason.TimeIsUp, now);
        }
        else if (Step is RequestStep.Wait && Rest(now) >= member.Limit)
        {
            Remove(member, RequestEndReason.WaitTooLong, now);
        }
        else
        {
            _members.Add(member);
            if (!member.IsInBackground)
            {
                EndBackground(now);
            }
        }
        return true;
    }

    /// <summary>Somebody needs the fetch for good, so it is no longer cut off, and the background goes: it must not keep the fetch alive for nobody.</summary>
    private void EndBackground(RequestTime now)
    {
        if (!IsInBackground)
        {
            return;
        }
        IsInBackground = false;
        CutOffAt = null;
        foreach (FetchMember member in _members)
        {
            if (member.IsInBackground)
            {
                member.Mark ??= RequestEndReason.NotNeeded;
            }
        }
        if (!IsCalling)
        {
            SendMarkedAway(now);
        }
    }

    /// <summary>A request goes: it was cancelled, or its limit is over. It changes nothing if it has ended already.</summary>
    public void Leave(FetchMember member, bool isCancelled, RequestTime now)
    {
        if (isCancelled)
        {
            // A cancellation goes before the end of the limit.
            member.Mark = RequestEndReason.Cancelled;
        }
        Settle(now);
    }

    /// <summary>Looks at what is over by now: limits, and the time of an attempt that nobody needs for good.</summary>
    public void Settle(RequestTime now)
    {
        MarkLate(now);
        if (IsCalling || IsClosed)
        {
            return;
        }
        // What was over first counts, also if this look comes late. If the last limit was over by then, the try was given up, and has not failed.
        if (Step is RequestStep.Send && CutOffAt is { } cut && cut <= now.Elapsed && IsAnybodyLeftAt(cut))
        {
            SendCancelledAway(now);
            TakeOutcome(new TryOutcome(RetryFailure.NoToken), now);
            return;
        }
        SendMarkedAway(now);
    }

    /// <summary>
    /// Whether somebody still waited then who has not been cancelled since. If the program cancels and nobody else waits, the attempt was given up, and no
    /// pause begins, also if its time was over by then and nobody had acted on that (decision 0107, point 4).
    /// </summary>
    private bool IsAnybodyLeftAt(TimeSpan moment)
    {
        foreach (FetchMember member in _members)
        {
            if (member.Mark is not RequestEndReason.Cancelled && !(member.LeftAt(moment) <= TimeSpan.Zero))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The old token is no longer good, or will have run out when the try would be cut off. So the try goes on (decision 0107, point 4). A cut-off that
    /// has been acted on stays.
    /// </summary>
    public void IsNotCutOff() => CutOffAt = null;

    /// <summary>The fetch can ask for its next wait.</summary>
    public void Ready(RequestTime now)
    {
        Settle(now);
        if (Step is RequestStep.Prepare)
        {
            _steps.Ready(Shared(now));
            CloseIfSettled(now);
        }
    }

    /// <summary>The strategy has answered <see cref="RequestStep.AskWaitBefore"/>.</summary>
    public void Granted(TimeSpan? wait, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.AskWaitBefore);
        MarkLate(now);
        if (wait is { } granted)
        {
            foreach (FetchMember member in _members)
            {
                if (member.Mark is null && granted > TimeSpan.Zero && granted >= member.LeftAt(now.Elapsed))
                {
                    member.Mark = RequestEndReason.WaitTooLong;
                }
            }
        }
        // While the old token is good, a wait ends the fetch here, for all, and is too long for nobody (decision 0107, point 3). If it fits nobody, the
        // longest time that is left says so here too. If nobody stays, that time is zero, and nothing goes out.
        _steps.Granted(wait, Shared(now));
        _waitsFrom = now.Elapsed;
        CloseIfSettled(now);
        GoOn(now);
    }

    /// <summary>The wait is over.</summary>
    public void WaitIsOver(RequestTime now)
    {
        Settle(now);
        if (Step is RequestStep.Wait)
        {
            _steps.WaitIsOver(Shared(now));
            CloseIfSettled(now);
        }
    }

    /// <summary>The strategy has answered <see cref="RequestStep.AskMaySend"/>.</summary>
    public void MayGo(bool yes, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.AskMaySend);
        MarkLate(now);
        _steps.MayGo(yes, Shared(now));
        CutOffAt =
            Step is RequestStep.Send && now.IsOptional ? Later(now.Elapsed, RequestSteps.LongestOptionalTry) : null;
        CloseIfSettled(now);
        GoOn(now);
    }

    /// <summary>The try is over. It changes nothing if the fetch has gone on without it.</summary>
    /// <remarks>What has come counts before a limit that nobody has acted on yet (decision 0093, point 8).</remarks>
    /// <returns>Whether it counts.</returns>
    public bool TryIsOver(TryOutcome outcome, TimeSpan cameAt, RequestTime now)
    {
        if (Step is not RequestStep.Send || CutOffAt < cameAt)
        {
            Settle(now);
            return false;
        }
        TakeOutcome(outcome, now);
        return true;
    }

    private void TakeOutcome(TryOutcome outcome, RequestTime now)
    {
        CutOffAt = null;
        // Also if the limits of all are over by now: then the fetch ends by them, but the attempt has failed all the same.
        HasFailedToRenew = outcome.Failure is not null && now.IsOptional;
        _steps.TryIsOver(outcome, Shared(now));
        CloseIfSettled(now);
        if (_steps.Settled is null)
        {
            // Another try would follow. That is no matter of those whose time was over before the strategy hears of this one.
            MarkLate(now);
            SendMarkedAway(now);
        }
    }

    /// <summary>The strategy has returned from <see cref="RequestStep.TellEnded"/>.</summary>
    public void Told(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.TellEnded);
        MarkLate(now);
        _steps.Told(Shared(now));
        CloseIfSettled(now);
        GoOn(now);
    }

    /// <summary>The pause after a no is over.</summary>
    public void PauseIsOver(RequestTime now)
    {
        if (Step is RequestStep.Pause)
        {
            _steps.PauseIsOver(Shared(now));
            CloseIfSettled(now);
        }
    }

    /// <summary>The strategy has thrown. This goes before a limit that is over by now, so nothing else is looked at first.</summary>
    public void Threw(Exception exception, RequestTime now)
    {
        _steps.Threw(exception, Shared(now));
        CloseIfSettled(now);
        GoOn(now);
    }

    /// <summary>
    /// The fetch has failed for a reason that no rule foresees, and no step may follow. Those that still waited are among those that have gone, but have no
    /// end: whoever tells them says why.
    /// </summary>
    /// <remarks>It needs no memory, since a lack of that can be the reason.</remarks>
    public void Abort() => _hasFailed = true;

    /// <summary>A moment later by this time. It cannot overflow.</summary>
    private static TimeSpan Later(TimeSpan moment, TimeSpan time) =>
        TimeSpan.FromTicks(moment.Ticks > long.MaxValue - time.Ticks ? long.MaxValue : moment.Ticks + time.Ticks);

    /// <summary>What is left of the wait that is under way. Lengths are compared, since its end can be later than the clock can count.</summary>
    private TimeSpan Rest(RequestTime now) =>
        TimeSpan.FromTicks(_steps.Wait.Ticks - (now.Elapsed.Ticks - _waitsFrom.Ticks));

    /// <summary>The fetch's time: what is left is the longest time that anybody has who stays.</summary>
    private RequestTime Shared(RequestTime now)
    {
        TimeSpan? longest = TimeSpan.Zero;
        foreach (FetchMember member in _members)
        {
            if (member.Mark is null or RequestEndReason.WaitTooLong)
            {
                TimeSpan? left = member.LeftAt(now.Elapsed);
                longest =
                    left is null || longest is null ? null
                    : left > longest ? left
                    : longest;
            }
        }
        return now with { Left = longest };
    }

    private void MarkLate(RequestTime now)
    {
        foreach (FetchMember member in _members)
        {
            if (member.LeftAt(now.Elapsed) <= TimeSpan.Zero)
            {
                member.Mark ??= RequestEndReason.TimeIsUp;
            }
        }
    }

    /// <summary>After a call of the strategy: those that were marked meanwhile go, and all others if the fetch is over.</summary>
    private void GoOn(RequestTime now)
    {
        if (_steps.End is { } end)
        {
            foreach (FetchMember member in _members)
            {
                // A cancellation goes before every other error, but not before what the strategy threw (decision 0104, point 1).
                bool isCancelled =
                    member.Mark is RequestEndReason.Cancelled
                    && end.Reason is not (RequestEndReason.Answered or RequestEndReason.StrategyThrew);
                member.Finish(
                    isCancelled ? RequestEndReason.Cancelled : OwnEnd(member, end.Reason),
                    now.Elapsed,
                    _steps,
                    end.Exception
                );
                _gone.Add(member);
            }
            _members.Clear();
        }
        else if (_steps.Settled is null)
        {
            SendMarkedAway(now);
        }
    }

    /// <summary>A fetch that ended since nobody was left has no end of its own for them: each has its own.</summary>
    private static RequestEndReason OwnEnd(FetchMember member, RequestEndReason end) =>
        end is RequestEndReason.Cancelled or RequestEndReason.TimeIsUp or RequestEndReason.WaitTooLong
            ? member.Mark ?? end
            : end;

    /// <summary>Those that were cancelled before the strategy hears of the try need not wait for it. Somebody else is still there.</summary>
    private void SendCancelledAway(RequestTime now)
    {
        for (int i = _members.Count - 1; i >= 0; i--)
        {
            if (_members[i].Mark is RequestEndReason.Cancelled)
            {
                Remove(_members[i], RequestEndReason.Cancelled, now);
                _members.RemoveAt(i);
            }
        }
    }

    private void SendMarkedAway(RequestTime now)
    {
        for (int i = _members.Count - 1; i >= 0; i--)
        {
            if (_members[i].Mark is { } reason)
            {
                Remove(_members[i], reason, now);
                _members.RemoveAt(i);
            }
        }
        if (_members.Count == 0 && !IsClosed)
        {
            // Nobody needs it any more. If a wait was granted, the strategy still hears of its end.
            _steps.Stop(isCancelled: true, Shared(now));
            IsClosed = true;
        }
    }

    private void Remove(FetchMember member, RequestEndReason reason, RequestTime now)
    {
        member.Finish(reason, now.Elapsed, _steps);
        _gone.Add(member);
    }

    /// <summary>
    /// Once the fetch has its end, nobody joins, also if the strategy has yet to hear of it. Only a token that has come is for whoever joins until
    /// it is held.
    /// </summary>
    private void CloseIfSettled(RequestTime now)
    {
        if (Step is RequestStep.Done || _steps.Settled is not (null or RequestEndReason.Answered))
        {
            IsClosed = true;
        }
        if (Step is RequestStep.Done)
        {
            GoOn(now);
        }
    }
}
