using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Live;

/// <summary>
/// The events that the hub's answers have named, until the read takes them over (decision 0191, points 1 and 4). An answer can come when nobody waits for the question any more, so this has a lock. The last answer
/// stands apart from the earlier ones: if it settles a jump, it counts only behind that, and if a look at the hub refutes it, it counts for nothing.
/// </summary>
/// <param name="past">Nothing up to this number can come. Null if the start doesn't say so.</param>
/// <param name="hasReference">The read goes on behind an event that is known, so each name behind that counts. Otherwise only those behind the stream's first event do, and until that is known, nobody can say which.</param>
internal sealed class NamedInbox(long? past, bool hasReference)
{
    /// <summary>So many are kept until the stream's first event comes out. One that lies in front of it must not push out one behind it.</summary>
    internal const int MostAtStart = 16;

    /// <summary>So many are kept from then on: the lowest and the highest, as in <see cref="KnownEvents"/>.</summary>
    private const int Most = 2;

    private readonly Lock _gate = new();

    /// <summary>In the order of their numbers, each number once.</summary>
    private readonly List<KnownEvent> _earlier = [];
    private KnownEvents _last;
    private long? _past = past;

    /// <summary>It is known behind which event a name counts.</summary>
    public bool HasReference { get; private set; } = hasReference;

    /// <summary>An answer has come, also one that is too old for its question. Of its oldest event, it says no time.</summary>
    /// <param name="range">What it names.</param>
    /// <param name="last">The number of the last event that has come. Null if there is none.</param>
    public void Hear(PartitionRange range, long? last)
    {
        // If one event is both, it has come in already, with its time.
        KnownEvents named = default(KnownEvents)
            .With(new KnownEvent(range.NewestNumber, range.NewestTime))
            .With(new KnownEvent(range.OldestNumber, Time: null));
        lock (_gate)
        {
            GoPast(last);
            KeepLast();
            _last = named.After(_past);
        }
    }

    /// <summary>Gives what has been named, and forgets it. From now on, the read has come to an event, and two are kept.</summary>
    /// <param name="last">The number of the last event that has come, or of the read's first one. What is not behind it doesn't count.</param>
    /// <param name="keepsLast">The last answer has settled a jump, and stays here until the next time.</param>
    public KnownEvents Take(long? last, bool keepsLast)
    {
        lock (_gate)
        {
            if (HasReference)
            {
                // What has come takes no place beside the others.
                GoPast(last);
            }
            if (!keepsLast)
            {
                KeepLast();
            }
            GoPast(last);
            KnownEvents taken = default;
            foreach (KnownEvent one in _earlier)
            {
                taken = taken.With(one);
            }
            _earlier.Clear();
            return taken;
        }
    }

    /// <summary>What has been named so far counts for nothing.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _earlier.Clear();
            _last = default;
        }
    }

    /// <summary>A look at the hub has refuted the last answer.</summary>
    /// <param name="real">The event that the look has brought in place of the one that the answer had named. Null if nothing is known.</param>
    public void TakeBack(EventPosition? real)
    {
        lock (_gate)
        {
            _last = real is { } there ? default(KnownEvents).With(new KnownEvent(there)) : default;
        }
    }

    private void GoPast(long? last)
    {
        if (last is not { } number)
        {
            return;
        }
        HasReference = true;
        _past = _past > number ? _past : number;
        // This runs with each delivery, so it makes nothing new.
        while (_earlier.Count > 0 && _earlier[0].Number <= _past)
        {
            _earlier.RemoveAt(0);
        }
        _last = _last.After(_past);
    }

    /// <summary>The last answer is an earlier one from now on.</summary>
    private void KeepLast()
    {
        if (_last is { Lowest: { } lowest, Highest: { } highest })
        {
            Keep(lowest);
            Keep(highest);
            _last = default;
        }
    }

    private void Keep(KnownEvent one)
    {
        int at = _earlier.FindIndex(known => known.Number >= one.Number);
        if (at >= 0 && _earlier[at].Number == one.Number)
        {
            // Of two with one number, the first stays.
            return;
        }
        _earlier.Insert(at < 0 ? _earlier.Count : at, one);
        if (_earlier.Count > (HasReference ? Most : MostAtStart))
        {
            // The lowest and the highest stay.
            _earlier.RemoveAt(1);
        }
    }
}
