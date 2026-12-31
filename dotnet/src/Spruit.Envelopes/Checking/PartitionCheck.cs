using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>
/// Finds missing and repeated events of one partition by their numbers, as <c>spec/check.md</c> says. It is given every event that a read brings, in
/// the order of the partition. Its user sees to it that one call runs at a time.
/// </summary>
/// <remarks>
/// It keeps no text of an event. What it holds grows with the runs and the holes that there are, up to a bound, and is then used again. So an event
/// takes no memory from the heap once that has grown.
/// </remarks>
internal sealed class PartitionCheck
{
    internal const int MostHoles = 16;
    internal const int MostRuns = 100;

    private readonly int _mostHoles;
    private readonly int _mostRuns;

    /// <summary>
    /// The runs that are held stand in front, in no order. Behind them stand objects of forgotten runs, for the next ones. A run is found by going
    /// through the names. There are 109 at most, so a sender can't make that dear, whatever names it chooses.
    /// </summary>
    private readonly List<HeldRun> _runs = [];

    private int _heldCount;

    /// <summary>Counts what a run can have an event by, so that a later one has a higher value.</summary>
    private long _lastEvent;

    internal PartitionCheck()
        : this(MostHoles, MostRuns) { }

    /// <summary>For tests: with smaller limits, a few events reach them.</summary>
    /// <param name="mostHoles">So many holes a run has at most after each event, 1 or more.</param>
    /// <param name="mostRuns">So many runs are held at most after each event, 1 or more.</param>
    internal PartitionCheck(int mostHoles, int mostRuns)
    {
        _mostHoles = mostHoles;
        _mostRuns = mostRuns;
    }

    /// <summary>How many events had no envelope of ours and were no CloudEvent.</summary>
    internal long Ordinary { get; private set; }

    /// <summary>How many events were CloudEvents without a number of ours.</summary>
    internal long OtherCloudEvents { get; private set; }

    /// <summary>How many events have failed. From the first one on, a missing event may be one of them.</summary>
    internal long Failed { get; private set; }

    /// <summary>How many events were ours. If there was none, the silence of the check means nothing.</summary>
    internal long Ours => New + CameBefore + CannotTell;

    internal long New { get; private set; }

    internal long CameBefore { get; private set; }

    internal long CannotTell { get; private set; }

    /// <summary>How often a run was forgotten.</summary>
    internal long Forgotten { get; private set; }

    /// <summary>The runs that are held, in no order. They change with the next event.</summary>
    internal IEnumerable<HeldRun> Held => _runs.Take(_heldCount);

    /// <summary>Takes the next event of the partition. It never fails, whatever the event holds.</summary>
    /// <param name="envelope">What the reader of the fields has made of the event.</param>
    /// <param name="sequenceNumber">The event's place in the partition. It goes into the finding of a failed event, and nothing else rests on it.</param>
    /// <param name="findings">
    /// Gets what is to be said before the event, in its order. What was in it goes. Hand in the same list each time: it then has the room that it needs.
    /// </param>
    /// <returns>What is to be said of the event itself.</returns>
    internal Answer Take(in Envelope envelope, long sequenceNumber, List<Finding> findings) =>
        Take(envelope, sequenceNumber, findings, out _);

    /// <summary>Does the same, and says besides where a finding on the event itself belongs (CHECK-8).</summary>
    /// <param name="envelope">What the reader of the fields has made of the event.</param>
    /// <param name="sequenceNumber">The event's place in the partition.</param>
    /// <param name="findings">Gets what is to be said before the event.</param>
    /// <param name="ownFindings">So many findings are on earlier runs. Those on the event's own run stand behind them.</param>
    /// <returns>What is to be said of the event itself.</returns>
    internal Answer Take(in Envelope envelope, long sequenceNumber, List<Finding> findings, out int ownFindings)
    {
        findings.Clear();
        ownFindings = 0;
        if (envelope.TryGetNumbered(out NumberedEvent numbered))
        {
            return TakeOurs(numbered, findings, out ownFindings);
        }
        if (envelope.TryGetFailure(out EnvelopeFailure reason))
        {
            Failed++;
            findings.Add(
                new Finding
                {
                    Kind = FindingKind.Failed,
                    SequenceNumber = sequenceNumber,
                    Reason = reason,
                }
            );
        }
        else if (envelope.TryGetOtherCloudEvent(out _))
        {
            OtherCloudEvents++;
        }
        else
        {
            Ordinary++;
        }
        return Answer.None;
    }

    private Answer TakeOurs(in NumberedEvent numbered, List<Finding> findings, out int ownFindings)
    {
        HeldRun? own = Find(numbered.Run);
        if (own is not { HasNumberOne: true })
        {
            TakeStatement(numbered, findings);
        }
        ownFindings = findings.Count;
        // The statement never names the event's own run, so it is still held or not as before.
        own ??= TakeIn(numbered.Run, numbered.Number - 1, findings);
        own.LastEvent = ++_lastEvent;
        Answer answer = own.Arrive(numbered.Number, numbered.IsClosing);
        own.Report(numbered.Report.Confirmed, [], Failed > 0, findings);
        own.KeepToTheLimit(findings);
        while (_heldCount > _mostRuns)
        {
            ForgetOneBut(own);
        }
        switch (answer)
        {
            case Answer.New:
                New++;
                break;
            case Answer.CameBefore:
                CameBefore++;
                break;
            default:
                CannotTell++;
                break;
        }
        return answer;
    }

    /// <summary>What the event says of earlier runs (CHECK-4). Most events say nothing.</summary>
    private void TakeStatement(in NumberedEvent numbered, List<Finding> findings)
    {
        FieldText statement = numbered.Report.Statement;
        if (!statement.TryReadStatement(out bool wereMore, out int position))
        {
            return;
        }
        if (wereMore)
        {
            findings.Add(new Finding { Kind = FindingKind.MoreRuns, Run = numbered.Run });
        }
        Span<NumberRange> uncertain = stackalloc NumberRange[EndedRuns.MaxRanges];
        while (statement.TryReadEndedRun(ref position, uncertain, out NamedRun named))
        {
            HeldRun? run = Find(named.Run);
            if (run is null)
            {
                run = TakeIn(named.Run, named.Last, findings);
            }
            else
            {
                run.RaiseTo(named.Last);
                run.Report(named.Last, uncertain[..named.UncertainCount], Failed > 0, findings);
                run.KeepToTheLimit(findings);
            }
            run.LastEvent = ++_lastEvent;
        }
    }

    private HeldRun? Find(RunName name)
    {
        for (int i = 0; i < _heldCount; i++)
        {
            if (_runs[i].Name == name)
            {
                return _runs[i];
            }
        }
        return null;
    }

    private HeldRun TakeIn(RunName name, long highest, List<Finding> findings)
    {
        if (_heldCount == _runs.Count)
        {
            _runs.Add(new HeldRun(_mostHoles));
        }
        HeldRun run = _runs[_heldCount];
        _heldCount++;
        run.TakeIn(name, highest, findings);
        return run;
    }

    /// <summary>Forgets a closed run if there is one, and otherwise any. It is the one whose last event lies furthest back.</summary>
    /// <param name="own">The run of the event. It stays.</param>
    private void ForgetOneBut(HeldRun own)
    {
        int forgotten = -1;
        for (int i = 0; i < _heldCount; i++)
        {
            if (!ReferenceEquals(_runs[i], own) && (forgotten < 0 || GoesBefore(_runs[i], _runs[forgotten])))
            {
                forgotten = i;
            }
        }
        _heldCount--;
        (_runs[forgotten], _runs[_heldCount]) = (_runs[_heldCount], _runs[forgotten]);
        Forgotten++;
    }

    private static bool GoesBefore(HeldRun one, HeldRun other) =>
        one.IsClosed == other.IsClosed ? one.LastEvent < other.LastEvent : one.IsClosed;
}
