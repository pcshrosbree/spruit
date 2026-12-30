using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Reads one partition from its earliest event on: first Capture's files, and from their end on the hub. For one caller at a time. No program can call it yet.
/// </summary>
/// <remarks>
/// <para>
/// It alone says in which order the items come. Before the first event of the files comes out, it looks whether the hub holds an older one, as when Capture was switched
/// on late. If so, the read is live from there on. As soon as the files have run out, it looks in the hub for the last event that it has given. Only if the hub has it
/// does the read go on there, behind a mode change. In every other case the read ends with an error: Spruit doesn't look for new files yet.
/// </para>
/// <para>
/// During the first look, files and hub are open at once: beside the list, one decoded block, a window of the bytes of one file, and what one receiver may hold. After
/// that, only one of the two is open, and the files' list and bytes are gone before a receiver opens at their end.
/// </para>
/// </remarks>
internal sealed class PartitionReader
{
    private readonly PartitionToRead _partition;
    private readonly PartitionSources _sources;
    private readonly CancellationToken _stop;

    /// <summary>Null from the files' own end on, and once the read is live or over. It holds the list and a file's bytes.</summary>
    private StorageFilesReader? _files;

    /// <summary>Null as long as the read is in the files, but for the look before their first event.</summary>
    private HubReader? _hub;

    /// <summary>Set once it is known in which origin the read begins.</summary>
    private bool _hasBegun;

    /// <summary>
    /// The first event of the origin in which the read did not begin, until the read has come to it. The reader knows of it, so it can't be passed over without a word
    /// (invariant 7).
    /// </summary>
    private EventPosition? _seen;

    /// <summary>The end that comes behind a gap item.</summary>
    private PartitionFailure? _due;

    /// <summary>The last event that the program has had. Null if there is none.</summary>
    private EventPosition? _last;

    /// <summary>Its offset and its merge time, if it came from a file.</summary>
    private string _offset = "";
    private DateTimeOffset _mergeTime;

    /// <summary>It is also set while a call is under way.</summary>
    private bool _isOver;

    /// <summary>What has ended the read, if that was an exception.</summary>
    private Exception? _error;

    private PartitionReader(
        PartitionToRead partition,
        PartitionSources sources,
        PartitionListing files,
        CancellationToken stop
    )
    {
        _partition = partition;
        _sources = sources;
        _stop = stop;
        _files = new StorageFilesReader(files, sources.FileLimits, sources.Parts, stop);
        FileCount = _files.FileCount;
        AlmostFitting = _files.AlmostFitting;
    }

    /// <summary>
    /// How many names of files of the partition the list has. With none, the read begins at the hub's beginning, and the format of the names can be the wrong one.
    /// </summary>
    public int FileCount { get; }

    /// <summary>How many entries of the listing have a name that almost fits. They are not in the list.</summary>
    public long AlmostFitting { get; }

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="ReadAsync"/> changes the list.</summary>
    public List<EventHubsEvent> Events { get; private set; } = [];

    /// <summary>Where these events come from.</summary>
    public ReadOrigin Origin { get; private set; }

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>The mode change, after <see cref="PartitionItem.ModeChange"/>.</summary>
    public ModeChange ModeChange { get; private set; }

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>.</summary>
    public PartitionFailure? Failure { get; private set; }

    /// <summary>Lists the partition's files.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="sources">Where its events come from.</param>
    /// <param name="stop">The program's, for the whole read. When it fires, the read ends.</param>
    /// <returns>The reader, or why there is no list. One of the two is null.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public static async Task<(PartitionReader? Reader, ListingFailure? Failure)> OpenAsync(
        PartitionToRead partition,
        PartitionSources sources,
        CancellationToken stop
    )
    {
        (PartitionListing? files, ListingFailure? failure) = await WholeListing
            .RunAsync(partition.FileNames(), sources.ListBounds, sources.Pages, stop)
            .ConfigureAwait(false);
        return files is null ? (null, failure) : (new PartitionReader(partition, sources, files, stop), null);
    }

    /// <summary>
    /// Goes on to the next item. At the hub it waits for as long as nothing comes. After an exception or <see cref="PartitionItem.Failed"/> the read is over, and each
    /// further call gives the same again. <see cref="PartitionItem.End"/> comes only after <see cref="Close"/>.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. The good events before the fault have come out.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async ValueTask<PartitionItem> ReadAsync()
    {
        if (_isOver)
        {
            if (_error is { } error)
            {
                ExceptionDispatchInfo.Throw(error);
            }
            return Failure is null ? PartitionItem.End : PartitionItem.Failed;
        }
        bool goesOn = false;
        // It stays so if an exception of any kind ends the read.
        _isOver = true;
        try
        {
            PartitionItem item = await ReadOnAsync().ConfigureAwait(false);
            goesOn = item is not (PartitionItem.End or PartitionItem.Failed);
            return item;
        }
        catch (Exception error) when (Keep(error))
        {
            // Never here: the line above only takes note.
            throw;
        }
        finally
        {
            // If memory is lacking just as this method begins to wait, this may not run. Then the read is over all the same, and the program closes the reader.
            if (goesOn)
            {
                _isOver = false;
            }
            else
            {
                Close();
            }
        }
    }

    /// <summary>
    /// Closes what is open, and lets go of the list of files and of a file's bytes. The events of the last item stay as they are. To be called when the program wants no
    /// more, and not while a call is under way. A second call does nothing.
    /// </summary>
    public void Close()
    {
        _isOver = true;
        // It has nothing open between two calls. Its list and its bytes go with it.
        _files = null;
        _hub?.Close();
    }

    private bool Keep(Exception error)
    {
        _error = error;
        return false;
    }

    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem> ReadOnAsync()
    {
        if (_due is { } due)
        {
            Failure = due;
            return PartitionItem.Failed;
        }
        if (_files is { } files)
        {
            PartitionItem item = await files.ReadAsync().ConfigureAwait(false);
            // Only the files' own end leads to the hub. Behind a file that could not be read, events would be missing without a sign.
            if (item is not PartitionItem.End)
            {
                return item is PartitionItem.Events && !_hasBegun
                    ? await BeginAsync(files).ConfigureAwait(false)
                    : FromFiles(files, item);
            }
            _files = null;
        }
        // The hub's receiver gives what has come also to a caller that has given up. On a busy partition, a cancelled read would then never end.
        _stop.ThrowIfCancellationRequested();
        if (_hub is not { } hub)
        {
#pragma warning disable Ex0100 // It can start behind an event and at the beginning.
            _hub = hub = OpenHub();
#pragma warning restore Ex0100
            PlaceCheck check = await hub.CheckAsync(_stop).ConfigureAwait(false);
            if (AfterCheck(check) is { } first)
            {
                return first;
            }
        }
        return FromHub(hub, await hub.ReadAsync(_stop).ConfigureAwait(false));
    }

    /// <summary>
    /// The first item. The files have their first events in hand, and they wait until it is known that the hub holds no older one (ITEM-19, "The earliest event").
    /// </summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem> BeginAsync(StorageFilesReader files)
    {
#pragma warning disable Ex0100 // It can start at the beginning.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        // From now on, the reader's own end closes it.
        _hub = hub;
        if (await FirstOfHubAsync(hub).ConfigureAwait(false) is not { } item)
        {
            Failure = new PartitionFailure { IsHubSilent = true };
            return PartitionItem.Failed;
        }
        EventPosition? found = item switch
        {
            PartitionItem.Events => PositionOf(hub.Events[0]),
            PartitionItem.Gap => hub.Gap.UnreadableEvent,
            _ => null,
        };
        if (found is not { } first)
        {
            Failure = OfHub(hub.Failure);
            return PartitionItem.Failed;
        }
        EventPosition own = PositionOf(files.Events[0]);
        if (first.SequenceNumber < own.SequenceNumber)
        {
            if (first.EnqueuedTime.UtcTicks - own.EnqueuedTime.UtcTicks > Mismatch.AnotherHistory)
            {
                // The hub seems to have been made again under the same name. Live from there on, the files would be passed over without a sign.
                Failure = Differ(files.Events[0], first, hub);
                return PartitionItem.Failed;
            }
            _files = null;
            _seen = own;
            return FromHub(hub, item);
        }
        hub.Close();
        _hub = null;
        if (first.SequenceNumber > own.SequenceNumber)
        {
            _seen = first;
        }
        else if (!IsSame(first, own))
        {
            // Neither of the two is chosen (ITEM-18, "No reference to tell").
            Gap = new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null);
            _due = Differ(files.Events[0], first, hub);
            return PartitionItem.Gap;
        }
        _hasBegun = true;
        return FromFiles(files, PartitionItem.Events);
    }

    /// <summary>The hub's reader still has its first item, also once it is closed. An event that can't be read has no offset there.</summary>
    private static PartitionFailure Differ(EventHubsEvent own, EventPosition first, HubReader hub) =>
        new()
        {
            Beginnings = new BeginningsDiffer(
                new Reference(PositionOf(own), own.Offset),
                first,
                hub.Events is [{ } found, ..] ? found.Offset : null
            ),
        };

    /// <summary>What the hub gives first. Null if nothing has come in the time for that.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<PartitionItem?> FirstOfHubAsync(HubReader hub)
    {
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime time = new(_sources.AnswerTime, _sources.Clock, _stop);
#pragma warning restore CA2000, IDISP001
        bool hasLeft = false;
        try
        {
            return await hub.ReadAsync(time.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            return null;
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run.
            hasLeft = true;
            time.GiveUp();
            throw;
        }
        finally
        {
            if (!hasLeft)
            {
                time.Dispose();
            }
        }
    }

    private static EventPosition PositionOf(EventHubsEvent found) => new(found.SequenceNumber, found.EnqueuedTime);

    /// <summary>Whether two origins have the same event. Its offset can differ between them (decision 0098).</summary>
    private static bool IsSame(EventPosition one, EventPosition other) =>
        one.SequenceNumber == other.SequenceNumber
        && one.EnqueuedTime.ToUnixTimeMilliseconds() == other.EnqueuedTime.ToUnixTimeMilliseconds();

    private static bool Has(List<EventHubsEvent> events, EventPosition wanted)
    {
        foreach (EventHubsEvent one in events)
        {
            if (IsSame(PositionOf(one), wanted))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether this item goes past the event that the look has seen in the other origin, and doesn't have it.</summary>
    private bool PassesOver(PartitionItem item, List<EventHubsEvent> events, Gap gap)
    {
        if (_seen is not { } seen || item is not (PartitionItem.Events or PartitionItem.Gap))
        {
            return false;
        }
        EventPosition? unreadable = item is PartitionItem.Gap ? gap.UnreadableEvent : null;
        if (item is PartitionItem.Gap && unreadable is null)
        {
            if (gap.Reason is GapReason.FilesContinuityUnproven && gap.NextFound?.SequenceNumber > seen.SequenceNumber)
            {
                // The program hears that events can be missing there.
                _seen = null;
            }
            return false;
        }
        EventPosition last = unreadable ?? PositionOf(events[^1]);
        if (last.SequenceNumber < seen.SequenceNumber)
        {
            return false;
        }
        _seen = null;
        if (unreadable is not null ? IsSame(last, seen) : Has(events, seen))
        {
            return false;
        }
        Failure = new PartitionFailure { Missed = seen, LastSequenceNumber = _last?.SequenceNumber };
        return true;
    }

    private PartitionItem FromFiles(StorageFilesReader files, PartitionItem item)
    {
        if (PassesOver(item, files.Events, files.Gap))
        {
            return PartitionItem.Failed;
        }
        switch (item)
        {
            case PartitionItem.Events:
                Events = files.Events;
                Origin = ReadOrigin.Files;
                EventHubsEvent last = Events[^1];
                _last = PositionOf(last);
                (_offset, _mergeTime) = (last.Offset, last.MergeTime);
                break;
            case PartitionItem.Gap:
                Gap = files.Gap;
                break;
            default:
                Failure = new PartitionFailure { Files = files.Failure, LastSequenceNumber = _last?.SequenceNumber };
                break;
        }
        return item;
    }

    private PartitionItem FromHub(HubReader hub, PartitionItem item)
    {
        if (PassesOver(item, hub.Events, hub.Gap))
        {
            return PartitionItem.Failed;
        }
        switch (item)
        {
            case PartitionItem.Events:
                Events = hub.Events;
                Origin = ReadOrigin.Live;
                _last = PositionOf(Events[^1]);
                break;
            case PartitionItem.Gap:
                Gap = hub.Gap;
                break;
            default:
                // A live read has no end of its own. If it ever said so, that would be a failure too, and never the partition's end.
                Failure = OfHub(hub.Failure);
                return PartitionItem.Failed;
        }
        return item;
    }

    private PartitionFailure OfHub(LiveFailure? failure) =>
        new() { Hub = failure, LastSequenceNumber = _last?.SequenceNumber };

    /// <summary>
    /// The live read, from behind the last event of the files. If they held none, from the hub's beginning: nothing has come out yet, so that is no switch (ITEM-13).
    /// </summary>
    /// <exception cref="NotSupportedException">Never: it can start at both places.</exception>
    private HubReader OpenHub() =>
        new(
            _sources.Hub,
            _partition.LiveRequest(_sources.Waiting),
            _last is { } last
                ? new Start.Resume(new Reference(last, _offset), IsDue: false, _mergeTime, PastUnreadable: false)
                : new Start.Earliest(),
            _sources.MostMapEntries,
            // Only the search for an offset has one yet.
            answerTime: TimeSpan.Zero,
            _sources.Clock
        );

    /// <summary>What comes right after the check of the place. Null for what the live read itself gives next.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    private PartitionItem? AfterCheck(PlaceCheck check)
    {
        switch (check.Outcome)
        {
            case PlaceOutcome.NoAnswer:
                // The hub is asked once. It answers so only if the program has cancelled.
                throw new OperationCanceledException(_stop);
            case PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed when _last is { } last:
                ModeChange = new ModeChange(
                    ReadOrigin.Files,
                    ReadOrigin.Live,
                    ModeChangeReason.CaughtUp,
                    last.SequenceNumber
                );
                return PartitionItem.ModeChange;
            case PlaceOutcome.SomethingLater when _last is { } last:
                // The switch doesn't take place, so there is neither a mode change nor a gap item (ITEM-18, "A switch by choice").
                Failure = new PartitionFailure
                {
                    Behind = new HubBeginsLater(new Reference(last, _offset), check.Found?.Position),
                    LastSequenceNumber = last.SequenceNumber,
                };
                return PartitionItem.Failed;
            case PlaceOutcome.Failed:
                Failure = OfHub(check.Failure);
                return PartitionItem.Failed;
            default:
                // Another event under the number: its gap item comes, and then the failure. Without a last event, the events come.
                return null;
        }
    }
}
