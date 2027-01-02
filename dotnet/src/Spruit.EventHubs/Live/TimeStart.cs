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

    /// <summary>The files' last event before the time, as long as the hub has neither named nor given it. Null otherwise.</summary>
    private Reference? _onlyInFiles;

    /// <summary>
    /// The place as long as there is no such event: the oldest number of the hub's first answer, or 0 if that said that the partition never had an event. Null before that. It is 0 from the beginning if the numbers of the
    /// files go back right at their first event of the read: then nothing that is known says where the numbers in front of that one begin.
    /// </summary>
    private long? _first;

    /// <summary>The least number that an answer has named as the oldest. Null if none has named one.</summary>
    private long? _least;

    /// <summary>The number of the files' first event at the time or later. Null if there is none, or if the read has no files.</summary>
    private long? _inFiles;

    /// <summary>The greatest number that the hub had named as its oldest before the open receiver was opened. Within one history, it had removed everything in front of that by then.</summary>
    private long _removed;

    /// <summary>The newest event that the reader knows from the hub, named by an answer or given by a receiver. Null if there is none.</summary>
    public Reference? Known { get; private set; }

    /// <summary>
    /// The number of the place. A first event with a higher one needs the hub's word that nothing has gone in front of it. If the event before it has the highest number that there is, no other one can
    /// follow, and that number stands here.
    /// </summary>
    public long Place =>
        _before is not { Position.SequenceNumber: var number } ? _first.GetValueOrDefault()
        : number < long.MaxValue ? number + 1
        : number;

    /// <summary>The time at which the read starts.</summary>
    public DateTimeOffset Time => time;

    /// <summary>Whether an event of this time belongs to the read.</summary>
    public bool Has(DateTimeOffset enqueued) => enqueued >= time;

    /// <summary>The read has files too. To be called before the hub is asked.</summary>
    /// <param name="before">Their last event before the time. Null if they have none. If their numbers go back, it can have a higher number than their first one. Then it says nothing of what is missing in
    /// front of that, and anything can be.</param>
    /// <param name="first">The number of their first event at the time or later. Null if they have none.</param>
    public void Join(Reference? before, long? first)
    {
        bool goesBack = before?.Position.SequenceNumber >= first;
        _before = _onlyInFiles = goesBack ? null : before;
        _first = goesBack ? 0 : null;
        _inFiles = first;
    }

    /// <summary>
    /// Whether the hub has removed something in front of this event since it was first asked: an answer has named a lower number as the oldest. The hub no longer holds anything there now, as the caller
    /// has seen.
    /// </summary>
    /// <param name="first">The number of the files' first event at the time or later.</param>
    public bool HasRemovedBefore(long first) => first > Place && _least < first;

    /// <summary>
    /// Takes the hub's first answer that counts, and says where to open the hub. If its newest event is before the time, the hub is opened at that one: if it comes, it shows whether the history is still
    /// the same. Not so if the files have an event at the time or later: then the hub's clock may have gone back, and it can hold such events in front of its newest one. If the partition never had an event,
    /// or if the time isn't after 1970, the hub gives all that it holds. Otherwise it begins behind the millisecond before the time, since it can leave out an event of exactly the time that it is asked for.
    /// </summary>
    /// <param name="range">The answer. Null if the partition never had an event.</param>
    public HubPlace Begin(PartitionRange? range)
    {
        Hear(range);
        return range is not null && _inFiles is null && !Has(range.NewestTime) ? HubPlace.At(range.NewestNumber)
            : range is null || time <= DateTimeOffset.UnixEpoch ? HubPlace.Beginning
            // The hub counts whole milliseconds, so one tick less is the millisecond before this one, or this one itself if the time lies within it.
            : HubPlace.After(
                DateTimeOffset.FromUnixTimeMilliseconds((time - TimeSpan.FromTicks(1)).ToUnixTimeMilliseconds())
            );
    }

    /// <summary>The hub has said how far the partition goes, also with an answer that is too old for its question.</summary>
    /// <param name="range">Its answer. Null if it says that the partition never had an event. Behind the first answer, that tells nothing new.</param>
    public void Hear(PartitionRange? range)
    {
        _first ??= range?.OldestNumber ?? 0;
        if (range is not null)
        {
            _least = Math.Min(_least ?? range.OldestNumber, range.OldestNumber);
            Meet(new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset));
        }
    }

    /// <summary>The hub has given an event before the time, which stays out of the stream.</summary>
    public void PassOver(Reference passed)
    {
        Meet(passed);
        if (!(passed.Position.SequenceNumber <= Greatest?.SequenceNumber))
        {
            Greatest = passed.Position;
        }
    }

    /// <summary>Of the events before the time that the hub has given, the one with the greatest number. One that it has only named doesn't count (decision 0191, point 2). Null if there is none.</summary>
    public EventPosition? Greatest { get; private set; }

    /// <summary>The same rules with all that they know by now. What comes later changes only one of the two.</summary>
    public TimeStart Copy() => (TimeStart)MemberwiseClone();

    /// <summary>
    /// A look at <see cref="Known"/> has brought this event. The hub has returned it, so it is the newest known one now, if its number is greater. It doesn't move the place: that needs an event that the read
    /// has passed over, or an answer.
    /// </summary>
    public void Show(Reference found)
    {
        NoteInHub(found);
        if (found.Position.SequenceNumber > Known?.Position.SequenceNumber)
        {
            Known = found;
        }
    }

    /// <summary>Whether this event is known from the files alone.</summary>
    public bool IsOnlyInFiles(Reference known) => known == _onlyInFiles;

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

    private void NoteInHub(Reference one)
    {
        if (SilenceSteps.IsSame(one.Position, _onlyInFiles?.Position))
        {
            _onlyInFiles = null;
        }
    }

    private void Meet(Reference one)
    {
        NoteInHub(one);
        if (!(one.Position.SequenceNumber <= Known?.Position.SequenceNumber))
        {
            Known = one;
        }
        if (
            !Has(one.Position.EnqueuedTime)
            && !(one.Position.SequenceNumber <= _before?.Position.SequenceNumber)
            // One behind the files' first event says nothing about what is missing in front of that.
            && !(one.Position.SequenceNumber >= _inFiles)
        )
        {
            _before = one;
        }
    }
}
