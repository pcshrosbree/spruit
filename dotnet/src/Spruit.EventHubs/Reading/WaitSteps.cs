using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>What is due once a partition's files have run out.</summary>
internal enum WaitStep
{
    /// <summary>List the files once more.</summary>
    List,

    /// <summary>Look in the hub for the last event.</summary>
    Check,

    /// <summary>Ask the hub for its newest event, since a check has brought nothing (decision 0192), or since the hub disagrees (decision 0187, point 12).</summary>
    Ask,

    /// <summary>Nothing, until <see cref="WaitSteps.Left"/> has gone by.</summary>
    Wait,

    /// <summary>Look in the hub once more, and go live also if it begins later: Capture seems to have stalled (<c>files-stalled</c>, ITEM-12).</summary>
    Switch,
}

/// <summary>How long a read waits at the end of the files.</summary>
/// <param name="BetweenLists">From the end of one listing to the next.</param>
/// <param name="BetweenChecks">The check interval: from the end of a check that has found nothing later, or of the question behind it, to the next (decisions 0067 and 0192).</param>
/// <param name="Silence">The silence time of the files: so long the hub may be ahead without a new file (decision 0067).</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct WaitTimes(TimeSpan BetweenLists, TimeSpan BetweenChecks, TimeSpan Silence);

/// <summary>
/// The rules for a read that is at the end of a partition's files and may go on in the hub (ITEM-12, ITEM-18). They say what to do next, and are told what has come
/// and how much time has gone by. They ask nobody and have no clock.
/// </summary>
/// <param name="times">How long to wait.</param>
/// <param name="remembered">The events that the read knows of, and hasn't come to. Checks and switches that bring nothing for now add theirs here. After any other change, <see cref="Look"/> has to hear of it.</param>
internal sealed class WaitSteps(WaitTimes times, RememberedEvents remembered)
{
    /// <summary>A listing since the files ran out has brought nothing.</summary>
    private bool _isListed;

    /// <summary>The listing that is due comes after the silence.</summary>
    private bool _isLastList;

    /// <summary>That listing has brought nothing either.</summary>
    private bool _isStalled;

    /// <summary>Since the end of the last listing, in ticks like the other two.</summary>
    private long _sinceList;

    /// <summary>Since the end of the last check, or of the question behind it. Null if the next check need not wait for the interval.</summary>
    private long? _sinceCheck;

    /// <summary>
    /// Since the end of the last check, or of the question behind it, as long as neither a listing nor another check may follow it. Without this rest, slow checks could shut out the silence, which stands still meanwhile (decision 0187,
    /// point 9). Null if there is none.
    /// </summary>
    private long? _rested;

    /// <summary>So long the files have brought no event although the hub is ahead.</summary>
    private long _silence;

    /// <summary>What to do now. It changes only when something is told.</summary>
    public WaitStep Step { get; private set; } = WaitStep.List;

    /// <summary>With <see cref="WaitStep.Wait"/>: so long nothing is due.</summary>
    public TimeSpan Left { get; private set; }

    /// <summary>The hub has another event under the number of the last one, and no check has found the last one there since (ITEM-18, "A mismatch").</summary>
    public bool Disagrees { get; private set; }

    /// <summary>A check has brought nothing, or has ended while the hub disagrees and has shown nothing later. The question for the newest event belongs to it, and is still due.</summary>
    private bool _isUnasked;

    /// <summary>
    /// The highest number that the hub has shown or named behind the last event, before it disagreed or since. It says nothing of the order, so it is no event to come. But the hub is ahead until the files have come that
    /// far.
    /// </summary>
    private long? _ahead;

    /// <summary>The last check couldn't reach the hub, so nobody knows whether it is ahead.</summary>
    private bool _isAway;

    /// <summary>A time without a new file counts: the hub is ahead, or nobody can tell a quiet partition from a stalled Capture, since the hub is away (decision 0110, point 12).</summary>
    private bool CanBeStalled => IsAhead || _isAway;

    /// <summary>The hub is ahead of the files. That it disagrees doesn't show that.</summary>
    private bool IsAhead => remembered.IsHubAhead || _ahead is not null;

    /// <summary>Time has gone by.</summary>
    /// <param name="time">How much.</param>
    /// <param name="isWaiting">The program was waiting for the next item. Only then the silence of the files counts (decision 0067, point 6), and not while a listing or a check is under way (decision 0187, point 10).</param>
    public void Passed(TimeSpan time, bool isWaiting)
    {
        _sinceList += time.Ticks;
        _sinceCheck += time.Ticks;
        _rested += time.Ticks;
        if (isWaiting && Step is WaitStep.Wait && CanBeStalled)
        {
            _silence += time.Ticks;
        }
        Decide();
    }

    /// <summary>The files that were there have run out, and they brought events.</summary>
    public void RanOut()
    {
        _isListed = false;
        _isStalled = false;
        _rested = null;
        Step = WaitStep.Wait;
        Decide();
    }

    /// <summary>The program gets events from a file.</summary>
    /// <param name="last">The number of the last one.</param>
    public void Given(long last)
    {
        _silence = 0;
        if (last >= _ahead)
        {
            _ahead = null;
        }
        Decide();
    }

    /// <summary>The remembered events have changed.</summary>
    public void Look() => Decide();

    /// <summary>A listing has brought no event.</summary>
    public void NothingNew()
    {
        _isListed = true;
        _isStalled = _isLastList;
        _sinceList = 0;
        Step = WaitStep.Wait;
        Decide();
    }

    /// <summary>A check has not found the last event, but a later one.</summary>
    public void FoundLater(KnownEvent later)
    {
        _isAway = false;
        if (Disagrees)
        {
            // Nothing of the hub is remembered until it has the last event again.
            _ahead = Math.Max(later.Number, _ahead ?? later.Number);
            _sinceCheck = 0;
        }
        else
        {
            remembered.Found(later);
            _sinceCheck = null;
        }
        Rest();
    }

    /// <summary>A switch after a stall was given up for a file, and it had brought this event.</summary>
    public void BroughtLater(KnownEvent later)
    {
        if (!Disagrees)
        {
            remembered.Brought(later);
        }
    }

    /// <summary>A check was given up: the hub has said nothing in time.</summary>
    /// <param name="isAway">No receiver was open by then.</param>
    public void FoundNothing(bool isAway)
    {
        _isAway = isAway;
        // No question follows if the hub is away, also if it disagreed before (decision 0192, points 1 and 2).
        _isUnasked = !isAway;
        _sinceCheck = 0;
        Rest();
    }

    /// <summary>The question for the hub's newest event is over, and the check behind which it was due is over with it.</summary>
    /// <param name="named">What the hub has named behind the last event of the read, also in an answer after which it was asked again. Nothing for any other answer, or none: that shows nothing.</param>
    public void Answered(KnownEvents named)
    {
        _isUnasked = false;
        if (!Disagrees)
        {
            // The read is in the files, and goes on there.
            remembered.Named(named.SinceFiles());
        }
        else if (named.Highest is { Number: var number })
        {
            _ahead = Math.Max(number, _ahead ?? number);
        }
        _sinceCheck = 0;
        Rest();
    }

    /// <summary>
    /// The read goes on in the hub. If it comes back to the files, a disagreement from before is over, and the time without a new file begins anew. What is remembered stays due.
    /// </summary>
    public void WentLive()
    {
        (Disagrees, _isUnasked, _ahead, _isAway) = (false, false, null, false);
        _silence = 0;
    }

    /// <summary>A check has found another event under the number of the last one.</summary>
    public void FoundAnother()
    {
        (Disagrees, _isUnasked, _isAway) = (true, true, false);
        if (remembered.HighestOfHub is { } known)
        {
            // The events are forgotten, but not that the hub was ahead: that can be the only sign of a loss (decision 0192, point 4).
            _ahead = Math.Max(known, _ahead ?? known);
        }
        remembered.ForgetHub();
        _sinceCheck = 0;
        Rest();
    }

    /// <summary>A check is over.</summary>
    private void Rest()
    {
        _rested = 0;
        // What has fallen due during the check waits like everything else.
        Step = WaitStep.Wait;
        Decide();
    }

    private void Decide()
    {
        if (Step is WaitStep.List)
        {
            // It can be under way. If the silence ends meanwhile, this listing began too early to be the last one.
            return;
        }
        if (_isUnasked)
        {
            Step = WaitStep.Ask;
            return;
        }
        bool isSilent = CanBeStalled && _silence >= times.Silence.Ticks;
        _isLastList = isSilent && !_isStalled;
        long untilRested = _rested is { } rested
            ? Math.Min(times.BetweenLists.Ticks, times.BetweenChecks.Ticks) - rested
            : 0;
        bool isListDue = !_isListed || (_sinceList >= times.BetweenLists.Ticks && !_isStalled);
        if (_isLastList || (isListDue && untilRested <= 0))
        {
            Step = WaitStep.List;
            return;
        }
        if (_isStalled)
        {
            Step = WaitStep.Switch;
            return;
        }
        long untilCheck =
            remembered.HoldsBackCheck ? long.MaxValue
            : _sinceCheck is { } since ? times.BetweenChecks.Ticks - since
            : 0;
        if (untilCheck <= 0)
        {
            Step = WaitStep.Check;
            return;
        }
        long untilList = Math.Max(times.BetweenLists.Ticks - _sinceList, untilRested);
        long untilStall = CanBeStalled ? times.Silence.Ticks - _silence : long.MaxValue;
        Step = WaitStep.Wait;
        Left = TimeSpan.FromTicks(Math.Min(untilList, Math.Min(untilCheck, untilStall)));
    }
}
