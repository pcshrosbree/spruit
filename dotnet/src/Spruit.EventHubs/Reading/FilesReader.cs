using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Reads the Capture files of one partition, one after the other, from a start to the end of the list. For one caller at a
/// time.
/// </summary>
/// <remarks>
/// The merge time goes on from file to file (MERGE-2). The first event of the next file with events is compared with the last
/// one given (ITEM-18, "From blob to blob"), or, before any is given, with the one after which the read starts, if there is
/// one. The decoder's limits start anew with each file.
/// </remarks>
/// <param name="files">The files, in the order of their windows.</param>
/// <param name="start">Where the read starts.</param>
/// <param name="limits">The limits for each file.</param>
internal sealed class FilesReader(IReadOnlyList<ListedFile> files, Start start, CaptureLimits limits)
{
    private readonly ReadState _state = new();

    /// <summary>Until the read has begun.</summary>
    private Start? _start = start;
    private readonly FirstCheckpoint _firstCheckpoint = new(start);

    /// <summary>What the step in front of the first item has met. It comes out with the next call of <see cref="Read"/>.</summary>
    private PartitionItem? _met;

    /// <summary>The place in the list of the file behind the one that was opened last, or could not be.</summary>
    private int _next;
    private CaptureFileReader? _file;

    /// <summary>Why the file that was to be opened last cannot be had.</summary>
    private Unavailable? _unavailable;

    /// <summary>Whether an event of the open file has been found. The first one is compared with the last event before.</summary>
    private bool _begun;

    /// <summary>The number of a file's first event, if the numbers begin again there. That event ends the read.</summary>
    private long? _beginsAgain;

    /// <summary>The gap item for a probable match, until the first event that comes out is known, or that none does.</summary>
    private Gap? _unproven;

    /// <summary>What comes right behind that item.</summary>
    private Held? _held;

    /// <summary>Whether a gap came first, and the events after it have not been given yet.</summary>
    private bool _eventsWait;
    private bool _ended;

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="Read"/> changes the list.</summary>
    public List<EventHubsEvent> Events => _state.Events;

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>. It can be there before the gap items that come first.</summary>
    public FilesFailure? Failure { get; private set; }

    /// <summary>
    /// The checkpoint in front of the first event, as it stands now (ITEM-19). Null at the newest event until <see cref="FindFirstCheckpoint"/> or the first <see cref="Read"/> has found the end of the files, and
    /// for good if the last event can't be named.
    /// </summary>
    public Start? FirstCheckpoint => _firstCheckpoint.Place;

    /// <summary>
    /// The step in front of the first item: afterwards, <see cref="FirstCheckpoint"/> is as well known as it can be. Only at the newest event does it have to read for that. It gives no item: one that is due comes with
    /// <see cref="Read"/>, which does the same if nobody has called this.
    /// </summary>
    /// <returns>False if the read has ended on the way: see <see cref="Failure"/>.</returns>
    /// <exception cref="CaptureFormatException">A file that can hold the last event can't be read.</exception>
    public bool FindFirstCheckpoint()
    {
        if (_start is Start.Newest)
        {
            // Such a read has no events, so this is a gap item or the end.
            PartitionItem item = Read();
            if (item is PartitionItem.Failed)
            {
                return false;
            }
            _met = item;
        }
        return true;
    }

    /// <summary>
    /// Goes on to the next item. After an exception or <see cref="PartitionItem.Failed"/>, the read is at its end.
    /// </summary>
    /// <exception cref="CaptureFormatException">
    /// A file cannot be read, or not to its end. The good events before the fault have come out.
    /// </exception>
    public PartitionItem Read()
    {
        if (_met is { } met)
        {
            _met = null;
            return met;
        }
        if (_ended)
        {
            return PartitionItem.End;
        }
        // It stays so if an exception of any kind ends the read.
        _ended = true;
        try
        {
            PartitionItem item = _eventsWait ? PartitionItem.Events : GiveHeld() ?? ReadOnBehindUnproven();
            _eventsWait = item is PartitionItem.Gap && _held is null && Events.Count > 0;
            // Before the next line: if memory is lacking for it, the read is over.
            _firstCheckpoint.Comes(item, Events);
            // The end is final, also if the list grows later.
            _ended = item is PartitionItem.End or PartitionItem.Failed;
            return item;
        }
        finally
        {
            if (_ended)
            {
                // A program can keep this reader for long. After an error, it could hold events that nobody gets.
                _file = null;
                _state.Release();
            }
        }
    }

    /// <summary>
    /// Reads on. After a probable match, the gap item for it comes first and names the first event that comes out. All else waits, also
    /// what ends the read.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. It says which one.</exception>
    private PartitionItem ReadOnBehindUnproven()
    {
        PartitionItem item = PartitionItem.Failed;
        ExceptionDispatchInfo? fault = null;
        try
        {
            item = ReadOn();
        }
        catch (CaptureFormatException error) when (_unproven is not null)
        {
            fault = ExceptionDispatchInfo.Capture(error);
        }
        if (_unproven is not Gap unproven)
        {
            return item;
        }
        _unproven = null;
        _held = new Held(item, Gap, fault);
        // At the end of the read, the list can have events that do not come out.
        bool hasEvents = item is PartitionItem.Events or PartitionItem.Gap && Events.Count > 0;
        Gap = unproven with
        {
            NextFound = hasEvents ? new EventPosition(Events[0].SequenceNumber, Events[0].EnqueuedTime) : null,
        };
        return PartitionItem.Gap;
    }

    /// <summary>What has waited for the gap item before it. Null if nothing has.</summary>
    /// <exception cref="CaptureFormatException">That is what has waited.</exception>
    private PartitionItem? GiveHeld()
    {
        if (_held is not Held held)
        {
            return null;
        }
        _held = null;
        held.Fault?.Throw();
        Gap = held.Gap;
        return held.Item;
    }

    /// <summary>Reads up to the next gap, or to the next block with events, in this file or in a later one.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. It says which one.</exception>
    private PartitionItem ReadOn()
    {
        try
        {
            if (Failure is not null)
            {
                // The gap item before it has come out.
                return PartitionItem.Failed;
            }
            if (Begin() is PartitionItem item)
            {
                return item;
            }
            // First, since the events before the fault have come out by now.
            _file?.ThrowIfAtFault();
            while (OpenFile() is CaptureFileReader file)
            {
                EventPosition? last = _state.Resolver.Last;
                if (!file.ReadBlock())
                {
                    _file = null;
                }
                else if (file.First is { } first)
                {
                    bool compare = !_begun;
                    _begun = true;
                    _beginsAgain = compare ? NewBeginning(last, _state.Stored.Events[0]) : null;
                    if (compare && GapBetween(last, first.Number, first.Position) is Gap gap)
                    {
                        Gap = gap;
                        return PartitionItem.Gap;
                    }
                    if (Events.Count > 0)
                    {
                        return PartitionItem.Events;
                    }
                    file.ThrowIfAtFault();
                }
            }
            return _unavailable is Unavailable why ? Fail(why) : PartitionItem.End;
        }
        catch (CaptureFormatException fault)
        {
            fault.SetFile(files[_next - 1].Name);
            fault.SetLast(_state.Resolver.LastGiven);
            // A limit says nothing against the file. Somebody has to act, and the file is not to be left out.
            fault.NewStart = _beginsAgain ?? FindNewStart(isUseless: fault.Error is not CaptureError.LimitExceeded);
            throw;
        }
    }

    /// <summary>Ends the read at the file that was to be opened last.</summary>
    private PartitionItem Fail(Unavailable why)
    {
        // Before the search, which changes the last event.
        FilesFailure failure = FilesFailure.OfFile(files[_next - 1].Name, why, _state.Resolver.LastGiven);
        Failure = failure with { NewStart = FindNewStart(isUseless: why is not Unavailable.InArchiveTier) };
        return PartitionItem.Failed;
    }

    /// <summary>
    /// Goes to the start, once. Gives what comes first there, or null if the read goes on with the open file, or with the next
    /// one of the list.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file that the start needs cannot be read.</exception>
    private PartitionItem? Begin()
    {
        if (_start is not Start start)
        {
            return null;
        }
        _start = null;
        StartSearch search = new(files, limits, _state);
        try
        {
            search.Find(start);
        }
        finally
        {
            _next = search.Next;
        }
        if (search.Behind is { } behind)
        {
            _firstCheckpoint.BeginsBehind(behind);
        }
        else if (search.HasNoEvent)
        {
            _firstCheckpoint.HasNoEventYet();
        }
        _unproven = search.Unproven;
        if (search.Unavailable is Unavailable why)
        {
            return Fail(why);
        }
        if (search.Unread is List<string> unread)
        {
            Failure = FilesFailure.OffsetNotFound(unread, search.UnreadCount, search.OtherNumber);
            return PartitionItem.Failed;
        }
        if (search.Mismatch is Mismatch mismatch)
        {
            Failure = FilesFailure.Of(mismatch);
        }
        if (search.File is CaptureFileReader file)
        {
            _file = file;
            _begun = true;
            file.Resolve(search.Place);
        }
        if (search.Gap is Gap gap)
        {
            Gap = gap;
            return PartitionItem.Gap;
        }
        return Events.Count > 0 ? PartitionItem.Events : null;
    }

    /// <summary>
    /// The open file, or the next one of the list. Null at its end, or if the next one cannot be had, which
    /// <see cref="_unavailable"/> then says.
    /// </summary>
    /// <exception cref="CaptureFormatException">The header of the next one cannot be read.</exception>
    private CaptureFileReader? OpenFile()
    {
        if (_file is null && _next < files.Count)
        {
            _begun = false;
            ListedFile next = files[_next++];
            _unavailable = next.Why;
            _file = next.Open(limits, _state);
        }
        return _file;
    }

    /// <summary>
    /// The gap between the last event of an earlier file and the first one of a later file, if a number lies between theirs. If
    /// the later number is not greater, there is an error instead.
    /// </summary>
    private static Gap? GapBetween(EventPosition? last, long first, EventPosition? position) =>
        // There is no number after the greatest, and so none that could be missing.
        last is EventPosition known
        && known.SequenceNumber < long.MaxValue
        && first > known.SequenceNumber + 1
            ? new Gap(GapReason.FilesContinuityUnproven, known, position)
            : null;

    /// <summary>
    /// The number of a later file's first event, if the numbers seem to begin again there (ITEM-22): it is not greater than that of
    /// the event before it, but the event is later, by any time.
    /// </summary>
    private static long? NewBeginning(EventPosition? last, StoredEvent first) =>
        last is EventPosition known
        && first.SequenceNumber <= known.SequenceNumber
        && EventResolver.EnqueuedTimeOf(first) > known.EnqueuedTime
        && first.Offset.Length > 0
            ? first.SequenceNumber
            : null;

    /// <summary>
    /// The number of the first event behind the failed file, if a new read can start there (ITEM-22). The search passes over files
    /// without events, and gives up at the first thing that goes wrong. The read is over, so its state can judge that event: a
    /// number that is not greater than that of the last event given is refused. If its block can be decoded, a fault in an event
    /// behind it does not count.
    /// </summary>
    /// <param name="isUseless">Whether the file cannot be used. Otherwise nothing is looked for.</param>
    private long? FindNewStart(bool isUseless)
    {
        // The search needs no memory of this file, and the block that failed can have taken much.
        _file = null;
        _state.Release();
        if (!isUseless)
        {
            return null;
        }
        _state.Resolver.ForgetWhatWasNotGiven();
        try
        {
            for (int index = _next; index < files.Count; index++)
            {
                if (files[index].Open(limits, _state) is not CaptureFileReader file)
                {
                    return null;
                }
                while (file.ReadBlock())
                {
                    if (file.First is { } first)
                    {
                        return Events.Count > 0 ? first.Number : null;
                    }
                }
            }
        }
        catch (Exception fault) when (fault is CaptureFormatException or OutOfMemoryException)
        {
            // The error of the file that the read needed is the one that counts.
        }
        return null;
    }

    /// <summary>An item that waits.</summary>
    /// <param name="Item">Its kind.</param>
    /// <param name="Gap">The gap, if it is one.</param>
    /// <param name="Fault">What the read ends with in its place, if it does.</param>
    private sealed record Held(PartitionItem Item, Gap Gap, ExceptionDispatchInfo? Fault);
}
