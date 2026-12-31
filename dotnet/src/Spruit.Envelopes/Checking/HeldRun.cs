using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>What the check remembers of one run (CHECK-3). When the run is forgotten, the object is kept for the next one.</summary>
/// <param name="mostHoles">So many holes a run has at most after each event.</param>
internal sealed class HeldRun(int mostHoles)
{
    private Holes _holes = new(mostHoles);

    internal RunName Name { get; private set; }

    /// <summary>The first number that is still judged.</summary>
    internal long First { get; private set; }

    /// <summary>The highest number that is known of. It is 0 only until the first event of the run counts.</summary>
    internal long Highest { get; private set; }

    /// <summary>Each number of a hole up to here was in a finding, and none above it was. It is never above the highest number.</summary>
    internal long ReportedUpTo { get; private set; }

    /// <summary>When the run last had an event: a higher value is later.</summary>
    internal long LastEvent { get; set; }

    /// <summary>Whether an event with number 1 has arrived. A statement counts only before that.</summary>
    internal bool HasNumberOne { get; private set; }

    internal bool IsClosed { get; private set; }

    /// <summary>The holes, valid until the next event.</summary>
    internal ReadOnlySpan<NumberRange> Holes => _holes.All;

    /// <summary>Takes in a run of which nothing is known but its numbers up to one. They are <em>not checked</em>.</summary>
    /// <param name="name">The run.</param>
    /// <param name="highest">The number, or 0 if there is none.</param>
    /// <param name="findings">Gets the finding.</param>
    internal void TakeIn(RunName name, long highest, List<Finding> findings)
    {
        Name = name;
        First = 1;
        Highest = highest;
        ReportedUpTo = highest;
        HasNumberOne = false;
        IsClosed = false;
        _holes.Clear();
        if (highest > 0)
        {
            _holes.AddAbove(1, highest);
            findings.Add(NotChecked(1, highest));
        }
    }

    /// <summary>Counts an event of the run (CHECK-5, step 2).</summary>
    internal Answer Arrive(long number, bool isClosing)
    {
        HasNumberOne |= number == 1;
        IsClosed |= isClosing;
        if (number > Highest)
        {
            RaiseTo(number - 1);
            Highest = number;
            return Answer.New;
        }
        if (_holes.TryTakeOut(number))
        {
            return Answer.New;
        }
        return number < First ? Answer.CannotTell : Answer.CameBefore;
    }

    /// <summary>The run has numbers up to this one. Those that nobody knew of become part of a hole.</summary>
    internal void RaiseTo(long highest)
    {
        if (highest > Highest)
        {
            _holes.AddAbove(Highest + 1, highest);
            Highest = highest;
        }
    }

    /// <summary>
    /// Reports each number of a hole up to this one that was in no finding: as <em>given up</em> if it is uncertain, and as <em>missing</em>
    /// otherwise.
    /// </summary>
    /// <param name="upTo">The number. It is not above the highest one.</param>
    /// <param name="uncertain">The uncertain ranges, which rise.</param>
    /// <param name="hasFailed">Whether an event has failed before.</param>
    /// <param name="findings">Gets the findings.</param>
    internal void Report(long upTo, ReadOnlySpan<NumberRange> uncertain, bool hasFailed, List<Finding> findings)
    {
        if (upTo <= ReportedUpTo)
        {
            return;
        }
        foreach (NumberRange hole in _holes.All)
        {
            // The number is above the reported one, so that one is no longer the greatest, and one more can't go beyond a long.
            long from = Math.Max(hole.From, ReportedUpTo + 1);
            long to = Math.Min(hole.To, upTo);
            while (from <= to)
            {
                while (!uncertain.IsEmpty && uncertain[0].To < from)
                {
                    uncertain = uncertain[1..];
                }
                bool isUncertain = !uncertain.IsEmpty && uncertain[0].From <= from;
                long end = to;
                if (!uncertain.IsEmpty)
                {
                    end = Math.Min(to, isUncertain ? uncertain[0].To : uncertain[0].From - 1);
                }
                findings.Add(
                    new Finding
                    {
                        Kind = isUncertain ? FindingKind.GivenUp : FindingKind.Missing,
                        Run = Name,
                        Numbers = new NumberRange(from, end),
                        MayHaveFailed = hasFailed && !isUncertain,
                    }
                );
                if (end == to)
                {
                    // One more could go beyond a long.
                    break;
                }
                from = end + 1;
            }
        }
        ReportedUpTo = upTo;
    }

    /// <summary>Gives up the lowest hole if there is one more than the limit (CHECK-6).</summary>
    internal void KeepToTheLimit(List<Finding> findings)
    {
        if (!_holes.AreTooMany)
        {
            return;
        }
        NumberRange lowest = _holes.TakeLowest();
        // There is a higher hole, so one more can't go beyond a long.
        First = lowest.To + 1;
        if (lowest.To > ReportedUpTo)
        {
            findings.Add(NotChecked(Math.Max(lowest.From, ReportedUpTo + 1), lowest.To));
        }
    }

    private Finding NotChecked(long from, long to) =>
        new()
        {
            Kind = FindingKind.NotChecked,
            Run = Name,
            Numbers = new NumberRange(from, to),
        };
}
