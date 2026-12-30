using System.Globalization;
using System.Text;

namespace Spruit.Envelopes.Counting;

/// <summary>What the object that counts remembers (COUNT-1), and what each end of a send does to it. Its user sees to it that one call runs at a time.</summary>
/// <param name="greatest">The greatest number that an event can get. Only a test gives another one than ENV-1 does.</param>
internal sealed class RunMemory(long greatest)
{
    /// <summary>So many earlier runs are named at most.</summary>
    private const int MostNamed = 8;

    /// <summary>The earlier runs, the one that ended first at the front. All places are there from the start, so that to note an end needs no memory.</summary>
    private readonly EndedRun[] _earlier = new EndedRun[MostNamed];

    private int _earlierCount;
    private bool _wereMore;
    private string? _lastSource;
    private bool _wasClosingLast;

    /// <summary>The name of the open run, or null if the next event begins a new one.</summary>
    internal string? OpenRun { get; private set; }

    /// <summary>The last number of the open run that was confirmed. It is 0 only if no run is open.</summary>
    internal long Confirmed { get; private set; }

    /// <summary>The <c>source</c> for a closing event, or null if there is nothing to close (COUNT-9).</summary>
    internal string? SourceToClose => _wasClosingLast ? null : _lastSource;

    /// <summary>Whether there is a number for one more event in a batch that has this many.</summary>
    internal bool HasNumberAfter(long events) => events < greatest - Confirmed;

    /// <summary>How the earlier runs ended, in the form of ENV-4, or null if there is none to name.</summary>
    internal string? DescribeEarlier()
    {
        if (_earlierCount == 0)
        {
            return null;
        }
        StringBuilder text = new(_wereMore ? "more" : "all");
        foreach (EndedRun one in _earlier.AsSpan(0, _earlierCount))
        {
            _ = text.Append(CultureInfo.InvariantCulture, $";{one.Run},{one.Confirmed},{one.Last}");
            if (one.Confirmed < one.Last)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $",{one.Confirmed + 1}-{one.Last}");
            }
        }
        return text.ToString();
    }

    /// <summary>Notes how the send of a batch ended (COUNT-6). It can't fail.</summary>
    /// <param name="run">The run to which the batch belongs.</param>
    /// <param name="events">How many events it has, at least one.</param>
    /// <param name="source">The <c>source</c> of the last one.</param>
    /// <param name="isConfirmed">Whether the hub has confirmed it. Otherwise nobody knows.</param>
    internal void NoteBatch(string run, long events, string source, bool isConfirmed)
    {
        _lastSource = source;
        _wasClosingLast = false;
        long last = Confirmed + events;
        Note(run, last, isConfirmed);
        if (!isConfirmed || last == greatest)
        {
            EndRun(run, last);
        }
    }

    /// <summary>Notes how the send of a closing event ended (COUNT-11). Its run is over with either end. It can't fail.</summary>
    /// <param name="run">The run that it closes.</param>
    /// <param name="isConfirmed">Whether the hub has confirmed it. Otherwise nobody knows.</param>
    internal void NoteClosing(string run, bool isConfirmed)
    {
        _wasClosingLast = true;
        long last = Confirmed + 1;
        Note(run, last, isConfirmed);
        EndRun(run, last);
    }

    private void Note(string run, long last, bool isConfirmed)
    {
        if (!isConfirmed)
        {
            return;
        }
        if (OpenRun is null)
        {
            // The run's first event has named the earlier ones, and the hub has it.
            _earlierCount = 0;
            _wereMore = false;
        }
        OpenRun = run;
        Confirmed = last;
    }

    private void EndRun(string run, long last)
    {
        if (_earlierCount == MostNamed)
        {
            _earlier.AsSpan(1).CopyTo(_earlier);
            _earlierCount--;
            _wereMore = true;
        }
        _earlier[_earlierCount] = new EndedRun(run, Confirmed, last);
        _earlierCount++;
        OpenRun = null;
        Confirmed = 0;
    }
}
