using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Reads the Capture files of one partition, one after the other, from the earliest event to the end of the list. For one
/// caller at a time.
/// </summary>
/// <remarks>
/// The merge time goes on from file to file (MERGE-2), and so does the last event, against which the first one of the next
/// file with events is compared (ITEM-18, "From blob to blob"). The decoder's limits start anew with each file.
/// </remarks>
/// <param name="files">The files, in the order of their windows.</param>
/// <param name="limits">The limits for each file.</param>
internal sealed class FilesReader(IReadOnlyList<ListedFile> files, CaptureLimits limits)
{
    private readonly ReadState _state = new();

    /// <summary>The place in the list of the file behind the one that was opened last, or could not be.</summary>
    private int _next;
    private CaptureFileReader? _file;

    /// <summary>Whether an event of the open file has been found. The first one is compared with the last event before.</summary>
    private bool _begun;

    /// <summary>Whether a gap came first, and the events after it have not been given yet.</summary>
    private bool _eventsWait;
    private bool _ended;

    /// <summary>The events, after <see cref="FilesItem.Events"/>. The next call of <see cref="Read"/> changes the list.</summary>
    public List<EventHubsEvent> Events => _state.Events;

    /// <summary>The gap, after <see cref="FilesItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>Goes on to the next item. After an exception, the read is at its end.</summary>
    /// <exception cref="CaptureFormatException">
    /// A file cannot be read, or not to its end. The good events before the fault have come out.
    /// </exception>
    public FilesItem Read()
    {
        if (_ended)
        {
            return FilesItem.End;
        }
        // It stays so if an exception of any kind ends the read.
        _ended = true;
        try
        {
            FilesItem item = _eventsWait ? FilesItem.Events : ReadOn();
            _eventsWait = item is FilesItem.Gap && Events.Count > 0;
            // The end is final, also if the list grows later.
            _ended = item is FilesItem.End;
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

    /// <summary>Reads up to the next gap, or to the next block with events, in this file or in a later one.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. It says which one.</exception>
    private FilesItem ReadOn()
    {
        try
        {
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
                    if (compare && GapBetween(last, first.Number, first.Position) is Gap gap)
                    {
                        Gap = gap;
                        return FilesItem.Gap;
                    }
                    if (Events.Count > 0)
                    {
                        return FilesItem.Events;
                    }
                    file.ThrowIfAtFault();
                }
            }
            return FilesItem.End;
        }
        catch (CaptureFormatException fault)
        {
            Describe(fault);
            throw;
        }
    }

    /// <summary>The open file, or the next one of the list, or null at its end.</summary>
    /// <exception cref="CaptureFormatException">The header of the next one cannot be read.</exception>
    private CaptureFileReader? OpenFile()
    {
        if (_file is null && _next < files.Count)
        {
            _begun = false;
            _file = new CaptureFileReader(files[_next++].Bytes, limits, _state);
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
            ? new Gap(known, position)
            : null;

    /// <summary>
    /// Says what the program needs to go on (ITEM-22): the file, the last event it has had and, if the file cannot be used,
    /// where a new read can start behind it.
    /// </summary>
    private void Describe(CaptureFormatException fault)
    {
        // The search needs no memory of this file, and the block that failed can have taken much.
        _file = null;
        _state.Release();
        fault.SetFile(files[_next - 1].Name);
        fault.SetLast(_state.Resolver.Last?.SequenceNumber);
        // A limit says nothing against the file. Somebody has to act, and the file is not to be left out.
        if (fault.Error is not CaptureError.LimitExceeded)
        {
            fault.NewStart = FindNewStart();
        }
    }

    /// <summary>
    /// The number of the first event behind the failed file, if a new read can start there. The search passes over files without
    /// events, and gives up at the first thing that goes wrong. The read is over, so its state can judge that event: a number
    /// that is not greater than the last one is refused. If its
    /// block can be decoded, a fault in an event behind it does not count.
    /// </summary>
    private long? FindNewStart()
    {
        try
        {
            for (int index = _next; index < files.Count; index++)
            {
                CaptureFileReader file = new(files[index].Bytes, limits, _state);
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
}
