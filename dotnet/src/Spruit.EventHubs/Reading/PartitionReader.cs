using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Reads one partition from its earliest event, from a number, a time, an offset or a checkpoint, or from its newest event on: first Capture's files, new ones included, and from their end on the
/// hub. For one caller at a time. No program can call it yet.
/// </summary>
/// <remarks>
/// <para>
/// It alone says in which order the items come. Before the first event of the files comes out, it looks whether the hub holds an older one, as when Capture was switched
/// on late. If so, the read is live from there on. As soon as the files have run out, it lists them again, and reads the new ones. If there are none, it looks in the hub
/// for the last event that it has given. If the hub has it, the read goes on there, behind a mode change. If not, it stays in the files, and lists and asks again as
/// <see cref="WaitSteps"/> says. If the hub is ahead and no file with an event comes for the silence time, it goes on in the hub all the same.
/// </para>
/// <para>
/// A start at a number begins in the files if they have that number. Otherwise the reader asks the hub how far the partition goes, and looks into the hub only if that
/// leaves it open which origin has the first event (decision 0164). A start at a time goes the same way. It begins with the files' first event of that time or later, without asking
/// the hub, if their last event before that time has the number right before it (decision 0165). A start at the newest event begins in the hub, and the files aren't even listed. At an offset, the
/// hub is asked first, and the files are searched only if it doesn't have the event (ITEM-19).
/// </para>
/// <para>
/// During the first look, files and hub are open at once: beside the list, one decoded block, a window of the bytes of one file, and what one receiver may hold. After
/// that, only one of the two is open, and the bytes of the files are gone before a receiver opens at their end. The list stays until the read is live: each new one is
/// compared with it. At that moment there are two. Nothing goes on between two calls.
/// </para>
/// </remarks>
internal sealed class PartitionReader
{
    private readonly PartitionToRead _partition;
    private readonly PartitionSources _sources;
    private readonly Start _start;
    private readonly CancellationToken _stop;

    /// <summary>Null from the files' own end on, and once the read is live or over. It holds the list and a file's bytes.</summary>
    private StorageFilesReader? _files;

    /// <summary>Null as long as the read is in the files, but for the looks before their first event and at their end.</summary>
    private HubReader? _hub;

    /// <summary>What the hub has said to those of its readers that this read has closed.</summary>
    private ShownNumbers _shown;

    /// <summary>The events that the read knows of, and hasn't come to. It can't pass one over without a word (invariant 7).</summary>
    private readonly RememberedEvents _remembered = new();

    /// <summary>At a start at a time: of the events before it, the one of the files with the greatest number, and the one that the hub has given. Null if there is none.</summary>
    private EventPosition? _greatestInFiles;
    private EventPosition? _greatestInHub;

    /// <summary>The number of the last event that the program has had, or has heard of in a gap item. At the beginning, that of the event from which the read goes on. Null if there is none.</summary>
    private long? _heard;

    /// <summary>The whole last listing. Null once the read is live or over.</summary>
    private PartitionListing? _list;

    /// <summary>The last file that has given an event. Null if there is none.</summary>
    private FileMark? _lastFile;

    /// <summary>That file has been counted as one that came too late.</summary>
    private bool _isLastFileCounted;

    /// <summary>Says what is due at the end of the files.</summary>
    private readonly WaitSteps _wait;

    /// <summary>Up to this moment it knows how much time has gone by. On the clock's own count.</summary>
    private long _toldUntil;

    /// <summary>The hub has had another event under the number of the last one. It names the two as they were when that was found (decision 0062, point 10).</summary>
    private LiveFailure? _mismatch;

    /// <summary>Set once it is known in which origin the read begins.</summary>
    private bool _hasBegun;

    /// <summary>What waits behind the item that has come out last, since a gap item for a remembered event is due in front of it. Null otherwise.</summary>
    private Rest? _rest;

    /// <summary>An item of an origin, or what is left of it.</summary>
    /// <param name="Item">What it is: events, or a gap item for one that can't be read.</param>
    /// <param name="Events">The events, if it has any.</param>
    /// <param name="Gap">What it says, if it is a gap item.</param>
    /// <param name="Origin">Where it comes from.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Rest(PartitionItem Item, List<EventHubsEvent> Events, Gap Gap, ReadOrigin Origin);

    /// <summary>The files hold nothing below the number of the start, and their reader has said so with a gap item. Whether that one comes out depends on the hub too.</summary>
    private bool _isMissingInFiles;

    /// <summary>The files' first item is in hand, and a gap item that comes before it is out. Null otherwise.</summary>
    private PartitionItem? _inHand;

    /// <summary>The start is at an offset, and the hub hasn't been asked for that yet.</summary>
    private bool _looksInHub;

    /// <summary>What came of that, if the hub hasn't shown the event.</summary>
    private PlaceCheck _atOffset;

    /// <summary>At a start at a number or a time that no event of the files reaches: their last event.</summary>
    private EventFields? _before;

    private readonly FirstCheckpoint _firstCheckpoint;

    /// <summary>An event has come out. A switch before that is no mode change (ITEM-13).</summary>
    private bool _hasGiven;

    /// <summary>
    /// The hub has given an event since the read went live, or one that can't be read. Before that, a lost place brings the read back to the files only if they hold something new, or it could go round in a circle
    /// (decision 0191, point 7).
    /// </summary>
    private bool _hasGivenLive;

    /// <summary>The hub's next item tells of the loss that a switch after a stall has found. The reader has made sure of the files for that, so it doesn't look into them again.</summary>
    private bool _isLossOfSwitch;

    /// <summary>The time of the last look into the files. If the read went on there, their reader still has its token.</summary>
    private LookTime? _lookTime;

    /// <summary>One more gap item, and the end that comes behind the gap items.</summary>
    private Gap? _nextGap;
    private PartitionFailure? _due;

    /// <summary>The same as <see cref="_due"/>, if it is an error in a file, what the strategy for storage has thrown, or a lack of memory. At most one of the two is there.</summary>
    private Exception? _dueInFile;

    /// <summary>The last event that the program has had, in this read or before its checkpoint. Null if there is none, or if the files don't hold the checkpoint's.</summary>
    private EventPosition? _last;

    /// <summary>The event behind which the read starts, if its start names one. Null otherwise.</summary>
    private EventPosition? _behind;

    /// <summary>Its offset and its merge time, as its origin had them.</summary>
    private string _offset = "";
    private DateTimeOffset? _mergeTime;

    /// <summary>The number of the last event that has come out, for an error. A checkpoint's event has not.</summary>
    private long? LastGiven => _hasGiven ? _last?.SequenceNumber : null;

    /// <summary>It is also set while a call is under way.</summary>
    private bool _isOver;

    /// <summary>What has ended the read, if that was an exception.</summary>
    private Exception? _error;

    private PartitionReader(
        PartitionToRead partition,
        PartitionSources sources,
        Start start,
        PartitionListing? files,
        CancellationToken stop
    )
    {
        _partition = partition;
        _sources = sources;
        _start = start;
        _firstCheckpoint = new FirstCheckpoint(start);
        _looksInHub = start is Start.AtOffset or Start.AfterOffset;
        _stop = stop;
        _files = files is null
            ? null
            : new StorageFilesReader(files, start, sources.FileLimits, sources.Parts, stop, alsoUsesHub: true)
            {
                Above = _firstCheckpoint,
            };
        _list = files;
        _wait = new WaitSteps(sources.Wait, _remembered);
        _toldUntil = sources.Clock.GetTimestamp();
        _heard = (start as Start.Resume)?.Event.Position.SequenceNumber;
        _behind = (start as Start.Resume)?.LastKnown;
        FileCount = _files?.FileCount;
        AlmostFitting = _files?.AlmostFitting;
    }

    /// <summary>
    /// How many names of files of the partition the first list has. With none, the read begins in the hub, and the format of the names can be the wrong one. Null if
    /// the start needs no list.
    /// </summary>
    public int? FileCount { get; }

    /// <summary>How many entries of the first listing have a name that almost fits. They are not in the list. Null if there is none.</summary>
    public long? AlmostFitting { get; }

    /// <summary>How many files came too late, in a place that the read had passed. They are not read (ITEM-22).</summary>
    public long TooLate { get; private set; }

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

    /// <summary>Lists the partition's files, unless the start needs none of them.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="sources">Where its events come from.</param>
    /// <param name="start">Where the read starts: at the earliest event, at a number, at a time, at or after an offset, at the newest event, or at a checkpoint that names an event.</param>
    /// <param name="stop">The program's, for the whole read. When it fires, the read ends.</param>
    /// <returns>The reader, or why there is no list. One of the two is null.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The start is at a negative number.</exception>
    /// <exception cref="NotSupportedException">A read of files and hub can't start there yet.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public static async Task<(PartitionReader? Reader, ListingFailure? Failure)> OpenAsync(
        PartitionToRead partition,
        PartitionSources sources,
        Start start,
        CancellationToken stop
    )
    {
        switch (start)
        {
            case Start.Newest:
                // None of the files can have the first event, and a list that fails would end a read that doesn't need it.
                return (new PartitionReader(partition, sources, start, files: null, stop), null);
            case Start.AtNumber(var number):
                ArgumentOutOfRangeException.ThrowIfNegative(number, nameof(start));
                break;
            case Start.Earliest or Start.AtTime or Start.AtOffset or Start.AfterOffset:
            // Where a read of files and hub goes on past a file that can't be read is open (ITEM-19).
            case Start.Resume { PastUnreadable: false }:
                break;
            default:
                throw new NotSupportedException("A read of files and hub can't start there yet.");
        }
        (PartitionListing? files, ListingFailure? failure) = await WholeListing
            .RunAsync(partition.FileNames(), sources.ListBounds, sources.Pages, stop)
            .ConfigureAwait(false);
        return files is null ? (null, failure) : (new PartitionReader(partition, sources, start, files, stop), null);
    }

    /// <summary>
    /// The checkpoint in front of the first event, as it stands now (ITEM-19). Null at the newest event until the hub has named that. It may be asked for while a call waits.
    /// </summary>
    public Start? FirstCheckpoint => _firstCheckpoint.Place;

    /// <summary>
    /// The step in front of the first item: afterwards, <see cref="FirstCheckpoint"/> is known. Only at the newest event does it have to ask the hub for that, and the read then begins by the same answer. It gives no
    /// item: an error or a gap item that is due behind the place comes with <see cref="ReadAsync"/>, which does all this if nobody has called it. After an exception or a false, the read is over as it is there.
    /// </summary>
    /// <returns>False if the read has ended on the way: see <see cref="Failure"/>.</returns>
    /// <exception cref="CaptureFormatException">Never by itself: only if the read has ended with it before.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async ValueTask<bool> FindFirstCheckpointAsync() =>
        _firstCheckpoint.IsKnown || await RunAsync(untilPlace: true).ConfigureAwait(false) is not PartitionItem.Failed;

    /// <summary>
    /// Goes on to the next item. It waits for as long as nothing comes, in the files and at the hub. After an exception or <see cref="PartitionItem.Failed"/> the read is over, and each
    /// further call gives the same again. <see cref="PartitionItem.End"/> comes only after <see cref="Close"/>.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. The good events before the fault have come out.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async ValueTask<PartitionItem> ReadAsync() =>
        // Without a place to stop at, it goes on until there is an item.
        (await RunAsync(untilPlace: false).ConfigureAwait(false)).GetValueOrDefault(PartitionItem.End);

    /// <summary>Goes on to the next item, or only until it is known where the read begins.</summary>
    /// <returns>Null if that is known, and nothing has come out.</returns>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> RunAsync(bool untilPlace)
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
        long? lastGiven = LastGiven;
        // It stays so if an exception of any kind ends the read.
        _isOver = true;
        try
        {
            if (untilPlace && await FindPlaceAsync().ConfigureAwait(false))
            {
                goesOn = true;
                return null;
            }
            PartitionItem item = untilPlace ? PartitionItem.Failed : await ReadOnAsync().ConfigureAwait(false);
            NoteHeard(item);
            _firstCheckpoint.Comes(item, Events);
            goesOn = item is not (PartitionItem.End or PartitionItem.Failed);
            return item;
        }
        catch (OperationCanceledException up)
            when (_stop.IsCancellationRequested && _lookTime is { } look && up.CancellationToken == look.Token)
        {
            // The program knows its own token, and not that of a look.
            OperationCanceledException own = new(up.Message, up, _stop);
            _error = own;
            throw own;
        }
        catch (Exception error) when (GivesWay(error, lastGiven))
        {
            return PartitionItem.Failed;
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

    /// <summary>Opens the hub for a start at the newest event, as the first item does, and has it name that event.</summary>
    /// <returns>False if the hub ends the read: see <see cref="Failure"/>.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<bool> FindPlaceAsync()
    {
        // The question would go out also for a program that has given up.
        _stop.ThrowIfCancellationRequested();
#pragma warning disable Ex0100 // It can start there.
        HubReader hub = _hub ??= OpenHub();
#pragma warning restore Ex0100
        if (await hub.FindFirstCheckpointAsync(_stop).ConfigureAwait(false))
        {
            return true;
        }
        Failure = OfHub(hub.Failure);
        return false;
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
        _list = null;
        _rest = null;
        _lookTime?.Dispose();
        _hub?.Close();
    }

    /// <summary>This item comes out. The program has then had, or heard of, all up to a number.</summary>
    private void NoteHeard(PartitionItem item)
    {
        EventPosition? last =
            item is PartitionItem.Events ? PositionOf(Events[^1])
            : item is PartitionItem.Gap ? Gap.UnreadableEvent
            : null;
        if (last is { SequenceNumber: var number })
        {
            _heard = number;
            _remembered.Heard(number);
        }
        else if (item is PartitionItem.Gap)
        {
            _remembered.Told(Gap);
        }
        // The wait for the next file has to know whether the hub is ahead.
        _wait.Look();
    }

    /// <summary>
    /// Whether the program hears of something else than this exception: of what the hub's reader knows already, if that has no higher rank (decision 0200, point 1). That can be a refused place while the read looks
    /// into the files, or what the strategy has thrown at a question. A cancellation of the program's gives way to nothing.
    /// </summary>
    /// <param name="error">What was thrown.</param>
    /// <param name="lastGiven">The number of the last event that has come out before this call. Those of this call don't come out.</param>
    private bool GivesWay(Exception error, long? lastGiven)
    {
        if (_hub is not { } hub || (error is OperationCanceledException && _stop.IsCancellationRequested))
        {
            return false;
        }
        FailureRank rank = RankOf(error);
        LiveFailure? first = hub.Failure ?? hub.WaitingFailure;
        // What is still behind the events of this call goes first only if its place is a better one.
        if (hub.KnownEnd is { } due && due.Rank < rank && !(first?.Rank <= due.Rank))
        {
            first = due;
        }
        if (first is not { } known || known.Rank > rank)
        {
            return false;
        }
        Failure = OfHub(known with { LastSequenceNumber = lastGiven }) with { LastSequenceNumber = lastGiven };
        return true;
    }

    /// <summary>The place of an exception among several failures. What no one here throws is from the program's strategy for storage.</summary>
    private static FailureRank RankOf(Exception error) =>
        error switch
        {
            CaptureFormatException { Error: CaptureError.SequenceNumberNotRising } => FailureRank.Sign,
            CaptureFormatException => FailureRank.Other,
            _ => LackOfMemory.IsIn(error) ? FailureRank.NoMemory : FailureRank.Strategy,
        };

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
        if (WhatWaits() is { } waiting)
        {
            return waiting;
        }
        if (_hub is null)
        {
            // Since the last call, the program wanted nothing.
            PassTime(isWaiting: false);
        }
        if (_looksInHub && await LookForOffsetAsync().ConfigureAwait(false) is { } none)
        {
            return none;
        }
        while (true)
        {
            if (_files is { } files && await ReadFilesAsync(files).ConfigureAwait(false) is { } item)
            {
                return item;
            }
            // The hub's receiver gives what has come also to a caller that has given up. On a busy partition, a cancelled read would then never end.
            _stop.ThrowIfCancellationRequested();
            if (_hub is { } hub)
            {
                return await ReadHubAsync(hub).ConfigureAwait(false);
            }
            if (_lastFile is null)
            {
                // No file has held an event for this start, and nothing has come out yet. So this is no switch (ITEM-13).
                _list = null;
#pragma warning disable Ex0100 // It can start there.
                _hub = OpenHub();
#pragma warning restore Ex0100
                _hub.Join(_before, first: null);
                if (
                    _before is { } before
                    && await CompareAsync(_hub, before.Number, before).ConfigureAwait(false) is { } end
                )
                {
                    return end;
                }
            }
            else if (await WaitAtTheEndAsync().ConfigureAwait(false) is { } found)
            {
                return found;
            }
        }
    }

    /// <summary>What an earlier call has left: the rest of an item, one more gap item, or the end behind that. Null if nothing waits.</summary>
    /// <exception cref="CaptureFormatException">The end is an error in a file.</exception>
    private PartitionItem? WhatWaits()
    {
        if (_rest is { } rest)
        {
            _rest = null;
            return Take(rest.Item, rest.Events, rest.Gap, rest.Origin);
        }
        if (_nextGap is { } next)
        {
            _nextGap = null;
            Gap = next;
            return PartitionItem.Gap;
        }
        if (_dueInFile is { } inFile)
        {
            ExceptionDispatchInfo.Throw(inFile);
        }
        if (_due is { } due)
        {
            Failure = due;
            return PartitionItem.Failed;
        }
        return null;
    }

    /// <summary>The next item of a live read. If the hub has lost its last event, that can be one of the files.</summary>
    /// <exception cref="CaptureFormatException">The files have another event under the number of the hub's next one, and its offset can't be used.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem> ReadHubAsync(HubReader hub)
    {
        PartitionItem item = await hub.ReadAsync(_stop).ConfigureAwait(false);
        Loss? found = LossIn(hub, item);
        if (
            found is not null
            && (hub.HasThrown || hub.KnownEnd is { Rank: FailureRank.Strategy or FailureRank.NoMemory })
        )
        {
            // This item waits for a look into the files, and after a failure there is none (decision 0200, point 6). What has failed comes behind it. If this was no gap item but the hub's refusal, its reader has ended: then it
            // gives nothing else, and the refusal stands.
            item = await hub.ReadAsync(_stop).ConfigureAwait(false);
        }
        else if (found is { } loss && await LookInTimeAsync(hub, loss).ConfigureAwait(false) is { } back)
        {
            return back;
        }
        return FromHub(hub, item);
    }

    /// <summary>
    /// What a question in a silence has failed with, if the program hasn't heard of that yet. It comes before the read leaves the hub, and before every other error but two: a sign, and if memory ran out over the question, what the strategy has thrown (decisions 0183 and 0200). Null if nothing waits.
    /// </summary>
    private PartitionFailure? WaitingIn(HubReader hub) =>
        hub.WaitingFailure is { } earlier ? OfHub(earlier with { LastSequenceNumber = LastGiven }) : null;

    /// <summary>The files' next item.</summary>
    /// <returns>Null if they have run out.</returns>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> ReadFilesAsync(StorageFilesReader files)
    {
        if (_inHand is { } held)
        {
            _inHand = null;
            return FromFiles(files, held);
        }
        if (_start is Start.Resume resume && !_hasBegun)
        {
            _hasBegun = true;
            return await GoOnFromAsync(files, resume).ConfigureAwait(false);
        }
        PartitionItem item = await files.ReadAsync().ConfigureAwait(false);
        if (item is PartitionItem.Gap && files.Gap.Reason is GapReason.StartUnavailable)
        {
            _isMissingInFiles = true;
            item = await files.ReadAsync().ConfigureAwait(false);
        }
        if (_start is Start.AtOffset or Start.AfterOffset && !_hasBegun)
        {
            return BeginAtOffset(files, item);
        }
        // Only the files' own end leads to the hub. Behind a file that could not be read, events would be missing without a sign.
        if (item is PartitionItem.End)
        {
            EndFiles(files);
            return null;
        }
        return item is PartitionItem.Events && !_hasBegun
            ? await BeginAsync(files).ConfigureAwait(false)
            : FromFiles(files, item);
    }

    /// <summary>
    /// Looks in the hub for the event that has the start's offset. If the hub has it, the read is live from there on, also if the files have it too. If it has another one, says
    /// nothing, refuses the offset or can't be asked for it, the files are searched (ITEM-19).
    /// </summary>
    /// <returns>The end of the read, if the hub can't be read. Null otherwise.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> LookForOffsetAsync()
    {
        _looksInHub = false;
#pragma warning disable Ex0100 // It can start there.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        // From now on, the reader's own end closes it.
        _hub = hub;
        PlaceCheck check = await hub.CheckAsync(_stop).ConfigureAwait(false);
        _stop.ThrowIfCancellationRequested();
        if (check.Outcome is PlaceOutcome.Passed)
        {
            BeginBehind(check.Found?.Position);
            _files = null;
            _list = null;
            return null;
        }
        if (check.Failure is { OffsetNotFound: null } failure)
        {
            Failure = OfHub(failure);
            return PartitionItem.Failed;
        }
        _atOffset = check;
        CloseHub();
        return null;
    }

    /// <summary>The event that has the start's offset is found. The read begins with it, or right behind it.</summary>
    private void BeginBehind(EventPosition? found)
    {
        _heard = found?.SequenceNumber;
        _behind = _start is Start.AfterOffset ? found : null;
    }

    /// <summary>
    /// The files' first item at a start at an offset that the hub doesn't have. The event that they have found is held against the hub's one, as a checkpoint's event would be (ITEM-19).
    /// </summary>
    /// <param name="files">They have looked for it.</param>
    /// <param name="item">What they gave then.</param>
    private PartitionItem BeginAtOffset(StorageFilesReader files, PartitionItem item)
    {
        _hasBegun = true;
        if (files.Found is not { Position: { } position } found)
        {
            if (files.Failure?.Files is not { } inFiles)
            {
                return FromFiles(files, item);
            }
            Failure = new PartitionFailure
            {
                Offset = new OffsetNotFound(
                    _atOffset.Failure?.OffsetNotFound ?? OffsetAnswer.Nothing,
                    _atOffset.Failure?.OtherNumber ?? inFiles.OtherNumber,
                    inFiles
                ),
            };
            return PartitionItem.Failed;
        }
        BeginBehind(position);
        if (_atOffset.Found is { } shown && WayBack.IsOfAnotherHistory(shown.Position, position))
        {
            BeginningsDiffer two = new(new Reference(position, found.Offset), shown.Position, shown.Offset);
            return EndAtBeginnings(new PartitionFailure { Beginnings = two }, _behind, missing: null);
        }
        if (item is PartitionItem.End)
        {
            Failure = new PartitionFailure { NothingBehind = position };
            return PartitionItem.Failed;
        }
        RememberUnusable(position);
        if (_atOffset.Found is { } other)
        {
            Start.Resume wanted = new(
                new Reference(position, found.Offset),
                IsDue: _start is Start.AtOffset,
                MergeTime: null,
                PastUnreadable: false
            );
            // One with a lower number is no failure here. It only shows that the offset has come more than once.
            PlaceCheck check = LivePlace.Check(wanted, other);
            if (check.Outcome is PlaceOutcome.SomethingLater)
            {
                _remembered.Saw(new KnownEvent(other.Position));
            }
            else if (check.Outcome is PlaceOutcome.AnotherEvent && AfterCheck(check, isStalled: false) is { } gap)
            {
                _inHand = item;
                Gap = Gap with { NextFound = NextOf(files, item) };
                return gap;
            }
        }
        return FromFiles(files, item);
    }

    /// <summary>The event with which the files go on after this item of theirs. Null if nobody knows.</summary>
    private static EventPosition? NextOf(StorageFilesReader files, PartitionItem item) =>
        item is PartitionItem.Events ? PositionOf(files.Events[0])
        : item is PartitionItem.Gap ? files.Gap.NextFound
        : null;

    /// <summary>The hub has shown an event that can't be used, and it isn't the one of the start. If it comes behind that, the read must not go past it without a sign. Without a time, its number has to do.</summary>
    /// <param name="own">The event of the start, in the files.</param>
    private void RememberUnusable(EventPosition own)
    {
        if (_atOffset.Unusable is { SequenceNumber: { } number } fault && number > own.SequenceNumber)
        {
            _remembered.Saw(new KnownEvent(number, fault.EnqueuedTime));
        }
    }

    /// <summary>
    /// The first item of a read that goes on from a checkpoint. If the files hold its event, it begins there. If they don't, nothing of theirs comes out before the hub has been asked: it can still have that
    /// event, or others in front of the files' next one (ITEM-19, decision 0177).
    /// </summary>
    /// <returns>Null if the read goes on in the hub, or waits at the end of the files.</returns>
    /// <exception cref="CaptureFormatException">A file that the search needs can't be read, and the hub doesn't have the event either.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> GoOnFromAsync(StorageFilesReader files, Start.Resume start)
    {
        PartitionItem item = PartitionItem.Failed;
        try
        {
            item = await files.ReadAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The search is over, so this is the fault of a file that can't be used, or what goes before that: the strategy's failure, or a lack of memory in the same request.
        catch (Exception error)
            when (files.CheckpointEnd is { Step: CheckpointStep.Failed, IsForTheHub: true }
                && (error is CaptureFormatException || files.HasEndedByRequest)
            )
#pragma warning restore CA1031
        {
            // The hub comes first. If the files are asked again, they give this error again.
        }
        // Without a file, there was no search.
        CheckpointEnd end = files.CheckpointEnd
            ?? new CheckpointEnd(
                item is PartitionItem.End ? CheckpointStep.AtEnd : CheckpointStep.Failed,
                File: 0,
                Next: null,
                IsPastUnreadable: false
            );
        if (end.Step is CheckpointStep.AtCheckpoint && !start.IsDue)
        {
            (_last, _offset, _mergeTime) = (start.Event.Position, start.Event.Offset, start.MergeTime);
        }
        if (end.IsForTheHub)
        {
            return await AskForCheckpointAsync(files, item, start, end).ConfigureAwait(false);
        }
        if (item is not PartitionItem.End)
        {
            return FromFiles(files, item);
        }
        EndFiles(files);
        return null;
    }

    /// <summary>The files don't have the checkpoint's event. Asks the hub for it, and chooses where the read goes on.</summary>
    /// <param name="files">They have given their first item, or their error.</param>
    /// <param name="item">That item.</param>
    /// <param name="start">The checkpoint.</param>
    /// <param name="end">How the search in the files has ended.</param>
    /// <returns>Null if the read goes on in the hub.</returns>
    /// <exception cref="CaptureFormatException">A file that the search needs can't be read, and the hub doesn't have the event either.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> AskForCheckpointAsync(
        StorageFilesReader files,
        PartitionItem item,
        Start.Resume start,
        CheckpointEnd end
    )
    {
#pragma warning disable Ex0100 // It can start at an event.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        // From now on, the reader's own end closes it.
        _hub = hub;
        PlaceCheck check = (
            await InTimeAsync(hub, static (asked, stop) => asked.CheckAsync(stop)).ConfigureAwait(false)
        ).GetValueOrDefault();
        _stop.ThrowIfCancellationRequested();
        bool isOld = IsOlder(end.SoundNext?.Position, start.Event.Position);
        if (check is { HasThrown: true, Gap: { Reason: GapReason.LivePositionMissing } missing })
        {
            return EndByStrategy(start, end, check, missing, isOld);
        }
        switch (check.Outcome)
        {
            case PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed:
                return GoLive(isOld ? null : Known(end.Next));
            case PlaceOutcome.Failed when !isOld && check.Later is { } unusable && IsNotBehind(end.Next, unusable):
                // The hub's event can't be used, but the files' one comes first, or is the same one.
                break;
            case PlaceOutcome.AnotherEvent or PlaceOutcome.Failed:
                // What the hub says is said by its reader, with the gap item in front of it.
                return GoLive(seen: null);
            case var _ when isOld && hub.LastTrouble is { } trouble:
                // No receiver is open, so nobody knows whether the hub has the checkpoint's event.
                Failure = OfHub(trouble);
                return PartitionItem.Failed;
            case var _ when isOld && end.SoundNext is { } old:
                return EndAt(start, new HistoriesDiffer(start.Event, KnownIn: null, old, ReadOrigin.Files));
            default:
                break;
        }
        if (!end.IsPastUnreadable || end.Step is not CheckpointStep.Failed)
        {
            return ChooseNext(files, item, start, end, check);
        }
        if (end.Next is null && check.Found is null && !start.IsDue)
        {
            // Without a later event anywhere, the hub's newest one can show that nothing is missing in that file (ITEM-19, "A blob that cannot be read, at a start").
            RangeReply? reply = await AskForNewestAsync().ConfigureAwait(false);
            if (SilentLink.EndOf(reply) is { } failed)
            {
                Failure = OfHub(failed);
                return PartitionItem.Failed;
            }
            if (reply?.Answer?.Range is { } range && range.NewestNumber == start.Event.Position.SequenceNumber)
            {
                return CompareWithNewest(hub, start, range);
            }
        }
        // That is their error, so the read ends, and closes the hub.
        return FromFiles(files, await files.ReadAsync().ConfigureAwait(false));
    }

    /// <summary>
    /// The files don't have the checkpoint's event, and the hub hasn't brought it in time. The read goes on with the earliest later one that the two have shown, as a rule behind a gap item (ITEM-18, "A lost
    /// place"). Without a later one, it waits at the hub. If the two show different histories, it ends.
    /// </summary>
    /// <param name="files">They have given their first item.</param>
    /// <param name="item">That item.</param>
    /// <param name="start">The checkpoint.</param>
    /// <param name="end">How the search in the files has ended.</param>
    /// <param name="check">What the hub has shown: its first event behind the checkpoint, or none in the time for that.</param>
    private PartitionItem? ChooseNext(
        StorageFilesReader files,
        PartitionItem item,
        Start.Resume start,
        in CheckpointEnd end,
        in PlaceCheck check
    )
    {
        if (end.Next is not { } next)
        {
            // The hub's reader gives the gap item. If nothing has come, it waits, and asks the hub after a silence.
            return GoLive(seen: null);
        }
        if (end.SoundNext is { } sound && check.Found is { } inHub && Differ(sound.Position, inHub.Position))
        {
            return EndAt(start, new HistoriesDiffer(sound, ReadOrigin.Files, inHub, ReadOrigin.Live));
        }
        if (check.Later is { } later)
        {
            if (later.Number < next.Number)
            {
                return GoLive(Known(next));
            }
            // The hub was asked for the checkpoint's event and doesn't have it, as at a check that fails.
            _wait.FoundLater(later);
        }
        CloseHub();
        if (item is PartitionItem.Gap || end.IsPastUnreadable)
        {
            return FromFiles(files, item);
        }
        // The files give no item before the next number. For a read that also uses the hub, the rules have no such exception (invariant 5). If that event can't be used, the files' error follows.
        _inHand = item is PartitionItem.Events ? item : null;
        Gap = new Gap(GapReason.FilesPositionMissing, start.LastKnown, next.Position);
        return PartitionItem.Gap;
    }

    /// <summary>
    /// The program's strategy has thrown as it heard of the hub's first event, and neither source has the checkpoint's. Nobody asks any further. What the two have shown by then comes first: that they have two
    /// histories, or else what is missing in front of the event with which the read would go on (decision 0200).
    /// </summary>
    /// <param name="start">The checkpoint.</param>
    /// <param name="end">How the search in the files has ended.</param>
    /// <param name="check">What the hub has shown.</param>
    /// <param name="missing">Its gap item.</param>
    /// <param name="isOld">The files' next event is much earlier than the checkpoint's. It doesn't count as a later one.</param>
    private PartitionItem EndByStrategy(
        Start.Resume start,
        in CheckpointEnd end,
        in PlaceCheck check,
        Gap missing,
        bool isOld
    )
    {
        CloseHub();
        PartitionFailure failure = OfHub(check.Failure);
        if (end.IsPastUnreadable)
        {
            // A file that can't be read could hold the checkpoint's event. So nobody knows whether anything is missing, or whether the two have two histories (decision 0162, point 6).
            Failure = failure;
            return PartitionItem.Failed;
        }
        bool isAnother =
            check.Found is { Position: var inHub }
            && (isOld || (end.SoundNext is { } sound && Differ(sound.Position, inHub)));
        long inTheHub = check.Found?.Position.SequenceNumber ?? check.Unusable?.SequenceNumber ?? long.MaxValue;
        Gap =
            isAnother ? new Gap(GapReason.PositionMismatch, start.LastKnown, NextFound: null)
            : isOld || end.Next is not { } next || inTheHub < next.Number ? missing
            : new Gap(GapReason.FilesPositionMissing, start.LastKnown, next.Position);
        _due = failure;
        return PartitionItem.Gap;
    }

    /// <summary>Whether the files' next event comes before the hub's one, or is the same one as far as their fields tell.</summary>
    private static bool IsNotBehind(EventFields? inFiles, KnownEvent inHub) =>
        inFiles is { } next
        && (
            next.Number < inHub.Number
            || (next.Number == inHub.Number && (next.Position is not { } position || inHub.Is(position)))
        );

    /// <summary>Whether the next events of the files and of the hub can't be of one history: they have one number and two times, or the hub's one has the lower number and is much later.</summary>
    private static bool Differ(EventPosition inFiles, EventPosition inHub) =>
        inHub.SequenceNumber == inFiles.SequenceNumber
            ? !IsSame(inHub, inFiles)
            : WayBack.IsOfAnotherHistory(inHub, inFiles);

    /// <summary>The read goes on in the hub that is open, before its first event.</summary>
    /// <param name="seen">The files' next event. Null if there is none that has to come.</param>
    private PartitionItem? GoLive(KnownEvent? seen)
    {
        _files = null;
        _list = null;
        if (seen is { } one)
        {
            _remembered.InFiles(one);
        }
        return null;
    }

    /// <summary>An event of the files, as far as its fields can be used.</summary>
    private static KnownEvent? Known(EventFields? one) =>
        one is { } fields ? new KnownEvent(fields.Number, fields.Position?.EnqueuedTime) : null;

    /// <summary>The read ends, behind a gap item that can't tell which event comes next.</summary>
    private PartitionItem EndAt(Start.Resume start, HistoriesDiffer two)
    {
        CloseHub();
        Gap = new Gap(GapReason.PositionMismatch, start.LastKnown, NextFound: null);
        _due = new PartitionFailure { Histories = two };
        return PartitionItem.Gap;
    }

    /// <summary>The same as <see cref="WayBack.IsOlder"/>, for an event that may not be there.</summary>
    private static bool IsOlder(EventPosition? higher, EventPosition lower) =>
        higher is { } one && WayBack.IsOlder(one, lower);

    /// <summary>The hub's newest event has the checkpoint's number, and nothing has come behind it. If it is that event, nothing is missing, and the read waits in the hub. Otherwise the hub has another history, and the read ends.</summary>
    /// <param name="hub">It waits for the next event.</param>
    /// <param name="start">The checkpoint.</param>
    /// <param name="range">The hub's answer.</param>
    /// <returns>Null if the read goes on without an item.</returns>
    private PartitionItem? CompareWithNewest(HubReader hub, Start.Resume start, in PartitionRange range)
    {
        PlaceCheck check = LivePlace.Check(
            start,
            new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset)
        );
        if (check.Outcome is PlaceOutcome.AnotherEvent)
        {
            CloseHub();
            _due = OfHub(check.Failure);
        }
        else
        {
            hub.Confirm();
            _ = GoLive(seen: null);
        }
        if (check.Gap is not { } gap)
        {
            return null;
        }
        Gap = gap;
        return PartitionItem.Gap;
    }

    /// <summary>Asks the hub how far its partition goes. The question begins only now, so an older answer can't count.</summary>
    /// <returns>What came of it. If the time for the answer is over, the reply says so.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private ValueTask<RangeReply?> AskForNewestAsync() => AskForNewestAsync(_sources.HubQuestion);

    /// <inheritdoc cref="AskForNewestAsync()"/>
    /// <param name="hub">How it is asked. All of that together has one answer time.</param>
    private async ValueTask<RangeReply?> AskForNewestAsync(IHubQuestion hub)
    {
        ReceiverRequest request = _partition.LiveRequest(_sources.Waiting);
        LastingQuestion question = new(
            hub,
            new RangeQuestion(request.Namespace, request.Hub, request.ConsumerGroup, request.Partition),
            _sources.AnswerTime,
            _sources.Clock
        );
        RangeReply? reply;
        try
        {
            reply = await question.AskAsync(_stop).ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            question.Close();
            throw;
        }
        if (reply is null)
        {
            question.Close();
            _stop.ThrowIfCancellationRequested();
        }
        return reply;
    }

    /// <summary>What the hub gives in place of the last event.</summary>
    /// <param name="Number">The number of its next event. Null if it has shown none.</param>
    /// <param name="Next">That event. Null also if its time can't be used.</param>
    /// <param name="IsRefused">The hub refuses the place, so the read can't stay there.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Loss(long? Number, EventPosition? Next, bool IsRefused = false);

    /// <summary>
    /// Whether this item says that the hub no longer has the read's last event: a gap item, or the end since the hub refuses the place. If a gap item without a next event is out, the program has
    /// heard of all that is missing up to the next one, and nobody looks again.
    /// </summary>
    private Loss? LossIn(HubReader hub, PartitionItem item)
    {
        bool isKnown = _isLossOfSwitch;
        _isLossOfSwitch = false;
        // Without a last event, there is nothing to look for.
        if (isKnown || _last is null || _remembered.IsGapOpen)
        {
            return null;
        }
        return item switch
        {
            PartitionItem.Gap when hub.Gap is { Reason: GapReason.LivePositionMissing, NextFound: var next } =>
                new Loss(next?.SequenceNumber ?? hub.NumberBehindLoss, next),
            // If something else has failed too, that is the end.
            PartitionItem.Failed
                when hub.Failure is { PlaceLost.Found: null, Tries: null } && hub.WaitingFailure is null => new Loss(
                null,
                null,
                IsRefused: true
            ),
            _ => null,
        };
    }

    /// <summary>Looks into the files for as long as that makes progress.</summary>
    /// <param name="hub">It has given its item for the lost place, and that one hasn't come out.</param>
    /// <param name="loss">What that one says.</param>
    /// <returns>The next item. Null if the read stays live, also since the time was up. Then the hub's item is the next one.</returns>
    /// <exception cref="CaptureFormatException">The files have another event under the number of the hub's next one, and its offset can't be used.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> LookInTimeAsync(HubReader hub, Loss loss)
    {
        // The files of the last look have run out, or the read would not be live.
        _lookTime?.Dispose();
        LookTime time = new(_sources.AnswerTime, _sources.Clock, _stop);
        // From now on, the reader's own end lets go of it.
        _lookTime = time;
        try
        {
            return await LookInFilesAsync(hub, loss, time).ConfigureAwait(false);
        }
        catch (OperationCanceledException up)
            when (up.CancellationToken == time.Token && !_stop.IsCancellationRequested)
        {
            // One of the program's strategy has another token. It ends the read, also if the time is up by then.
            return WhenTheLookFails();
        }
    }

    /// <summary>
    /// The hub no longer has the last event. Looks for it in the files, and goes back to them if they can carry the read on, and the hub's next event isn't the earlier one (ITEM-18, "A lost place"). The
    /// hub's reader stays open meanwhile, with its next event in hand.
    /// </summary>
    /// <param name="hub">It has given its item for the lost place, and that one hasn't come out.</param>
    /// <param name="loss">What that one says.</param>
    /// <param name="time">The look's own.</param>
    /// <returns>The next item. Null if the read stays live. Then the hub's item is the next one.</returns>
    /// <exception cref="CaptureFormatException">The files have another event under the number of the hub's next one, and its offset can't be used.</exception>
    /// <exception cref="OperationCanceledException">The time is up, or the program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> LookInFilesAsync(HubReader hub, Loss loss, LookTime time)
    {
        (PartitionListing? list, _) = await WholeListing
            .RunAsync(_partition.FileNames(), _sources.ListBounds, Watched(_sources.Pages, time), time.Token)
            .ConfigureAwait(false);
        if (list is null || _last is not { } last)
        {
            return WhenTheLookFails();
        }
        Start.Resume from = new(new Reference(last, _offset), IsDue: false, _mergeTime, PastUnreadable: false);
        StorageFilesReader files = new(
            list,
            from,
            _sources.FileLimits,
            Watched(_sources.Parts, time),
            time.Token,
            alsoUsesHub: true
        );
        (PartitionItem? item, Gap? unproven, CaptureFormatException? error) = await FirstBehindAsync(files)
            .ConfigureAwait(false);
        if (item is PartitionItem.End && files.CheckpointEnd is null)
        {
            // Without a file, there was no search.
            return null;
        }
        // If a file in front of their next event can't be read, what the others show still counts. For one in the archive tier, the files' reader gives no exception, but this item.
        if (
            !time.TryFinish()
            || files.CheckpointEnd is not { } end
            || (item is PartitionItem.Failed && end is not { Step: CheckpointStep.Failed, IsPastUnreadable: true })
        )
        {
            files.Close();
            return WhenTheLookFails();
        }
        if (error is not null && end.Step is CheckpointStep.AtCheckpoint)
        {
            // The files hold the last event, and can't go on right behind it.
            if (files.Unusable is { } next)
            {
                _remembered.InFiles(next);
            }
            files.Close();
            return WhenTheLookFails();
        }
        EventPosition? behind =
            item is PartitionItem.Events ? PositionOf(files.Events[0])
            : item is PartitionItem.Gap ? files.Gap.NextFound
            : null;
        // If their gap item names an event that can't be used, or none since that has no time, the files can't go on with it.
        KnownEvent? unusable =
            item is PartitionItem.Gap && files.Unusable is { } bad && !(bad.Number > behind?.SequenceNumber)
                ? bad
                : null;
        if (
            (unusable is not null || (behind is null && !_hasGivenLive))
            && end.Step is CheckpointStep.AtCheckpoint
            && !loss.IsRefused
        )
        {
            // They can't carry the read on. Or it has just come from there, and nothing new is there.
            if (unusable is { } known)
            {
                _remembered.InFiles(known);
            }
            files.Close();
            return null;
        }
        return GoOnAfter(hub, loss, new Look(files, list, from, item, unproven, end, behind));
    }

    /// <summary>What a look into the files has found.</summary>
    /// <param name="Files">They have been searched for the last event, and have their next item in hand.</param>
    /// <param name="List">All of them.</param>
    /// <param name="From">The last event.</param>
    /// <param name="Item">What they gave first behind it. Null if that was an error.</param>
    /// <param name="Unproven">The gap item in front of it, if only the offset of the last event is another one.</param>
    /// <param name="End">How the search has ended.</param>
    /// <param name="Behind">If they hold the last event: the one behind it. Null if there is none yet, or if it can't be read.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Look(
        StorageFilesReader Files,
        PartitionListing List,
        Start.Resume From,
        PartitionItem? Item,
        Gap? Unproven,
        CheckpointEnd End,
        EventPosition? Behind
    );

    /// <summary>Goes on in the files or in the hub, by what both have shown.</summary>
    /// <returns>The next item. Null if the read stays live.</returns>
    /// <exception cref="CaptureFormatException">The files have another event under the number of the hub's next one, and its offset can't be used.</exception>
    private PartitionItem? GoOnAfter(HubReader hub, Loss loss, in Look look)
    {
        StorageFilesReader files = look.Files;
        CheckpointEnd end = look.End;
        WayBackStep step = WayBack.Choose(
            look.From.Event.Position,
            loss.Number,
            loss.Next,
            end,
            look.Behind,
            canFollow: hub.NextInHand is not null
        );
        // If the read stays live, the hub's reader says so itself, behind the events that are still good.
        PartitionFailure? waiting = WaitingIn(hub);
        switch (step)
        {
            case WayBackStep.ToFiles when waiting is not null:
                files.Close();
                Failure = waiting;
                return PartitionItem.Failed;
            case WayBackStep.ToFiles:
                RememberNext(loss);
                GoBack(files, look.List, look.Item);
                _nextGap = look.Unproven ?? MissingInFiles(look.From, look.Item, end);
                return PartitionItem.ModeChange;
            case WayBackStep.AnotherEvent:
                CloseHub();
                (_files, _hasBegun) = (files, true);
                // Their gap item for the mismatch. Their error comes behind it, or what waits.
                _due = waiting;
                return FromFiles(files, look.Item.GetValueOrDefault());
            case WayBackStep.HistoriesDiffer when end.SoundNext is { } sound && hub.NextInHand is { } live:
                // Without its offset, the hub's event would be no mismatch. It ends the read by itself then.
                files.Close();
                PartitionItem item = EndAt(
                    look.From,
                    new HistoriesDiffer(sound, ReadOrigin.Files, live, ReadOrigin.Live)
                );
                _due = waiting ?? _due;
                return item;
            case WayBackStep.ErrorOfFiles when files.ErrorOfNext(look.List) is { } fault:
                files.Close();
                if (waiting is not null)
                {
                    Failure = waiting;
                    return PartitionItem.Failed;
                }
                fault.SetLast(LastGiven);
                ExceptionDispatchInfo.Throw(fault);
                break;
            case WayBackStep.StayLiveAndRemember when (look.Behind ?? end.Next?.Position) is { } next:
                _remembered.InFiles(new KnownEvent(next));
                break;
            default:
                if (end.Next is { Position: null, Number: var number })
                {
                    // The hub's gap item covers it if it lies in front of the hub's next event.
                    _remembered.InFiles(new KnownEvent(number, Time: null));
                }
                break;
        }
        files.Close();
        return null;
    }

    /// <summary>What the files give first behind the last event, once they have been searched for it.</summary>
    /// <returns>
    /// The item, and a gap item in front of it if only the offset of the last event is another one. In place of the item, the error if a file or an event can't be read there.
    /// </returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private static async ValueTask<(
        PartitionItem? Item,
        Gap? Unproven,
        CaptureFormatException? Error
    )> FirstBehindAsync(StorageFilesReader files)
    {
        Gap? unproven = null;
        try
        {
            PartitionItem item = await files.ReadAsync().ConfigureAwait(false);
            // Another one, as between two files, stands for what the files give first.
            if (item is PartitionItem.Gap && files.Gap.Reason is GapReason.PositionUnproven)
            {
                unproven = files.Gap;
                item = await files.ReadAsync().ConfigureAwait(false);
            }
            return (item, unproven, null);
        }
        catch (CaptureFormatException error)
        {
            return (null, unproven, error);
        }
    }

    /// <summary>The same source, and each request tells the look when it makes progress.</summary>
    private static PageSource Watched(PageSource pages, LookTime time) =>
        pages with
        {
            Around = work => new WatchedWork<ListingPage>(pages.Around?.Invoke(work) ?? work, time.Progressed),
        };

    /// <inheritdoc cref="Watched(PageSource, LookTime)"/>
    private static PartSource Watched(PartSource parts, LookTime time) =>
        parts with
        {
            Around = work => new WatchedWork<int>(parts.Around?.Invoke(work) ?? work, time.Progressed),
            AroundQuestion = work => new WatchedWork<EntryProperties>(
                parts.AroundQuestion?.Invoke(work) ?? work,
                time.Progressed
            ),
        };

    /// <summary>
    /// The files can't be listed, or one that can hold the last event or what comes right behind it can't be read, or the look has made no progress for its time. The read stays live, behind the hub's gap item.
    /// Without a receiver, it ends with the hub's refusal.
    /// </summary>
    private static PartitionItem? WhenTheLookFails() => null;

    /// <summary>The gap item in front of the files' next event, if they lack the last one and don't say so themselves.</summary>
    private static Gap? MissingInFiles(Start.Resume from, PartitionItem? item, in CheckpointEnd end) =>
        // The files give no item before the next number. For a read that also uses the hub, the rules have no such exception (invariant 5).
        end.Step is CheckpointStep.AtLaterEvent
        && item is PartitionItem.Events
            ? new Gap(GapReason.FilesPositionMissing, from.LastKnown, end.SoundNext?.Position)
            : null;

    /// <summary>The read goes back to the files, and they mustn't go past the hub's next event without a word.</summary>
    private void RememberNext(Loss loss)
    {
        if (loss.Number is { } number && number > _last?.SequenceNumber)
        {
            _wait.FoundLater(new KnownEvent(number, loss.Next?.EnqueuedTime));
        }
    }

    /// <summary>The read goes back to the files, and the hub's reader closes.</summary>
    /// <param name="files">They have looked for the last event.</param>
    /// <param name="list">All of them.</param>
    /// <param name="item">What they have in hand, or how they have ended.</param>
    private void GoBack(StorageFilesReader files, PartitionListing list, PartitionItem? item)
    {
        CloseHub();
        _files = files;
        _list = list;
        // Where the read has begun is settled, whatever its start was.
        _hasBegun = true;
        _hasGivenLive = false;
        // An end or an error comes again when the files are asked again.
        _inHand = item is PartitionItem.Events or PartitionItem.Gap ? item : null;
        ModeChange = new ModeChange(
            ReadOrigin.Live,
            ReadOrigin.Files,
            ModeChangeReason.LivePositionExpired,
            _last.GetValueOrDefault().SequenceNumber
        );
    }

    /// <summary>These files have no more to give.</summary>
    private void EndFiles(StorageFilesReader files)
    {
        _files = null;
        (_before, _greatestInFiles) = (files.LastBefore, files.GreatestBefore ?? _greatestInFiles);
        if (files.LastFile is { } last)
        {
            (_lastFile, _isLastFileCounted) = (last, false);
            _wait.RanOut();
        }
        else
        {
            // Empty files are nothing new. Otherwise one that has another version in each listing would make the read list without a wait.
            _wait.NothingNew();
        }
    }

    /// <summary>Tells the rules of the wait how much time has gone by.</summary>
    /// <param name="isWaiting">The program was waiting for the next item meanwhile.</param>
    private void PassTime(bool isWaiting)
    {
        long now = _sources.Clock.GetTimestamp();
        _wait.Passed(_sources.Clock.GetElapsedTime(_toldUntil, now), isWaiting);
        _toldUntil = now;
    }

    /// <summary>The files have run out. Does the one thing that is due.</summary>
    /// <returns>The next item. Null if there is none yet.</returns>
    /// <exception cref="CaptureFormatException">A new file can't be read, while a switch to the hub waits.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> WaitAtTheEndAsync()
    {
        PassTime(isWaiting: true);
        switch (_wait.Step)
        {
            case WaitStep.List:
                return await ListAgainAsync().ConfigureAwait(false) ? null : PartitionItem.Failed;
            case WaitStep.Check:
                return await AskHubAsync().ConfigureAwait(false);
            case WaitStep.Ask:
                return await AskHowFarItGoesAsync().ConfigureAwait(false) ? null : PartitionItem.Failed;
            case WaitStep.Switch:
                return await SwitchAsync().ConfigureAwait(false);
            default:
                await Task.Delay(OneWait(_wait.Left), _sources.Clock, _stop).ConfigureAwait(false);
                return null;
        }
    }

    /// <summary>
    /// A check has brought nothing, so the partition is quiet, or Capture has stalled and the hub has lost the events by now. Or the hub disagrees. So it is asked for its newest event: a later one than the last of the
    /// read shows that it is ahead of the files (decision 0192, and decision 0187, point 12). It is asked again, for one answer time, if that can help, or if an answer is older than what is known already.
    /// </summary>
    /// <returns>False if the read can't go on: the program's own retry strategy has failed, or there is not enough memory.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<bool> AskHowFarItGoesAsync()
    {
        long? last = _last?.SequenceNumber;
        // Each answer counts, also one after which the hub is asked again.
        NamedInbox named = new(last, hasReference: true);
        RepeatedQuestion question = new(_sources.HubQuestion, _sources.Clock)
        {
            Reach = last,
            Shown = _shown,
            Hears = range =>
            {
                if (range is not null)
                {
                    named.Hear(range, last);
                }
            },
        };
        RangeReply? reply = await AskForNewestAsync(question).ConfigureAwait(false);
        if (SilentLink.EndOf(reply) is { } end)
        {
            Failure = OfHub(end);
            return false;
        }
        PassTime(isWaiting: true);
        if (!_wait.Disagrees)
        {
            _shown = question.Shown.With(reply?.Answer?.Range);
        }
        _wait.Answered(named.Take(last, keepsLast: false));
        return true;
    }

    /// <summary>
    /// How long to wait at once. A timer takes no more than some weeks, so a longer wait goes on in the next round. It counts whole milliseconds, so less than one
    /// would be no wait at all.
    /// </summary>
    private static TimeSpan OneWait(TimeSpan left) =>
        TimeSpan.FromTicks(Math.Clamp(left.Ticks, TimeSpan.TicksPerMillisecond, TimeSpan.TicksPerDay));

    /// <summary>Lists the files once more, and has those read that are new.</summary>
    /// <returns>False if there is no list. Then the read has failed.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<bool> ListAgainAsync()
    {
        (PartitionListing? now, ListingFailure? failure) = await WholeListing
            .RunAsync(_partition.FileNames(), _sources.ListBounds, _sources.Pages, _stop)
            .ConfigureAwait(false);
        if (now is null || _list is not { } before || _lastFile is not { } last || _last is not { } position)
        {
            // The other three are there for as long as the read is in the files and has given an event.
            Failure = new PartitionFailure { Listing = failure, LastSequenceNumber = LastGiven };
            return false;
        }
        NewInListing found = now.Since(before, last, _stop.ThrowIfCancellationRequested);
        _list = now;
        TooLate += found.TooLate;
        if (found.LastHasChanged && !_isLastFileCounted)
        {
            // Once for that file, however often it changes (decision 0083, point 6).
            _isLastFileCounted = true;
            TooLate++;
        }
        PassTime(isWaiting: true);
        if (found.ToRead.Count == 0)
        {
            _wait.NothingNew();
            return true;
        }
        _files = new StorageFilesReader(
            found.ToRead,
            new Start.Earliest(),
            _sources.FileLimits,
            _sources.Parts,
            _stop,
            new ReadPlace(position, _mergeTime),
            alsoUsesHub: true
        );
        return true;
    }

    /// <summary>Looks in the hub for the last event of the files, and goes live if the hub has it.</summary>
    /// <returns>The next item. Null if the read stays in the files. Then nothing is open at the hub.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<PartitionItem?> AskHubAsync()
    {
#pragma warning disable Ex0100 // It can start behind an event.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        // From now on, the reader's own end closes it.
        _hub = hub;
        PlaceCheck check = (
            await InTimeAsync(hub, static (asked, stop) => asked.CheckAsync(stop)).ConfigureAwait(false)
        ).GetValueOrDefault();
        PassTime(isWaiting: true);
        if (check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed)
        {
            return GoLiveBehindFiles(ModeChangeReason.CaughtUp);
        }
        // A wait in the files can take hours. Nothing stays open for it.
        CloseHub();
        _stop.ThrowIfCancellationRequested();
        return AfterCheck(check, isStalled: false, isAway: hub.LastTrouble is not null);
    }

    /// <summary>
    /// No file has come for the silence time, although the hub was ahead. So the read goes live, also if the hub begins later. It waits until the hub shows what it has, and lists the files meanwhile: if a new one
    /// brings an event first, the read goes on there (decision 0187, points 1 to 5).
    /// </summary>
    /// <returns>The next item. Null if the read is in the hub before its first event.</returns>
    /// <exception cref="CaptureFormatException">A new file can't be read.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<PartitionItem?> SwitchAsync()
    {
#pragma warning disable Ex0100 // It can start behind an event.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        hub.WaitAtSwitch();
        // From now on, the reader's own end closes it.
        _hub = hub;
        PlaceCheck check = default;
        for (int waits = 0; ; waits = hub.Waits)
        {
            if (check.Outcome is PlaceOutcome.NoAnswer && !hub.IsGone)
            {
                check = await CheckUntilNextListAsync(hub).ConfigureAwait(false);
            }
            // If the strategy has thrown at a later event, nobody lists the files again. Without a wait, nobody has to, so the read says what is missing before it ends (decision 0200, point 5).
            bool isLost =
                hub.IsGone
                || check.Outcome is PlaceOutcome.SomethingLater
                || (
                    check is { HasThrown: true, Found: not null, Gap.Reason: GapReason.LivePositionMissing }
                    && hub.Waits == waits
                );
            // Before the program hears of a loss, the files are looked at as they are now, and not as they were before a wait.
            bool isSettled = isLost
                ? _mismatch is not null || hub.Waits == waits
                : check.Outcome is not PlaceOutcome.NoAnswer;
            if (isSettled)
            {
                hub.EndSwitch();
                if (HasPlace(check) || (isLost && _mismatch is null))
                {
                    _isLossOfSwitch = isLost;
                    return GoLiveBehindFiles(ModeChangeReason.FilesStalled);
                }
                PartitionFailure? waiting = WaitingIn(hub);
                CloseHub();
                // What a question has failed with goes before the error for an earlier disagreement, whose item is out (decision 0200, point 2).
                return waiting is null ? AfterCheck(check, isStalled: true) : EndWith(check, waiting);
            }
            if (await ReadNewFilesAsync(check).ConfigureAwait(false) is { } item)
            {
                return item;
            }
        }
    }

    private static bool HasPlace(PlaceCheck check) =>
        check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed;

    /// <summary>Waits for the hub until the files are due to be listed. The check goes on with the next call.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<PlaceCheck> CheckUntilNextListAsync(HubReader hub)
    {
        PlaceCheck? check = await InTimeAsync(
                hub,
                static (asked, stop) => asked.CheckAsync(stop),
                _sources.Wait.BetweenLists
            )
            .ConfigureAwait(false);
        _stop.ThrowIfCancellationRequested();
        return check.GetValueOrDefault();
    }

    /// <summary>Lists the files while a switch waits. If a new one brings something, the switch is given up, and what it had found in the hub is remembered.</summary>
    /// <param name="check">What the hub has shown so far.</param>
    /// <returns>What the file brings, or the end if there is no list. Null if there is nothing new.</returns>
    /// <exception cref="CaptureFormatException">A new file can't be read.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<PartitionItem?> ReadNewFilesAsync(PlaceCheck check)
    {
        if (!await ListAgainAsync().ConfigureAwait(false))
        {
            // The listing's error gives way to what a question to the hub has failed with.
            Failure = _hub is { } asked && WaitingIn(asked) is { } first ? first : Failure;
            return PartitionItem.Failed;
        }
        if (_files is not { } files)
        {
            return null;
        }
        PartitionItem item = await files.ReadAsync().ConfigureAwait(false);
        if (item is PartitionItem.End)
        {
            EndFiles(files);
            return null;
        }
        if (check.Outcome is PlaceOutcome.NoAnswer && _hub is { } hub)
        {
            try
            {
                // An event of the hub can have come while the files were listed. Nobody waits for one any more, but what is there counts.
                check = await InTimeAsync(hub, static (asked, _) =>
                        asked.CheckAsync(new CancellationToken(canceled: true))
                    )
                    .ConfigureAwait(false)
                    ?? default;
            }
            catch (OutOfMemoryException lack)
            {
                PartitionFailure? asked = WaitingIn(hub);
                CloseHub();
                return asked is null ? EndBeside(files, item, lack) : EndBeside(files, item, default, asked);
            }
        }
        if (_hub is { } left)
        {
            PartitionFailure? waiting = WaitingIn(left);
            if (waiting is not null || HasThrown(check))
            {
                // The file could go on without the hub. But nobody would hear any more of what the strategy has thrown (decision 0187, point 2).
                CloseHub();
                return EndBeside(files, item, check, waiting);
            }
        }
        if (check.Later is { } later)
        {
            _wait.BroughtLater(later);
        }
        CloseHub();
        return FromFiles(files, item);
    }

    /// <summary>Whether the program's own strategy has thrown at a check, and not only let no other try go out, which is a valid answer.</summary>
    private static bool HasThrown(in PlaceCheck check) =>
        check.HasThrown || check.Failure?.Tries?.Reason is RequestEndReason.StrategyThrew;

    /// <summary>The read ends at a check of the hub. If that has shown another event under the last one's number, the gap item says so first, unless an earlier one has (decision 0200, points 2 and 5).</summary>
    /// <param name="check">What the hub has shown.</param>
    /// <param name="waiting">What a question has failed with. It ends the read if the check has no failure of its own: that one has been chosen with the question in mind.</param>
    private PartitionItem EndWith(in PlaceCheck check, PartitionFailure? waiting)
    {
        PartitionFailure? failure = check.Failure is { } its ? OfHub(its) : waiting;
        if (_mismatch is null && check.Gap is { Reason: GapReason.PositionMismatch } shown)
        {
            (Gap, _due) = (shown, failure);
            return PartitionItem.Gap;
        }
        Failure = failure;
        return PartitionItem.Failed;
    }

    /// <summary>
    /// The same, and a new file has brought something in that moment. Its events don't come out. But a gap item of its is due, and a number behind them that doesn't rise goes before the failure. So does what the strategy has thrown
    /// over that file, in which the read would have gone on, if the hub's failure is only a lack of memory (decision 0200, points 1, 2 and 5). Beside another history in the hub, what the file shows says nothing.
    /// </summary>
    /// <param name="files">They have given their item.</param>
    /// <param name="item">That item.</param>
    /// <param name="check">What the hub has shown.</param>
    /// <param name="waiting">What a question has failed with.</param>
    /// <exception cref="CaptureFormatException">There is such a number.</exception>
    private PartitionItem EndBeside(
        StorageFilesReader files,
        PartitionItem item,
        in PlaceCheck check,
        PartitionFailure? waiting
    )
    {
        PartitionItem end = EndWith(check, waiting);
        if (end is PartitionItem.Gap)
        {
            return end;
        }
        Exception? first = files.SignBehind(LastGiven);
        if (first is null && Failure?.Hub?.Rank is FailureRank.NoMemory)
        {
            first = files.ThrownByStrategy;
        }
        if (item is PartitionItem.Gap)
        {
            (_due, _dueInFile, Failure) = (first is null ? Failure : null, first, null);
            return FromFiles(files, item);
        }
        if (first is not null)
        {
            Failure = null;
            ExceptionDispatchInfo.Throw(first);
        }
        return end;
    }

    /// <summary>The same if memory ran out at that check, such as for the receiver's token, and no question has failed.</summary>
    /// <param name="files">They have given their item.</param>
    /// <param name="item">That item.</param>
    /// <param name="lack">It comes last.</param>
    /// <exception cref="CaptureFormatException">There is a number that doesn't rise.</exception>
    /// <exception cref="OutOfMemoryException">Nothing goes before that.</exception>
    private PartitionItem EndBeside(StorageFilesReader files, PartitionItem item, OutOfMemoryException lack)
    {
        Exception first = files.SignBehind(LastGiven) ?? files.ThrownByStrategy ?? lack;
        if (item is not PartitionItem.Gap)
        {
            ExceptionDispatchInfo.Throw(first);
        }
        _dueInFile = first;
        return FromFiles(files, item);
    }

    /// <summary>The read goes on in the hub that is open, behind the files' last event.</summary>
    /// <returns>The mode change. Null before the read's first event: then there is none (ITEM-13).</returns>
    private PartitionItem? GoLiveBehindFiles(ModeChangeReason reason)
    {
        _list = null;
        if (_wait.Disagrees)
        {
            // Only what the hub says from now on counts.
            _hub?.ForgetAnswers();
            _remembered.ForgetHub();
        }
        // The hub has the last event, or no check has said otherwise.
        _mismatch = null;
        _wait.WentLive();
        if (!_hasGiven)
        {
            // The read goes on from a checkpoint, and that was the files' last event.
            return null;
        }
        ModeChange = new ModeChange(
            ReadOrigin.Files,
            ReadOrigin.Live,
            reason,
            _last.GetValueOrDefault().SequenceNumber
        );
        return PartitionItem.ModeChange;
    }

    /// <summary>What follows if the read doesn't go live. By choice, there is neither a mode change nor a gap item then (ITEM-18, "A switch by choice").</summary>
    /// <param name="check">What the hub has shown.</param>
    /// <param name="isStalled">The files have stalled, so the read can't do without the hub.</param>
    /// <param name="isAway">No receiver was open at the end of the check.</param>
    private PartitionItem? AfterCheck(PlaceCheck check, bool isStalled, bool isAway = false)
    {
        switch (check.Outcome)
        {
            case PlaceOutcome.Failed when HasThrown(check):
                return EndWith(check, waiting: null);
            case PlaceOutcome.Failed when !isStalled && HasGivenUp(check.Failure):
                _wait.FoundNothing(isAway: true);
                return null;
            case PlaceOutcome.Failed when !isStalled && check.Later is { } unusable:
                // The hub goes on with an event that can't be used. It isn't due yet, and the files can have it.
                _wait.FoundLater(unusable);
                return null;
            case PlaceOutcome.Failed:
                Failure = OfHub(check.Failure);
                return PartitionItem.Failed;
            case PlaceOutcome.AnotherEvent when _mismatch is null:
                // One gap item for as long as the hub disagrees (ITEM-18, "A mismatch").
                _mismatch = check.Failure;
                Gap = check.Gap.GetValueOrDefault();
                _due = isStalled ? OfHub(check.Failure) : null;
                Disagree();
                return PartitionItem.Gap;
            case var _ when isStalled:
                // An earlier check has found the disagreement, and none has found the last event since.
                Failure = OfHub(_mismatch);
                return PartitionItem.Failed;
            case PlaceOutcome.AnotherEvent:
                Disagree();
                return null;
            case PlaceOutcome.SomethingLater when check.Later is { } found:
                _wait.FoundLater(found);
                return null;
            default:
                _wait.FoundNothing(isAway);
                return null;
        }
    }

    /// <summary>Whether the tries are over since the program's strategy lets no other one go out, or since their time is up. Neither is a failure of the strategy, and the read can do without a check by choice (decision 0187, point 11).</summary>
    private static bool HasGivenUp(LiveFailure? failure) =>
        failure?.Tries?.Reason
            is RequestEndReason.Refused
                or RequestEndReason.GivenUp
                or RequestEndReason.WaitTooLong
                or RequestEndReason.TimeIsUp;

    /// <summary>A check has found another event under the number of the last one. Nothing of the hub is remembered then (decision 0062, point 3).</summary>
    private void Disagree()
    {
        _shown = default;
        _wait.FoundAnother();
    }

    /// <summary>
    /// The first item. The files have their first events in hand, and they wait until it is known that the hub holds no older one for this start (ITEM-19).
    /// </summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem> BeginAsync(StorageFilesReader files)
    {
        EventPosition own = PositionOf(files.Events[0]);
        _greatestInFiles = files.GreatestBefore;
        long? wanted = (_start as Start.AtNumber)?.Number;
        bool isAtTime = _start is Start.AtTime;
        if (own.SequenceNumber == wanted || (isAtTime && files.LastBefore?.Number == own.SequenceNumber - 1))
        {
            // Nothing can lie in front of it that belongs to the read, so nothing can be missing there.
            return BeginInFiles(files, missing: null);
        }
#pragma warning disable Ex0100 // It can start there.
        HubReader hub = OpenHub();
#pragma warning restore Ex0100
        // From now on, the reader's own end closes it.
        _hub = hub;
        hub.Join(files.LastBefore, own);
        if (wanted is not null || isAtTime)
        {
            // The last one in hand. An answer that reaches only the first one doesn't show that the hub has had them all.
            EventHubsEvent last = files.Events[^1];
            EventFields compared = new(last.SequenceNumber, last.EnqueuedTime, last.Offset);
            if (await CompareAsync(hub, own.SequenceNumber, compared).ConfigureAwait(false) is { } end)
            {
                return end;
            }
        }
        // If the answer is a little old, this number is too low, and never too high.
        long? oldest = hub.Oldest;
        Gap start = new(GapReason.StartUnavailable, LastKnown: null, own, wanted);
        if (isAtTime && oldest >= own.SequenceNumber)
        {
            // The hub holds nothing in front of the files' first event any more.
            return BeginInFiles(
                files,
                hub.MissingFrom(own.SequenceNumber) is { } place ? start with { Requested = place } : null
            );
        }
        // If no answer has named an event in front of the files' first one, they alone say whether something can be missing there.
        Gap? missingAtFirst = _isMissingInFiles || hub.HasNamedOneBefore(own.SequenceNumber) ? start : null;
        if (oldest > own.SequenceNumber)
        {
            return BeginInFiles(files, missingAtFirst);
        }
        PartitionItem? came = await FirstOfHubAsync(hub).ConfigureAwait(false);
        if (came is null && hub.HasFirst)
        {
            // An event is there, so the hub isn't silent. It is still asked what it has removed, and that has its own limit.
            came = await hub.ReadAsync(_stop).ConfigureAwait(false);
        }
        if (came is not { } item)
        {
            if (oldest == own.SequenceNumber)
            {
                // It has nothing in front of that event, whether it has removed all by now or can't be reached. One that has removed all goes on naming its last event.
                return BeginInFiles(files, missingAtFirst);
            }
            Failure = hub.LastTrouble is { } trouble ? OfHub(trouble) : new PartitionFailure { IsHubSilent = true };
            return PartitionItem.Failed;
        }
        return Choose(files, hub, item, start, missingAtFirst);
    }

    /// <summary>
    /// Files and hub each have something in hand. The event with the lower number comes first, and the files' one if both have the same. If the two show two histories, neither comes, and the read ends
    /// (decisions 0062 and 0162).
    /// </summary>
    /// <param name="files">They have their first events in hand.</param>
    /// <param name="hub">It has given its first item.</param>
    /// <param name="item">That item.</param>
    /// <param name="start">The gap item that says that events can be missing in front of the files' first one.</param>
    /// <param name="missingAtFirst">The same one, if the files or an answer of the hub say so before its first item. Otherwise null.</param>
    private PartitionItem Choose(
        StorageFilesReader files,
        HubReader hub,
        PartitionItem item,
        Gap start,
        Gap? missingAtFirst
    )
    {
        EventPosition own = PositionOf(files.Events[0]);
        bool hasRemovedStart = item is PartitionItem.Gap && hub.Gap.Reason is GapReason.StartUnavailable;
        // If the hub had something in front of that event and has removed it since, that counts whatever the files hold.
        Gap? missing =
            hub.Oldest == own.SequenceNumber ? missingAtFirst
            : hasRemovedStart ? start with { Requested = hub.Gap.Requested }
            : null;
        if (hub.HasThrown || hub.HasEndedAtFirst)
        {
            return EndAtStart(files, hub, item, missing);
        }
        if (FaultOfFirst(hub) is { SequenceNumber: { } number } fault && IsNotBefore(own, number, fault))
        {
            if (number > own.SequenceNumber)
            {
                _remembered.Saw(new KnownEvent(number, fault.EnqueuedTime));
            }
            return BeginInFiles(files, missing);
        }
        EventPosition? found = item switch
        {
            PartitionItem.Events => PositionOf(hub.Events[0]),
            PartitionItem.Gap => hasRemovedStart ? hub.Gap.NextFound : hub.Gap.UnreadableEvent,
            _ => WithoutOffset(hub, own.SequenceNumber),
        };
        if (found is not { } first)
        {
            _files = null;
            _list = null;
            // It is the hub's error, or a gap item with that error behind it.
            return FromHub(hub, item);
        }
        if (first.SequenceNumber < own.SequenceNumber)
        {
            // Without all its fields, the hub's event isn't compared under another number (decision 0162, point 4).
            if (FaultOfFirst(hub) is null && WayBack.IsOfAnotherHistory(first, own))
            {
                // Live from there on, the files would be passed over without a sign.
                return EndAtBeginnings(Differ(files.Events[0], first, hub), lastKnown: null, missing: null);
            }
            _files = null;
            _list = null;
            _remembered.InFiles(new KnownEvent(own));
            return FromHub(hub, item);
        }
        if (first.SequenceNumber > own.SequenceNumber)
        {
            _remembered.Saw(new KnownEvent(first));
        }
        else if (!IsSame(first, own))
        {
            // Neither of the two is chosen (ITEM-18, "No reference to tell").
            return EndAtBeginnings(Differ(files.Events[0], first, hub), lastKnown: null, missing);
        }
        return BeginInFiles(files, missing);
    }

    /// <summary>
    /// The program's strategy has thrown as it heard of the hub's answer to the opening or of its first event, or a question has failed by then. Nobody asks any further. What the two sources have shown by then comes first: what is known to be missing in front of the files' first event, if the hub has
    /// none in front of that, and then that they have two histories (decision 0200).
    /// </summary>
    /// <param name="files">They have their first events in hand.</param>
    /// <param name="hub">It knows what ends the read.</param>
    /// <param name="item">What it has given first.</param>
    /// <param name="missing">The gap item in front of the files' first event. Null if nothing is known to be missing there.</param>
    private PartitionItem EndAtStart(StorageFilesReader files, HubReader hub, PartitionItem item, Gap? missing)
    {
        EventPosition own = PositionOf(files.Events[0]);
        // Under the same number, the time is enough (decision 0182).
        EventPosition? shown = hub.FirstEvent?.Position
            ?? (
                hub.FirstFault is { SequenceNumber: { } number, EnqueuedTime: { } time } && number == own.SequenceNumber
                    ? new EventPosition(number, time)
                    : null
            );
        if (shown is { } first && hub.KnownEnd is { } why)
        {
            bool isBehind = first.SequenceNumber < own.SequenceNumber;
            if (Differ(own, first))
            {
                // Only the strategy's failure and a lack of memory take the place of the error for two histories.
                return EndAtBeginnings(
                    why.Rank is FailureRank.Other ? Differ(files.Events[0], first, hub) : OfHub(why),
                    lastKnown: null,
                    isBehind ? null : missing
                );
            }
        }
        // For this, the number of the hub's event is enough.
        long? next = hub.FirstEvent?.Position.SequenceNumber ?? hub.FirstFault?.SequenceNumber;
        if (missing is { } gap && next >= own.SequenceNumber && hub.KnownEnd is { } end)
        {
            CloseHub();
            _due = OfHub(end);
            Gap = gap;
            return PartitionItem.Gap;
        }
        _files = null;
        _list = null;
        return FromHub(hub, item);
    }

    /// <summary>Files and hub begin with two events of two histories. The read ends behind the gap item for that.</summary>
    /// <param name="two">The error.</param>
    /// <param name="lastKnown">The event behind which the read was to begin. Null if there is none.</param>
    /// <param name="missing">Comes out first of all, if events can be missing in front of the files' first one.</param>
    private PartitionItem EndAtBeginnings(PartitionFailure two, EventPosition? lastKnown, Gap? missing)
    {
        CloseHub();
        Gap mismatch = new(GapReason.PositionMismatch, lastKnown, NextFound: null);
        _due = two;
        _nextGap = missing is null ? null : mismatch;
        // Which event comes next, nobody can say.
        Gap = missing is { } said ? said with { NextFound = null } : mismatch;
        return PartitionItem.Gap;
    }

    /// <summary>
    /// What is wrong with the hub's first event of the read, if that is what the hub's reader has to say: at once, or behind a gap item for the start. Null if nothing is, and if something else has failed once
    /// that event was there, such as the question about what was removed in front of it. Then events can be missing, and that failure ends the read.
    /// </summary>
    private LiveError? FaultOfFirst(HubReader hub) =>
        _start is Start.Earliest ? hub.Failure?.Error
        : hub.Failure is null || hub.Failure.Error == hub.FirstFault ? hub.FirstFault
        : null;

    /// <summary>
    /// The hub's first event, if it has this number and a time, and its offset can't be used. That is enough to hold it against the files' event under the same number (decision 0182). Null if there is none like
    /// that.
    /// </summary>
    private EventPosition? WithoutOffset(HubReader hub, long number) =>
        FaultOfFirst(hub) is { SequenceNumber: { } its, EnqueuedTime: { } time } && its == number
            ? new EventPosition(its, time)
            : null;

    /// <summary>
    /// Whether the files' first event begins the read, although the hub's first one can't be used. Its number says so: it is the same or a higher one (ITEM-19). Under the same number, the two are held
    /// against each other as far as their times allow. If those differ, the two are of two histories.
    /// </summary>
    private static bool IsNotBefore(EventPosition own, long number, LiveError fault) =>
        number > own.SequenceNumber
        || (
            number == own.SequenceNumber
            && (fault.EnqueuedTime is not { } time || IsSame(own, new EventPosition(number, time)))
        );

    /// <summary>The read begins with the files' first event.</summary>
    /// <param name="files">They have it in hand.</param>
    /// <param name="missing">Comes out in front of it, if events can be missing there (decision 0164).</param>
    private PartitionItem BeginInFiles(StorageFilesReader files, Gap? missing)
    {
        CloseHub();
        _hasBegun = true;
        if (missing is { } gap)
        {
            _inHand = PartitionItem.Events;
            Gap = gap;
            return PartitionItem.Gap;
        }
        return FromFiles(files, PartitionItem.Events);
    }

    /// <summary>Asks the hub how far the partition goes, and holds that against an event of the files (decision 0164).</summary>
    /// <param name="hub">Its start needs the question.</param>
    /// <param name="first">The number of the files' first event for the start. If there is none, that of their last one.</param>
    /// <param name="own">The last event of those that the files have in hand from there on.</param>
    /// <returns>The gap item before the end of the read. Null if the two fit together, and if the question has failed or was given up.</returns>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> CompareAsync(HubReader hub, long first, EventFields own)
    {
        // If the question fails or the program cancels, the next call of the hub's reader says so.
        await hub.AskAsync(first, own.Number, _stop).ConfigureAwait(false);
        Reference? newest = (hub.ShortAnswer is { } answer ? answer.Range : hub.Range) is { } range
            ? new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset)
            : null;
        bool isAnother =
            newest?.Position.SequenceNumber == own.Number
            && own.Position is { } position
            && !IsSame(newest.Position, position);
        if (hub.ShortAnswer is null && !isAnother)
        {
            return null;
        }
        Gap = new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null);
        _due = new PartitionFailure { Behind = new HubIsBehind(own, newest) };
        return PartitionItem.Gap;
    }

    /// <summary>The two events with which files and hub begin. If the offset of the hub's one can't be used, its reader doesn't have it as its first event.</summary>
    private static PartitionFailure Differ(EventHubsEvent own, EventPosition first, HubReader hub) =>
        new()
        {
            Beginnings = new BeginningsDiffer(
                new Reference(PositionOf(own), own.Offset),
                first,
                hub.FirstEvent?.Offset
            ),
        };

    /// <summary>What the hub gives first. Null if nothing has come in the time for that.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private Task<PartitionItem?> FirstOfHubAsync(HubReader hub) =>
        InTimeAsync(hub, static (asked, stop) => asked.ReadAsync(stop));

    /// <summary>Asks the hub's reader something for as long as the answer time. Null if that is over first.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<T?> InTimeAsync<T>(
        HubReader hub,
        Func<HubReader, CancellationToken, ValueTask<T>> asks,
        TimeSpan? most = null
    )
        where T : struct
    {
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime time = new(most ?? _sources.AnswerTime, _sources.Clock, _stop);
#pragma warning restore CA2000, IDISP001
        bool hasLeft = false;
        try
        {
            return await asks(hub, time.Token).ConfigureAwait(false);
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
    internal static bool IsSame(EventPosition one, EventPosition other) =>
        one.SequenceNumber == other.SequenceNumber
        && one.EnqueuedTime.ToUnixTimeMilliseconds() == other.EnqueuedTime.ToUnixTimeMilliseconds();

    /// <summary>
    /// An origin's next item. If the read would go past a remembered event, the gap item for that comes first (ITEM-18), also in the middle of a file or of a delivery. Then the events in front of it come out, and the
    /// others wait.
    /// </summary>
    /// <param name="item">Events, or a gap item.</param>
    /// <param name="events">Its events, if it has any.</param>
    /// <param name="gap">What it says, if it is a gap item.</param>
    /// <param name="origin">Where it comes from.</param>
    private PartitionItem Take(PartitionItem item, List<EventHubsEvent> events, Gap gap, ReadOrigin origin)
    {
        bool isEvents = item is PartitionItem.Events;
        if ((isEvents ? PositionOf(events[0]) : gap.UnreadableEvent) is not { } first)
        {
            Gap = gap;
            return item;
        }
        if (_heard is null)
        {
            BeginWith(first);
        }
        int due =
            isEvents ? _remembered.FirstDue(events)
            : _remembered.IsDueBefore(first) ? 0
            : -1;
        if (due < 0)
        {
            return Give(item, events, gap, origin);
        }
        if (due > 0)
        {
            _rest = new Rest(item, events.GetRange(due, events.Count - due), gap, origin);
            return Give(item, events.GetRange(0, due), gap, origin);
        }
        _rest = new Rest(item, events, gap, origin);
        Gap = new Gap(GapReason.KnownEventMissing, _last ?? _behind, first);
        return PartitionItem.Gap;
    }

    /// <summary>
    /// The read has no last event, and begins with this one. At a start at a time, each source can have an event from before that time with a greater number. The read has to come to it then, so it is remembered. Each
    /// of the two is judged by itself, so that one of another history doesn't hide the other source's (decision 0193, point 5).
    /// </summary>
    private void BeginWith(EventPosition first)
    {
        _remembered.Begin(first.SequenceNumber);
        if (_greatestInHub is { } inHub && IsStillToCome(inHub, first))
        {
            _remembered.Saw(new KnownEvent(inHub));
        }
        if (_greatestInFiles is { } inFiles && IsStillToCome(inFiles, first))
        {
            _remembered.InFiles(new KnownEvent(inFiles));
        }
    }

    /// <summary>Whether a pre-start event has a higher sequence number than the read's first event and an enqueued time at most ten seconds earlier.</summary>
    private static bool IsStillToCome(EventPosition before, EventPosition first) =>
        before.SequenceNumber > first.SequenceNumber && !WayBack.IsOlder(before, first);

    /// <summary>This comes out.</summary>
    private PartitionItem Give(PartitionItem item, List<EventHubsEvent> events, Gap gap, ReadOrigin origin)
    {
        _hasGivenLive |= origin is ReadOrigin.Live;
        if (item is not PartitionItem.Events)
        {
            Gap = gap;
            return item;
        }
        _hasGiven = true;
        (Events, Origin) = (events, origin);
        EventHubsEvent last = events[^1];
        _last = PositionOf(last);
        // The origin's own offset: if the read goes on in the files and comes back before they have given an event, it is the measure.
        (_offset, _mergeTime) = (last.Offset, last.MergeTime);
        if (origin is ReadOrigin.Files)
        {
            _wait.Given(last.SequenceNumber);
        }
        return item;
    }

    private PartitionItem FromFiles(StorageFilesReader files, PartitionItem item)
    {
        if (item is not (PartitionItem.Events or PartitionItem.Gap))
        {
            Failure = new PartitionFailure { Files = files.Failure, LastSequenceNumber = LastGiven };
            return item;
        }
        Gap gap = files.Gap;
        // If the files lack the last event, their item says that, whatever else it covers (ITEM-18).
        bool coversKnown = gap.Reason is GapReason.FilesContinuityUnproven && _remembered.IsCoveredBy(gap);
        return Take(
            item,
            files.Events,
            coversKnown ? gap with { Reason = GapReason.KnownEventMissing } : gap,
            ReadOrigin.Files
        );
    }

    private PartitionItem FromHub(HubReader hub, PartitionItem item)
    {
        if (item is not (PartitionItem.Events or PartitionItem.Gap))
        {
            // A live read has no end of its own. If it ever said so, that would be a failure too, and never the partition's end.
            Failure = OfHub(hub.Failure);
            return PartitionItem.Failed;
        }
        _greatestInHub = hub.GreatestBefore ?? _greatestInHub;
        return Take(item, hub.Events, hub.Gap, ReadOrigin.Live);
    }

    private PartitionFailure OfHub(LiveFailure? failure) => new() { Hub = failure, LastSequenceNumber = LastGiven };

    /// <summary>
    /// The live read, from behind the last event of the files. If none has come out, from where the read starts: that is no switch (ITEM-13).
    /// </summary>
    /// <exception cref="NotSupportedException">Never: it can start at each of these places.</exception>
    private HubReader OpenHub()
    {
        HubReader hub = new(
            new HubAccess(
                _sources.Hub,
                _sources.HubStrategy,
                _sources.HubTimeout,
                _sources.HubMemory,
                _sources.Clock,
                _sources.HubQuestion
            ),
            _partition.LiveRequest(_sources.Waiting),
            _last is { } last
                ? new Start.Resume(new Reference(last, _offset), IsDue: false, _mergeTime, PastUnreadable: false)
                : _start,
            _sources.MostMapEntries,
            _sources.AnswerTime
        )
        {
            Remembered = _remembered,
            Above = _firstCheckpoint,
        };
        hub.Remember(_shown);
        return hub;
    }

    /// <summary>
    /// The read goes on in the files. What the hub has said still counts once it goes live (decision 0163). Only if the read leaves the hub at a jump, the oldest number of the answer about that one isn't in it.
    /// </summary>
    private void CloseHub()
    {
        if (_hub is not { } hub)
        {
            return;
        }
        hub.Close();
        _greatestInHub = hub.GreatestBefore ?? _greatestInHub;
        if (_wait.Disagrees)
        {
            // As long as the hub disagrees, its numbers say nothing of the order (decision 0062, point 3).
            _remembered.ForgetHub();
        }
        else
        {
            _shown = hub.Named;
            hub.HandOverNames(_heard);
        }
        _remembered.GoOnInFiles();
        _hub = null;
    }
}
