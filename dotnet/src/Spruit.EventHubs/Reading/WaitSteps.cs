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

    /// <summary>Ask the hub for its newest event, since it disagrees (decision 0187, point 12).</summary>
    Ask,

    /// <summary>Nothing, until <see cref="WaitSteps.Left"/> has gone by.</summary>
    Wait,

    /// <summary>Look in the hub once more, and go live also if it begins later: Capture seems to have stalled (<c>files-stalled</c>, ITEM-12).</summary>
    Switch,
}

/// <summary>How long a read waits at the end of the files.</summary>
/// <param name="BetweenLists">From the end of one listing to the next.</param>
/// <param name="BetweenChecks">The check interval: from the end of a check that has found nothing later to the next (decision 0067).</param>
/// <param name="Silence">The silence time of the files: so long the hub may be ahead without a new file (decision 0067).</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct WaitTimes(TimeSpan BetweenLists, TimeSpan BetweenChecks, TimeSpan Silence);

/// <summary>
/// The rules for a read that is at the end of a partition's files and may go on in the hub (ITEM-12, ITEM-18). They say what to do next, and are told what has come
/// and how much time has gone by. They ask nobody and have no clock.
/// </summary>
/// <param name="times">How long to wait.</param>
internal sealed class WaitSteps(WaitTimes times)
{
    /// <summary>A listing since the files ran out has brought nothing.</summary>
    private bool _isListed;

    /// <summary>The listing that is due comes after the silence.</summary>
    private bool _isLastList;

    /// <summary>That listing has brought nothing either.</summary>
    private bool _isStalled;

    /// <summary>Since the end of the last listing, in ticks like the other two.</summary>
    private long _sinceList;

    /// <summary>Since the end of the last check. Null if the next one need not wait for the interval.</summary>
    private long? _sinceCheck;

    /// <summary>
    /// Since the end of the last check, as long as neither a listing nor another check may follow it. Without this rest, slow checks could shut out the silence, which stands still meanwhile (decision 0187,
    /// point 9). Null if there is none.
    /// </summary>
    private long? _rested;

    /// <summary>So long the files have brought no event although the hub is ahead.</summary>
    private long _silence;

    /// <summary>What to do now. It changes only when something is told.</summary>
    public WaitStep Step { get; private set; } = WaitStep.List;

    /// <summary>With <see cref="WaitStep.Wait"/>: so long nothing is due.</summary>
    public TimeSpan Left { get; private set; }

    /// <summary>The lowest event behind the last one that a failed check has found in the hub. Null if the read has come to it, or past it.</summary>
    public EventPosition? Remembered { get; private set; }

    /// <summary>
    /// The event that the search for an offset has met in the hub, until the read has come to it, or past it. The hub was not asked for the last event then, so it can still have
    /// it, and this one holds back no check. A check's own find doesn't take its place: both stay due (decision 0172).
    /// </summary>
    public EventPosition? Searched { get; private set; }

    /// <summary>The later events that switches after a stall have brought, and that were given up for a file (decision 0187, point 6). They stand beside the other two, and hold back a check as the first does.</summary>
    public KnownEvents Brought { get; private set; }

    /// <summary>The hub has another event under the number of the last one, and no check has found the last one there since (ITEM-18, "A mismatch").</summary>
    public bool Disagrees { get; private set; }

    /// <summary>A check has ended while the hub disagrees, and has shown nothing later. The question for the newest event belongs to it, and is still due.</summary>
    private bool _isUnasked;

    /// <summary>
    /// The highest number that the hub has shown behind the last event while it disagrees. It says nothing of the order, so it is no event to come. But the hub is ahead until the files have come that far.
    /// </summary>
    private long? _ahead;

    /// <summary>The hub has only named a later event, and the files haven't come to it. So the hub was ahead, but that holds back no check (decision 0187, point 6). The caller sets it.</summary>
    public bool IsNamedAhead { get; set; }

    /// <summary>The last check couldn't reach the hub, so nobody knows whether it is ahead.</summary>
    private bool _isAway;

    /// <summary>A time without a new file counts: the hub is ahead, or nobody can tell a quiet partition from a stalled Capture, since the hub is away (decision 0110, point 12).</summary>
    private bool CanBeStalled => IsAhead || _isAway;

    /// <summary>The hub is ahead of the files. That it disagrees doesn't show that.</summary>
    private bool IsAhead =>
        Remembered is not null
        || Searched is not null
        || Brought.Lowest is not null
        || IsNamedAhead
        || _ahead is not null;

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
        if (last >= Remembered?.SequenceNumber)
        {
            Remembered = null;
        }
        if (last >= Searched?.SequenceNumber)
        {
            Searched = null;
        }
        if (last >= _ahead)
        {
            _ahead = null;
        }
        Decide();
    }

    /// <summary>The program has had, or heard of, all up to this number.</summary>
    public void Heard(long? last)
    {
        Brought = Brought.After(last);
        Decide();
    }

    /// <summary>The program gets this event of the hub, or a gap item that covers it.</summary>
    public void Settled(EventPosition known)
    {
        Remembered = Remembered == known ? null : Remembered;
        Searched = Searched == known ? null : Searched;
        Decide();
    }

    /// <summary>A listing has brought no event.</summary>
    public void NothingNew()
    {
        _isListed = true;
        _isStalled = _isLastList;
        _sinceList = 0;
        Step = WaitStep.Wait;
        Decide();
    }

    /// <summary>The search for an offset has met this event in the hub, and the files have the one of the start in front of it (ITEM-19).</summary>
    public void Met(EventPosition later) => Searched = later;

    /// <summary>A check has not found the last event, but a later one.</summary>
    public void FoundLater(EventPosition later)
    {
        _isAway = false;
        if (Disagrees)
        {
            // Nothing of the hub is remembered until it has the last event again.
            _ahead = Math.Max(later.SequenceNumber, _ahead ?? later.SequenceNumber);
            _sinceCheck = 0;
        }
        else
        {
            // If one from before is still due, the lower of the two is due first.
            Remembered = Remembered?.SequenceNumber < later.SequenceNumber ? Remembered : later;
            _sinceCheck = null;
        }
        Rest();
    }

    /// <summary>A switch after a stall was given up for a file, and it had brought this event.</summary>
    public void BroughtLater(EventPosition later)
    {
        if (!Disagrees)
        {
            Brought = Brought.With(later);
        }
    }

    /// <summary>A check was given up: the hub has said nothing in time.</summary>
    /// <param name="isAway">No receiver was open by then.</param>
    public void FoundNothing(bool isAway)
    {
        _isAway = isAway;
        _isUnasked = Disagrees;
        _sinceCheck = 0;
        Rest();
    }

    /// <summary>The question for the hub's newest event is over, and the check behind which it was due is over with it.</summary>
    /// <param name="later">The number of that event, if it is later than the last one of the read. Null for any other answer, or none: that shows nothing.</param>
    public void Answered(long? later)
    {
        _isUnasked = false;
        _ahead = later is { } number ? Math.Max(number, _ahead ?? number) : _ahead;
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
        (Remembered, Searched, Brought) = (null, null, default);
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
            Remembered is not null || Brought.Lowest is not null ? long.MaxValue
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
