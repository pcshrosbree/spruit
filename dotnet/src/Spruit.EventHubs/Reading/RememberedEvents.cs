using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The events that a read hasn't come to, and that the hub or the files have shown. If the stream goes past one of them, a gap item says so first (<c>known-event-missing</c>, ITEM-18). This says where one is
/// due. It asks nobody and has no clock. For one caller at a time.
/// </summary>
/// <remarks>It keeps each of the hub's four kinds apart, with two events in each, and two events of the files (decision 0191, point 2).</remarks>
internal sealed class RememberedEvents
{
    /// <summary>Events of the hub from the start: the one with which the read could have begun there, one from the search for an offset, and one from before the time at which the read starts.</summary>
    private KnownEvents _seen;

    /// <summary>Those that checks, and looks at a lost place, have found in the hub.</summary>
    private KnownEvents _found;

    /// <summary>Those that switches after a stall have brought, and that were given up for a file (decision 0187, point 6).</summary>
    private KnownEvents _brought;

    /// <summary>Those that the hub has named as its newest or its oldest one, and that no receiver has brought.</summary>
    private KnownEvents _named;

    /// <summary>Those of the files, also one from the start.</summary>
    private KnownEvents _ofFiles;

    /// <summary>The lowest number of all. Null if there is none. An item with lower ones needs no other look.</summary>
    private long? _lowest;

    /// <summary>A gap item without a next event is out. It covers all up to the next one (ITEM-18, "What a gap item covers").</summary>
    private bool _isGapOpen;

    /// <inheritdoc cref="_isGapOpen"/>
    public bool IsGapOpen => _isGapOpen;

    /// <summary>The hub is known to have, or to have had, an event that the files haven't come to. A gap item that is still open suspends that (ITEM-18, "Evidence of a stall").</summary>
    public bool IsHubAhead =>
        !_isGapOpen && (_seen.Lowest ?? _found.Lowest ?? _brought.Lowest ?? _named.Lowest) is not null;

    /// <summary>The highest number of an event that makes the hub count as ahead (<see cref="IsHubAhead"/>). Null if there is none.</summary>
    public long? HighestOfHub => _isGapOpen ? null : _seen.With(_found).With(_brought).With(_named).Highest?.Number;

    /// <summary>The hub was asked for the last event of the read, and has shown a later one in its place. So no other check is due before the read has come to that.</summary>
    public bool HoldsBackCheck => (_found.Lowest ?? _brought.Lowest) is not null;

    /// <summary>The hub has shown this event at the start.</summary>
    public void Saw(KnownEvent one) => Change(ref _seen, _seen.With(one));

    /// <summary>A check, or a look at a lost place, has found this event in the hub.</summary>
    public void Found(KnownEvent one) => Change(ref _found, _found.With(one));

    /// <summary>A switch after a stall was given up for a file, and it had brought this event.</summary>
    public void Brought(KnownEvent one) => Change(ref _brought, _brought.With(one));

    /// <summary>The hub has named these.</summary>
    public void Named(KnownEvents those) => Change(ref _named, _named.With(those));

    /// <summary>The files have shown this event, and the read goes on in the hub, or begins there.</summary>
    public void InFiles(KnownEvent one) => Change(ref _ofFiles, _ofFiles.With(one));

    /// <summary>The read leaves the hub for the files. If it comes back, the events that the hub has named are not lost at a jump, but by the files.</summary>
    public void GoOnInFiles() => _named = _named.SinceFiles();

    /// <summary>The hub disagrees with the files, so nothing of it is remembered (decision 0062, point 3).</summary>
    public void ForgetHub() => Set(default, default, default, default, _ofFiles);

    /// <summary>The read's first event is here. What can be missing in front of it is for the rules of the start to say (ITEM-19), so nothing up to it is remembered.</summary>
    public void Begin(long first) => Heard(first);

    /// <summary>The program has had all up to this number, or has heard of it.</summary>
    public void Heard(long last)
    {
        _isGapOpen = false;
        Drop(last);
    }

    /// <summary>A gap item comes out. If it stands for a break, it covers what lies between its bounds (decision 0191, point 6).</summary>
    public void Told(Gap gap)
    {
        if (!CoversBreak(gap.Reason))
        {
            return;
        }
        if (gap.NextFound is not { } next)
        {
            _isGapOpen = true;
            return;
        }
        _isGapOpen = false;
        Drop(next.SequenceNumber - 1);
        if (gap.Reason is GapReason.KnownEventMissing)
        {
            DropOthersAt(next);
        }
    }

    /// <summary>Whether a gap item covers an event that is remembered. Then the files' item for a jump takes the reason for that (ITEM-16).</summary>
    public bool IsCoveredBy(Gap gap) => gap.NextFound?.SequenceNumber > _lowest;

    /// <summary>Whether the read would go past a remembered event without a sign if this one came out next.</summary>
    public bool IsDueBefore(EventPosition next)
    {
        if (_isGapOpen)
        {
            // The item without a next event covers what has a lower number than this one.
            Drop(next.SequenceNumber - 1);
        }
        return _lowest <= next.SequenceNumber && IsAnyMissedBy(next);
    }

    /// <summary>The first of these events in front of which a gap item is due. What comes before it has then come, and is forgotten.</summary>
    /// <returns>Its place. -1 if they can all come out.</returns>
    public int FirstDue(List<EventHubsEvent> events)
    {
        if (!_isGapOpen && !(_lowest <= events[^1].SequenceNumber))
        {
            return -1;
        }
        for (int at = 0; at < events.Count; at++)
        {
            EventPosition next = new(events[at].SequenceNumber, events[at].EnqueuedTime);
            if (IsDueBefore(next))
            {
                return at;
            }
            Heard(next.SequenceNumber);
        }
        return -1;
    }

    /// <summary>
    /// Whether a gap item is due in front of this event of the hub, whatever the hub would say of the jump before it. So nobody asks (ITEM-18, "A jump in a live read"). An event that the hub has named since the
    /// read came to it doesn't count if it lies in front of this one: then the place is lost (<see cref="HasNamedBetween"/>).
    /// </summary>
    /// <param name="last">The number of the last event before the jump.</param>
    /// <param name="next">The event behind it.</param>
    public bool IsDueWithoutQuestion(long last, EventPosition next) =>
        !_isGapOpen
        && (
            IsMissed(_seen, last, next)
            || IsMissed(_found, last, next)
            || IsMissed(_brought, last, next)
            || IsMissed(_ofFiles, last, next)
            || (_named.Lowest is { } low && IsMissedFromFiles(low, last, next))
            || (_named.Highest is { } high && IsMissedFromFiles(high, last, next))
        );

    /// <summary>Whether the hub has named an event between these two since the read came to it. It was there, and hasn't come (decision 0191, point 4).</summary>
    public bool HasNamedBetween(long last, long next) =>
        IsNamedBetween(_named.Lowest, last, next) || IsNamedBetween(_named.Highest, last, next);

    private static bool IsNamedBetween(KnownEvent? one, long last, long next) =>
        one is { IsSinceFiles: false, Number: var number } && number > last && number < next;

    private static bool IsMissedFromFiles(KnownEvent one, long last, EventPosition next) =>
        one.Number > last && one.IsMissedBy(next) && (one.IsSinceFiles || one.Number == next.SequenceNumber);

    private static bool IsMissed(KnownEvents those, long last, EventPosition next) =>
        (those.Lowest is { } low && low.Number > last && low.IsMissedBy(next))
        || (those.Highest is { } high && high.Number > last && high.IsMissedBy(next));

    /// <summary>The items for a disagreement, for a probable match and for an event that can't be read stand for no break.</summary>
    private static bool CoversBreak(GapReason reason) =>
        reason is not (GapReason.PositionMismatch or GapReason.PositionUnproven or GapReason.EventUnreadable);

    private bool IsAnyMissedBy(EventPosition next) =>
        IsMissed(_seen, long.MinValue, next)
        || IsMissed(_found, long.MinValue, next)
        || IsMissed(_brought, long.MinValue, next)
        || IsMissed(_named, long.MinValue, next)
        || IsMissed(_ofFiles, long.MinValue, next);

    private void Drop(long last)
    {
        if (_lowest <= last)
        {
            Set(_seen.After(last), _found.After(last), _brought.After(last), _named.After(last), _ofFiles.After(last));
        }
    }

    /// <summary>The item names this event as the next one, and it covers each other event under its number.</summary>
    private void DropOthersAt(EventPosition next) =>
        Set(
            WithoutOthersAt(_seen, next),
            WithoutOthersAt(_found, next),
            WithoutOthersAt(_brought, next),
            WithoutOthersAt(_named, next),
            WithoutOthersAt(_ofFiles, next)
        );

    private static KnownEvents WithoutOthersAt(KnownEvents those, EventPosition next) =>
        those.Lowest is { } one && one.IsMissedBy(next) ? those.After(one.Number) : those;

    private void Change(ref KnownEvents kind, KnownEvents now)
    {
        kind = now;
        Set(_seen, _found, _brought, _named, _ofFiles);
    }

    private void Set(KnownEvents seen, KnownEvents found, KnownEvents brought, KnownEvents named, KnownEvents ofFiles)
    {
        (_seen, _found, _brought, _named, _ofFiles) = (seen, found, brought, named, ofFiles);
        _lowest = Lower(
            Lower(seen.Lowest?.Number, found.Lowest?.Number),
            Lower(Lower(brought.Lowest?.Number, named.Lowest?.Number), ofFiles.Lowest?.Number)
        );
    }

    private static long? Lower(long? one, long? other) => one is null || other < one ? other : one;
}
