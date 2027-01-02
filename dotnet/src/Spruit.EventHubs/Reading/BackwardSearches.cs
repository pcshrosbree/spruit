using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Looks for the first event with this number or a greater one (ITEM-19). The search begins at the last file whose first event has the number or a lower
/// one, since that rules out every file before it. If there is none, it begins at the first file.
/// </summary>
/// <param name="number">The number.</param>
internal sealed class NumberSearch(long number)
{
    /// <summary>The number of the event before, in the same file. Null at its first one.</summary>
    private long? _last;

    /// <summary>The places of the files whose request failed on the way back, from the last one down. Nobody knows yet with which number they begin.</summary>
    private readonly List<int> _unanswered = [];

    /// <summary>The file that was asked for once more last. The way forward never comes back to one before it.</summary>
    private int? _askedAgain;

    public long Number => number;

    /// <summary>
    /// No file has begun with the number or a lower one. So events that the start asks for can be missing before the first one that is found.
    /// </summary>
    public bool IsBeforeAll { get; private set; } = true;

    /// <summary>Whether a file that begins with this event rules out every file before it.</summary>
    public bool RulesOutEarlierFiles(EventFields first) => first.Number <= number;

    /// <summary>On the way back, the request for this file has failed.</summary>
    /// <exception cref="OutOfMemoryException">There is not enough memory to remember it.</exception>
    public void MeetFailedRequest(int file) => _unanswered.Add(file);

    /// <summary>
    /// The next of those files behind this one, or null. Those up to this one are forgotten: on the way forward, none of them is asked for this way again.
    /// </summary>
    public int? NextUnanswered(int file)
    {
        while (_unanswered.Count > 0 && _unanswered[^1] <= file)
        {
            _unanswered.RemoveAt(_unanswered.Count - 1);
        }
        return _unanswered.Count > 0 ? _unanswered[^1] : null;
    }

    /// <summary>
    /// On the way forward, a request for this file has failed. Whether it is asked for once more: each file gets one more request there, and one whose request
    /// had failed on the way back has it already (decision 0134, point 2).
    /// </summary>
    public bool GetsAnother(int file)
    {
        while (_unanswered.Count > 0 && _unanswered[^1] < file)
        {
            _unanswered.RemoveAt(_unanswered.Count - 1);
        }
        bool hasHadIt = file == _askedAgain || (_unanswered.Count > 0 && _unanswered[^1] == file);
        _askedAgain = file;
        return !hasHadIt;
    }

    /// <summary>The numbers have to rise inside a file, and not from one to the next.</summary>
    public void BeginFile() => _last = null;

    /// <summary>
    /// Looks through a block. Before the event that is looked for, only the numbers have to be good. If that event can't be used, it is a fault of the search, since
    /// a later file can still rule out this one. But if events can be missing before it, that comes first in a read of files alone.
    /// </summary>
    /// <param name="events">Those of the block.</param>
    /// <param name="alsoUsesHub">Nobody can say that events are missing before the hub has been asked. So no gap item for the start comes before the fault (decision 0201, point 2).</param>
    /// <returns>Null if the search goes on behind this block.</returns>
    public SearchStop? Look<TEvents>(TEvents events, bool alsoUsesHub)
        where TEvents : struct, IBlockEvents
    {
        for (int place = 0; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (!EventFields.Rises(found.Number, _last))
            {
                return new SearchStop(place, EventFault.SequenceNumberNotRising);
            }
            if (RulesOutEarlierFiles(found))
            {
                // The file's first event has a lower number too, or the search would have ended there.
                IsBeforeAll = false;
            }
            if (found.Number >= number)
            {
                return new SearchStop(place, IsBeforeAll && !alsoUsesHub ? null : found.FaultBehind(last: null));
            }
            _last = found.Number;
        }
        return null;
    }
}

/// <summary>
/// Looks for the last event in the files (ITEM-19, decision 0075), from the last file back, and keeps the fault that decides if a file behind it cannot be
/// read. No event of the list is due, so none is judged.
/// </summary>
internal sealed class NewestSearch<TError>
    where TError : class
{
    /// <summary>The last event that the search has met. Null if there is none yet.</summary>
    public EventFields? Last { get; private set; }

    /// <summary>The file that is open has an event. No file before it is needed.</summary>
    public bool HasEvent => Last is not null;

    /// <summary>
    /// Of all files that could not be read to their end, the one that decides: one that has changed or gone goes before one that can be sound, and
    /// that before one that cannot be read. Among those alike, the first in the list counts, and the search meets it last (decision 0076).
    /// </summary>
    public FilesFault<TError>? Fault { get; private set; }

    /// <summary>The fault that decides is of the last group. The read can end without an error then, but the end of the files is not known.</summary>
    public bool IsPastUnreadable => Fault is { } fault && FaultGroups.Of(fault.Kind) is FaultGroup.CannotBeRead;

    /// <summary>A block of the open file has events.</summary>
    /// <param name="last">Its last one. What is wrong with its fields doesn't matter here.</param>
    public void MeetEvents(EventFields last) => Last = last;

    public void MeetFault(FilesFault<TError> fault)
    {
        if (Fault is not { } known || FaultGroups.Of(fault.Kind) <= FaultGroups.Of(known.Kind))
        {
            Fault = fault;
        }
    }
}
