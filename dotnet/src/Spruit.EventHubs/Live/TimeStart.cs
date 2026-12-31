using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>
/// The rules for a start at a time in the hub, until its first event is found (decision 0165). The program names no event there, so the place of the start is a number that the reader works out: the one
/// behind the event with the highest number among those before the time that it has met. They wait for nothing and ask nobody.
/// </summary>
/// <param name="time">The time at which the read starts. An event of exactly that time is part of it.</param>
internal sealed class TimeStart(DateTimeOffset time)
{
    /// <summary>The event with the highest number among those before the time.</summary>
    private Reference? _before;

    /// <summary>The place as long as there is no such event.</summary>
    private long _first;

    /// <summary>The greatest number that the hub had named as its oldest before the open receiver was opened. Within one history, it had removed everything in front of that by then.</summary>
    private long _removed;

    /// <summary>The newest event that the reader knows from the hub, named by an answer or given by a receiver. Null if there is none.</summary>
    public Reference? Known { get; private set; }

    /// <summary>
    /// The number of the place. A first event with a higher one needs the hub's word that nothing has gone in front of it. If the event before it has the highest number that there is, no other one can
    /// follow, and that number stands here.
    /// </summary>
    public long Place =>
        _before is not { Position.SequenceNumber: var number } ? _first
        : number < long.MaxValue ? number + 1
        : number;

    /// <summary>Whether an event of this time belongs to the read.</summary>
    public bool Has(DateTimeOffset enqueued) => enqueued >= time;

    /// <summary>
    /// Takes the hub's first answer, and says where to open the hub. If its newest event is before the time, the hub is opened at that one: if it comes, it shows whether the history is still the same. If the
    /// partition never had an event, or if the time isn't after 1970, the hub gives all that it holds. Otherwise it begins behind the millisecond before the time, since it can
    /// leave out an event of exactly the time that it is asked for.
    /// </summary>
    /// <param name="range">The answer. Null if the partition never had an event.</param>
    public HubPlace Begin(PartitionRange? range)
    {
        _first = range?.OldestNumber ?? 0;
        Hear(range);
        return range is null || (Has(range.NewestTime) && time <= DateTimeOffset.UnixEpoch) ? HubPlace.Beginning
            : !Has(range.NewestTime) ? HubPlace.At(range.NewestNumber)
            // The hub counts whole milliseconds, so one tick less is the millisecond before this one, or this one itself if the time lies within it.
            : HubPlace.After(
                DateTimeOffset.FromUnixTimeMilliseconds((time - TimeSpan.FromTicks(1)).ToUnixTimeMilliseconds())
            );
    }

    /// <summary>The hub has named its newest event.</summary>
    /// <param name="range">Its answer. Null if it says that the partition never had one, which tells nothing new.</param>
    public void Hear(PartitionRange? range)
    {
        if (range is not null)
        {
            Meet(new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset));
        }
    }

    /// <summary>The hub has given an event before the time, which stays out of the stream.</summary>
    public void PassOver(Reference passed) => Meet(passed);

    /// <summary>The hub is about to be opened.</summary>
    /// <param name="oldest">The greatest number that its answers have named as the oldest.</param>
    public void Open(long oldest) => _removed = oldest;

    /// <summary>
    /// The event that shows that the hub has another history now, if its first event at the time or later can't come behind that one. Null if it can. If it has a lower number and is later by a few
    /// seconds only, the clock may have gone back.
    /// </summary>
    /// <param name="found">The hub's first event at the time or later.</param>
    public Reference? Contradicts(EventPosition found)
    {
        if (found.SequenceNumber < _removed)
        {
            return _before ?? Known;
        }
        if (_before is not { Position: var before } || found.SequenceNumber > before.SequenceNumber)
        {
            return null;
        }
        bool canHaveGoneBack =
            found.SequenceNumber < before.SequenceNumber
            && (found.EnqueuedTime - before.EnqueuedTime).Ticks <= Mismatch.AnotherHistory;
        return canHaveGoneBack ? null : _before;
    }

    private void Meet(Reference one)
    {
        if (!(one.Position.SequenceNumber <= Known?.Position.SequenceNumber))
        {
            Known = one;
        }
        if (!Has(one.Position.EnqueuedTime) && !(one.Position.SequenceNumber <= _before?.Position.SequenceNumber))
        {
            _before = one;
        }
    }
}
