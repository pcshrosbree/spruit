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
    private ShownNumbers _named;

    /// <summary>
    /// What it has named as its newest events, and no receiver has brought. A read that goes on in the files must not go past them without a sign (decision 0187, point 6). In the hub they aren't looked at: its own
    /// reader has heard the same, and says so by its own item.
    /// </summary>
    private KnownEvents _ahead;

    /// <summary>The number of the last event that the program has had, or has heard of in a gap item. At the beginning, that of the event from which the read goes on. Null if there is none.</summary>
    private long? _heard;

    /// <summary>The whole last listing. Null once the read is live or over.</summary>
    private PartitionListing? _list;

    /// <summary>The last file that has given an event. Null if there is none.</summary>
    private FileMark? _lastFile;

    /// <summary>That file has been counted as one that came too late.</summary>
    private bool _isLastFileCounted;

    /// <summary>Says what is due at the end of the files. It remembers the events that a check and the search for an offset have found in the hub.</summary>
    private readonly WaitSteps _wait;

    /// <summary>Up to this moment it knows how much time has gone by. On the clock's own count.</summary>
    private long _toldUntil;

    /// <summary>The hub has had another event under the number of the last one. It names the two as they were when that was found (decision 0062, point 10).</summary>
    private LiveFailure? _mismatch;

    /// <summary>Set once it is known in which origin the read begins.</summary>
    private bool _hasBegun;

    /// <summary>
    /// The first event of the origin in which the read did not begin, until the read has come to it. The reader knows of it, so it can't be passed over without a word
    /// (invariant 7).
    /// </summary>
    private EventPosition? _seen;

    /// <summary>
    /// The same for an event of the hub that has no time that can be used. Only its number can be compared. If the read goes past it without a word, its error ends the read.
    /// </summary>
    private WithoutTime? _seenWithoutTime;

    /// <summary>The same for one of the files. The two origins can each have one.</summary>
    private WithoutTime? _inFilesWithoutTime;

    /// <summary>An event that has no time that can be used.</summary>
    /// <param name="Number">Its number.</param>
    /// <param name="InHub">Its error, if it is one of the hub.</param>
    /// <param name="InFiles">Its error, if it is one of the files.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct WithoutTime(long Number, LiveFailure? InHub, CaptureFormatException? InFiles);

    /// <summary>The files' error that ends the read, if it has gone past their event.</summary>
    private CaptureFormatException? _errorOfFiles;

    /// <summary>
    /// A gap item for events that the hub no longer has is out (<see cref="GapReason.LivePositionMissing"/>), and since then no event has come or been reported as unreadable. The item
    /// covers all numbers between its last event's and the next one's, also if it couldn't name that one (ITEM-18, "What a gap item covers").
    /// </summary>
    private bool _isGapOpen;

    /// <summary>That item names its next event. Then it says nothing of an event that the files hold.</summary>
    private bool _isNextNamed;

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

    /// <summary>An event has come out. A switch before that is no mode change (ITEM-13).</summary>
    private bool _hasGiven;

    /// <summary>
    /// The hub has given an event since the read went live. Before that, a lost place is no reason to look into the files: the read has just come from them, and could go round in a circle.
    /// </summary>
    private bool _hasGivenLive;

    /// <summary>The time of the last look into the files. If the read went on there, their reader still has its token.</summary>
    private LookTime? _lookTime;

    /// <summary>One more gap item, and the end that comes behind the gap items.</summary>
    private Gap? _nextGap;
    private PartitionFailure? _due;

    /// <summary>The last event that the program has had, in this read or before its checkpoint. Null if there is none, or if the files don't hold the checkpoint's.</summary>
    private EventPosition? _last;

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
        _looksInHub = start is Start.AtOffset or Start.AfterOffset;
        _stop = stop;
        _files = files is null
            ? null
            : new StorageFilesReader(files, start, sources.FileLimits, sources.Parts, stop, alsoUsesHub: true);
        _list = files;
        _wait = new WaitSteps(sources.Wait);
        _toldUntil = sources.Clock.GetTimestamp();
        _heard = (start as Start.Resume)?.Event.Position.SequenceNumber;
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
    /// Goes on to the next item. It waits for as long as nothing comes, in the files and at the hub. After an exception or <see cref="PartitionItem.Failed"/> the read is over, and each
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
            NoteHeard(item);
            // If something else has ended the read by then, that goes first.
            if (_errorOfFiles is { } inFiles && Failure is null)
            {
                ExceptionDispatchInfo.Throw(inFiles);
            }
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
        _list = null;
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
        _heard = last?.SequenceNumber ?? _heard;
        bool covers =
            item is PartitionItem.Gap
            && (
                // The files' item for a jump has this reason if it goes past such an event, and it covers the whole jump.
                Gap.Reason is GapReason.KnownEventMissing
                || Covers(Gap, _ahead.Lowest?.SequenceNumber)
                || Covers(Gap, _wait.Brought.Lowest?.SequenceNumber)
            );
        long? upTo = covers ? Gap.NextFound?.SequenceNumber - 1 : _heard;
        _wait.Heard(upTo);
        SetAhead(_ahead.After(upTo));
    }

    /// <summary>The wait for the next file has to know whether the hub was ahead.</summary>
    private void SetAhead(KnownEvents ahead)
    {
        _ahead = ahead;
        _wait.IsNamedAhead = ahead.Lowest is not null;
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
        if (_nextGap is { } next)
        {
            _nextGap = null;
            Gap = next;
            return PartitionItem.Gap;
        }
        if (_due is { } due)
        {
            Failure = due;
            return PartitionItem.Failed;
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

    /// <summary>The next item of a live read. If the hub has lost its last event, that can be one of the files.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem> ReadHubAsync(HubReader hub)
    {
        hub.KnownAhead = NextKnown;
        PartitionItem item = await hub.ReadAsync(_stop).ConfigureAwait(false);
        if (LossIn(hub, item) is { } loss && await LookInTimeAsync(hub, loss).ConfigureAwait(false) is { } back)
        {
            return back;
        }
        if (item is PartitionItem.Gap && hub.Gap.Reason is GapReason.LivePositionMissing && GoesPastKnown(hub))
        {
            // That ends the read, and no item may come before it (ITEM-18). The event behind the gap item is in hand.
            item = await hub.ReadAsync(_stop).ConfigureAwait(false);
        }
        return FromHub(hub, item);
    }

    /// <summary>
    /// What a question in a silence has failed with, if the program hasn't heard of that yet. It goes before every other error, and before the read leaves the hub (decision 0183). Null if nothing waits.
    /// </summary>
    private PartitionFailure? WaitingIn(HubReader hub) =>
        hub.WaitingFailure is { } earlier ? OfHub(earlier with { LastSequenceNumber = LastGiven }) : null;

    /// <summary>The next event that this reader knows of, and that the program has not had.</summary>
    private EventPosition? NextKnown =>
        Lower(_seen, Lower(_wait.Brought.Lowest, Lower(_wait.Remembered, _wait.Searched)));

    /// <summary>
    /// Whether the hub, which has lost the last event of a live read, has gone past one that this reader knows of, and doesn't have that one either. A gap item at a switch is another matter: it comes out.
    /// </summary>
    private bool GoesPastKnown(HubReader hub) =>
        NextKnown is { } known
        && known.SequenceNumber <= hub.NumberBehindLoss
        && !(hub.Gap.NextFound is { } next && IsSame(known, next));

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
                _wait.Met(other.Position);
            }
            else if (check.Outcome is PlaceOutcome.AnotherEvent && AfterCheck(check, isStalled: false) is { } gap)
            {
                _inHand = item;
                Gap = Gap with
                {
                    NextFound =
                        item is PartitionItem.Events ? PositionOf(files.Events[0])
                        : item is PartitionItem.Gap ? files.Gap.NextFound
                        : null,
                };
                return gap;
            }
        }
        return FromFiles(files, item);
    }

    /// <summary>
    /// The hub has shown an event that can't be used, and it isn't the one of the start. If it comes behind that, the read must not go past it without a sign. Without a time, its number has to do.
    /// </summary>
    /// <param name="own">The event of the start, in the files.</param>
    private void RememberUnusable(EventPosition own)
    {
        if (_atOffset.Unusable is not { SequenceNumber: { } number } fault || number <= own.SequenceNumber)
        {
            return;
        }
        if (fault.EnqueuedTime is { } time)
        {
            _wait.Met(new EventPosition(number, time));
        }
        else
        {
            _seenWithoutTime = new WithoutTime(number, LiveFailure.Of(fault), InFiles: null);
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
        catch (CaptureFormatException) when (files.CheckpointEnd is { Step: CheckpointStep.Failed, IsForTheHub: true })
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
        switch (check.Outcome)
        {
            case PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed:
                if (end.Next is { Position: null } next && _list is { } list)
                {
                    _inFilesWithoutTime = new WithoutTime(next.Number, InHub: null, files.ErrorOfNext(list));
                }
                return GoLive(isOld ? null : end.Next?.Position);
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
        Reference? later = check.Found;
        if (!end.IsPastUnreadable || end.Step is not CheckpointStep.Failed)
        {
            return ChooseNext(files, item, start, end, later);
        }
        if (end.Next is null && later is null && !start.IsDue)
        {
            // Without a later event anywhere, the hub's newest one can show that nothing is missing in that file (ITEM-19, "A blob that cannot be read, at a start").
            Reference? newest = await FindNewestAsync().ConfigureAwait(false);
            if (newest is not null && IsSame(newest.Position, start.Event.Position))
            {
                hub.Confirm();
                _ = GoLive(seen: null);
                if (string.Equals(newest.Offset, start.Event.Offset, StringComparison.Ordinal))
                {
                    return null;
                }
                Gap = new Gap(GapReason.PositionUnproven, start.LastKnown, NextFound: null);
                return PartitionItem.Gap;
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
    /// <param name="later">The hub's first event behind the checkpoint. Null if it has given none in the time for that.</param>
    private PartitionItem? ChooseNext(
        StorageFilesReader files,
        PartitionItem item,
        Start.Resume start,
        in CheckpointEnd end,
        Reference? later
    )
    {
        if (end.Next is not { } next)
        {
            // The hub's reader gives the gap item. If nothing has come, it waits, and asks the hub after a silence.
            return GoLive(seen: null);
        }
        if (later is { Position: var inHub } && next.Position is { } inFiles)
        {
            if (
                end.SoundNext is { } sound
                && (
                    inHub.SequenceNumber == inFiles.SequenceNumber
                        ? !IsSame(inHub, inFiles)
                        : inHub.SequenceNumber < inFiles.SequenceNumber && IsOlder(inFiles, inHub)
                )
            )
            {
                return EndAt(start, new HistoriesDiffer(sound, ReadOrigin.Files, later, ReadOrigin.Live));
            }
            if (inHub.SequenceNumber < inFiles.SequenceNumber)
            {
                return GoLive(inFiles);
            }
            if (inHub.SequenceNumber > inFiles.SequenceNumber)
            {
                // The hub was asked for the checkpoint's event and doesn't have it, as at a check that fails.
                _wait.FoundLater(inHub);
            }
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

    /// <summary>The read goes on in the hub that is open, before its first event.</summary>
    /// <param name="seen">The files' next event. Null if there is none that has to come.</param>
    private PartitionItem? GoLive(EventPosition? seen)
    {
        _files = null;
        _list = null;
        _seen = seen;
        return null;
    }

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

    /// <summary>Asks the hub for its newest event. The question begins only now, behind the listing, so an older answer can't count.</summary>
    /// <returns>Null if there is none, or if no answer has come in the time for that.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<Reference?> FindNewestAsync()
    {
        RangeReply? reply = await AskForNewestAsync().ConfigureAwait(false);
        return reply?.Answer?.Range is { } range
            ? new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset)
            : null;
    }

    /// <summary>Asks the hub how far its partition goes.</summary>
    /// <returns>What came of it.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<RangeReply?> AskForNewestAsync()
    {
        ReceiverRequest request = _partition.LiveRequest(_sources.Waiting);
        LastingQuestion question = new(
            _sources.HubQuestion,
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
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Loss(long? Number, EventPosition? Next);

    /// <summary>
    /// Whether this item says that the hub no longer has the read's last event: a gap item, or the end since the hub refuses the place. If a gap item without a next event is out, the program has
    /// heard of all that is missing up to the next one, and nobody looks again.
    /// </summary>
    private Loss? LossIn(HubReader hub, PartitionItem item)
    {
        if (!_hasGivenLive || _isGapOpen)
        {
            return null;
        }
        return item switch
        {
            PartitionItem.Gap when hub.Gap is { Reason: GapReason.LivePositionMissing, NextFound: var next } =>
                new Loss(next?.SequenceNumber ?? hub.NumberBehindLoss, next),
            // If the strategy has thrown at that, there are tries, and that is the end.
            PartitionItem.Failed when hub.Failure is { PlaceLost.Found: null, Tries: null } => new Loss(null, null),
            _ => null,
        };
    }

    /// <summary>Looks into the files for as long as that makes progress.</summary>
    /// <param name="hub">It has given its item for the lost place, and that one hasn't come out.</param>
    /// <param name="loss">What that one says.</param>
    /// <returns>The next item. Null if the read stays live, also since the time was up. Then the hub's item is the next one.</returns>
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
    /// The hub no longer has the last event. Looks for it in the files, and goes back to them if they hold it, or if their next event is the earlier one (ITEM-18, "A lost place"). The
    /// hub's reader stays open meanwhile, with its next event in hand.
    /// </summary>
    /// <param name="hub">It has given its item for the lost place, and that one hasn't come out.</param>
    /// <param name="loss">What that one says.</param>
    /// <param name="time">The look's own.</param>
    /// <returns>The next item. Null if the read stays live. Then the hub's item is the next one.</returns>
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
            RememberNextOfFiles(error.SequenceNumber, error, loss);
            files.Close();
            return WhenTheLookFails();
        }
        EventPosition? behind =
            item is PartitionItem.Events ? PositionOf(files.Events[0])
            : item is PartitionItem.Gap ? files.Gap.NextFound
            : null;
        WayBackStep step = WayBack.Choose(last, loss.Number, loss.Next, end, behind);
        // If the read stays live, the hub's reader says so itself, behind the events that are still good.
        PartitionFailure? waiting = WaitingIn(hub);
        switch (step)
        {
            case WayBackStep.ToFiles when waiting is not null:
                files.Close();
                Failure = waiting;
                return PartitionItem.Failed;
            case WayBackStep.ToFiles:
                await RememberNextAsync(hub, loss).ConfigureAwait(false);
                GoBack(files, list, item);
                _nextGap = unproven ?? MissingInFiles(from, item, end);
                return PartitionItem.ModeChange;
            case WayBackStep.AnotherEvent:
                CloseHub();
                (_files, _hasBegun) = (files, true);
                // Their gap item for the mismatch. Their error comes behind it, or what waits.
                _due = waiting;
                return FromFiles(files, item.GetValueOrDefault());
            case WayBackStep.HistoriesDiffer when end.SoundNext is { } sound && hub.NextInHand is { } live:
                // Without its offset, the hub's event would be no mismatch. It ends the read by itself then.
                files.Close();
                item = EndAt(from, new HistoriesDiffer(sound, ReadOrigin.Files, live, ReadOrigin.Live));
                _due = waiting ?? _due;
                return item;
            case WayBackStep.StayLiveAndRemember:
                _seen = Lower(_seen, behind ?? end.Next?.Position);
                break;
            default:
                if (end.Next is { Position: null, Number: var number })
                {
                    RememberNextOfFiles(number, files.ErrorOfNext(list), loss);
                }
                break;
        }
        files.Close();
        return null;
    }

    /// <summary>
    /// The read stays live, and the files' next event can't be used. So it is remembered by its number, with the files' error for it. One in front of the hub's next event doesn't count: the hub's gap item tells of
    /// all there.
    /// </summary>
    /// <param name="number">Its number. Null if the files are damaged there, and show no event.</param>
    /// <param name="error">The files' error for it.</param>
    /// <param name="loss">What the hub gives. If that is no event yet, the next one settles it.</param>
    private void RememberNextOfFiles(long? number, CaptureFormatException? error, Loss loss)
    {
        if (number is not { } its || its <= loss.Number)
        {
            return;
        }
        if (_inFilesWithoutTime is not { } known || its < known.Number)
        {
            _inFilesWithoutTime = new WithoutTime(its, InHub: null, error);
        }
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

    /// <summary>
    /// The read goes back to the files, and they mustn't go past the hub's next event without a word.
    /// </summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask RememberNextAsync(HubReader hub, Loss loss)
    {
        if (loss is { Number: { } number, Next: null })
        {
            // Its error has been settled since it came, so nothing waits here, and nothing that has failed since can take its place.
            _ = await hub.ReadAsync(_stop).ConfigureAwait(false);
            if (hub.Failure?.Error is { } error && !(_seenWithoutTime?.Number < number))
            {
                _seenWithoutTime = new WithoutTime(number, LiveFailure.Of(error), InFiles: null);
            }
        }
        else if (loss.Next is { } later && later.SequenceNumber > _last?.SequenceNumber)
        {
            _wait.FoundLater(later);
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
        _before = files.LastBefore;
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

    /// <summary>The hub disagrees, and a check has shown nothing later. So the hub is asked for its newest event: only a later number shows that it is ahead of the files (decision 0187, point 12).</summary>
    /// <returns>False if the read can't go on: the program's own retry strategy has failed, or there is not enough memory.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<bool> AskHowFarItGoesAsync()
    {
        RangeReply? reply = await AskForNewestAsync().ConfigureAwait(false);
        if (SilentLink.EndOf(reply) is { } end)
        {
            Failure = OfHub(end);
            return false;
        }
        PassTime(isWaiting: true);
        long? newest = reply?.Answer?.Range?.NewestNumber;
        _wait.Answered(newest > _last?.SequenceNumber ? newest : null);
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
            bool isLost = hub.IsGone || check.Outcome is PlaceOutcome.SomethingLater;
            // Before the program hears of a loss, the files are looked at as they are now, and not as they were before a wait.
            bool isSettled = isLost
                ? _mismatch is not null || hub.Waits == waits
                : check.Outcome is not PlaceOutcome.NoAnswer;
            if (isSettled)
            {
                hub.EndSwitch();
                if (HasPlace(check) || (isLost && _mismatch is null))
                {
                    return GoLiveBehindFiles(ModeChangeReason.FilesStalled);
                }
                CloseHub();
                return AfterCheck(check, isStalled: true);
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
            // An event of the hub can have come while the files were listed. Nobody waits for one any more, but what is there counts.
            check = await InTimeAsync(hub, static (asked, _) => asked.CheckAsync(new CancellationToken(canceled: true)))
                .ConfigureAwait(false)
                ?? default;
        }
        if (_hub is { } left && (WaitingIn(left) ?? ThrownIn(check)) is { } thrown)
        {
            // The file could go on without the hub. But nobody would hear any more of what the strategy has thrown (decision 0187, point 2).
            Failure = thrown;
            return PartitionItem.Failed;
        }
        if (check is { Outcome: PlaceOutcome.SomethingLater, Found: { } later })
        {
            _wait.BroughtLater(later.Position);
        }
        CloseHub();
        return FromFiles(files, item);
    }

    /// <summary>What the program's own strategy has thrown at a try to open the hub. Null if a check hasn't ended with that. To let no other try go out is a valid answer, and not this.</summary>
    private PartitionFailure? ThrownIn(PlaceCheck check) =>
        check.Failure?.Tries?.Reason is RequestEndReason.StrategyThrew ? OfHub(check.Failure) : null;

    /// <summary>The read goes on in the hub that is open, behind the files' last event.</summary>
    /// <returns>The mode change. Null before the read's first event: then there is none (ITEM-13).</returns>
    private PartitionItem? GoLiveBehindFiles(ModeChangeReason reason)
    {
        _list = null;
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
            case PlaceOutcome.Failed when !isStalled && HasGivenUp(check.Failure):
                _wait.FoundNothing(isAway: true);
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
            case PlaceOutcome.SomethingLater when check.Found is { } found:
                _wait.FoundLater(found.Position);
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
        SetAhead(default);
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
        hub.Join(files.LastBefore, own.SequenceNumber);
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

    /// <summary>Files and hub each have something in hand. The event with the lower number comes first, and the files' one if both have the same.</summary>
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
        if (FaultOfFirst(hub) is { SequenceNumber: { } number } fault && IsNotBefore(own, number, fault))
        {
            if (number > own.SequenceNumber)
            {
                Remember(number, fault);
            }
            return BeginInFiles(files, missing);
        }
        EventPosition? found = item switch
        {
            PartitionItem.Events => PositionOf(hub.Events[0]),
            PartitionItem.Gap => hasRemovedStart ? hub.Gap.NextFound : hub.Gap.UnreadableEvent,
            _ => null,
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
            if (first.EnqueuedTime.UtcTicks - own.EnqueuedTime.UtcTicks > Mismatch.AnotherHistory)
            {
                // The hub seems to have been made again under the same name. Live from there on, the files would be passed over without a sign.
                Failure = Differ(files.Events[0], first, hub);
                return PartitionItem.Failed;
            }
            _files = null;
            _list = null;
            _seen = own;
            return FromHub(hub, item);
        }
        if (first.SequenceNumber > own.SequenceNumber)
        {
            _seen = first;
        }
        else if (!IsSame(first, own))
        {
            // Neither of the two is chosen (ITEM-18, "No reference to tell").
            Gap mismatch = new(GapReason.PositionMismatch, LastKnown: null, NextFound: null);
            _due = Differ(files.Events[0], first, hub);
            _nextGap = missing is null ? null : mismatch;
            // Which event comes next, nobody can say.
            Gap = missing is { } said ? said with { NextFound = null } : mismatch;
            return PartitionItem.Gap;
        }
        return BeginInFiles(files, missing);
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
    /// Whether the files' first event begins the read, although the hub's first one can't be used. Its number says so: it is the same or a higher one (ITEM-19). Under the same number, the two are held
    /// against each other as far as their times allow. If those differ, the hub's error comes, or the mismatch behind a gap item for the start.
    /// </summary>
    private static bool IsNotBefore(EventPosition own, long number, LiveError fault) =>
        number > own.SequenceNumber
        || (
            number == own.SequenceNumber
            && (fault.EnqueuedTime is not { } time || IsSame(own, new EventPosition(number, time)))
        );

    /// <summary>The files begin the read, and the hub has shown this event behind their first one.</summary>
    private void Remember(long number, LiveError fault)
    {
        if (fault.EnqueuedTime is { } time)
        {
            _seen = new EventPosition(number, time);
        }
        else
        {
            _seenWithoutTime = new WithoutTime(number, LiveFailure.Of(fault), InFiles: null);
        }
    }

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

    /// <summary>The one with the lower number of these two, or the one that there is.</summary>
    private static EventPosition? Lower(EventPosition? one, EventPosition? other) =>
        one is null || other?.SequenceNumber < one.Value.SequenceNumber ? other : one;

    /// <summary>Whether two origins have the same event. Its offset can differ between them (decision 0098).</summary>
    internal static bool IsSame(EventPosition one, EventPosition other) =>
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

    private static bool HasNumber(List<EventHubsEvent> events, long wanted)
    {
        foreach (EventHubsEvent one in events)
        {
            if (one.SequenceNumber == wanted)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>What an item means for an event that the reader knows of from the other origin.</summary>
    private enum Meeting
    {
        /// <summary>The read has not come to it.</summary>
        NotYet,

        /// <summary>The item has it, or covers it: the program hears that events can be missing there.</summary>
        IsThere,

        /// <summary>The item goes past it, and nothing says so.</summary>
        IsMissed,
    }

    /// <param name="number">The number of the event.</param>
    /// <param name="known">The event. Null if it has no time, so that the number alone counts.</param>
    /// <param name="item">The item.</param>
    /// <param name="events">Its events, if it has any.</param>
    /// <param name="gap">What it says, if it is a gap item.</param>
    private static Meeting Meet(
        long number,
        EventPosition? known,
        PartitionItem item,
        List<EventHubsEvent> events,
        Gap gap
    )
    {
        if (item is not (PartitionItem.Events or PartitionItem.Gap))
        {
            return Meeting.NotYet;
        }
        EventPosition? unreadable = item is PartitionItem.Gap ? gap.UnreadableEvent : null;
        if (item is PartitionItem.Gap && unreadable is null)
        {
            return Covers(gap, number) ? Meeting.IsThere : Meeting.NotYet;
        }
        EventPosition last = unreadable ?? PositionOf(events[^1]);
        if (last.SequenceNumber < number)
        {
            return Meeting.NotYet;
        }
        bool hasIt = known is not { } one
            ? unreadable is null
                ? HasNumber(events, number)
                : last.SequenceNumber == number
            : unreadable is not null
                ? IsSame(last, one)
                : Has(events, one);
        return hasIt ? Meeting.IsThere : Meeting.IsMissed;
    }

    /// <summary>Whether a gap item stands for the numbers up to an event behind this one.</summary>
    private static bool Covers(Gap gap, long? number) =>
        gap.Reason
            is GapReason.FilesContinuityUnproven
                or GapReason.LivePositionMissing
                or GapReason.FilesPositionMissing
        && gap.NextFound?.SequenceNumber > number;

    /// <summary>
    /// Whether this item goes past an event that the reader knows of, and doesn't have it: the one that the look has seen in the other origin, or one that a check or the
    /// search for an offset has found in the hub. If there is more than one, the error names the first.
    /// </summary>
    private bool PassesOver(PartitionItem item, List<EventHubsEvent> events, Gap gap)
    {
        FollowGap(item, events, gap);
        EventPosition? missed = Lower(
            MissedOfHub(_wait.Remembered, item, events, gap),
            MissedOfHub(_wait.Searched, item, events, gap)
        );
        missed = Lower(MissedOf(_wait.Brought, item, events, gap), missed);
        missed = Lower(_hub is null ? MissedOf(_ahead, item, events, gap) : null, missed);
        if (_seen is { } seen)
        {
            Meeting meeting = Meet(seen.SequenceNumber, seen, item, events, gap);
            missed = Lower(meeting is Meeting.IsMissed ? seen : null, missed);
            _seen = meeting is Meeting.NotYet ? seen : null;
        }
        WithoutTime? ofHub = MissedWithoutTime(ref _seenWithoutTime, item, events, gap);
        WithoutTime? ofFiles = MissedWithoutTime(ref _inFilesWithoutTime, item, events, gap);
        if (
            (ofHub?.Number > ofFiles?.Number ? ofFiles : ofHub ?? ofFiles) is { } unusable
            && !(missed?.SequenceNumber < unusable.Number)
        )
        {
            EndWith(unusable);
            return true;
        }
        if (missed is null)
        {
            return false;
        }
        // Within a file or a batch of the hub, a gap item would have to come in the middle of these events. That isn't built yet.
        Failure = new PartitionFailure { Missed = missed, LastSequenceNumber = LastGiven };
        return true;
    }

    /// <summary>Compares the item with an event that is known by its number alone, and forgets that one once it has come or been covered.</summary>
    /// <returns>That event, if the read goes past it without a word. Null otherwise.</returns>
    private WithoutTime? MissedWithoutTime(
        ref WithoutTime? known,
        PartitionItem item,
        List<EventHubsEvent> events,
        Gap gap
    )
    {
        if (known is not { } unusable)
        {
            return null;
        }
        // That the hub no longer has an event says nothing of one that the files still hold.
        Meeting meeting =
            _hub is not null && unusable.InFiles is not null && item is PartitionItem.Gap && gap.NextFound is not null
                ? Meeting.NotYet
                : Meet(unusable.Number, known: null, item, events, gap);
        known = meeting is Meeting.NotYet ? unusable : null;
        return meeting is Meeting.IsMissed ? unusable : null;
    }

    /// <summary>The read has gone past this event, so its error is what ends it.</summary>
    private void EndWith(WithoutTime unusable)
    {
        if (unusable.InFiles is not { } inFiles)
        {
            Failure = OfHub(unusable.InHub);
            return;
        }
        inFiles.SetLast(LastGiven);
        _errorOfFiles = inFiles;
    }

    /// <summary>
    /// Notes a gap item for events that the hub no longer has. It holds until the next event comes or is reported as unreadable. All that the reader knows of with a lower number than that
    /// one's has then been told.
    /// </summary>
    private void FollowGap(PartitionItem item, List<EventHubsEvent> events, Gap gap)
    {
        EventPosition? next =
            item is PartitionItem.Events ? PositionOf(events[0])
            : item is PartitionItem.Gap ? gap.UnreadableEvent
            : null;
        if (next is not { } first)
        {
            // Only this reason is followed, also if the item names its next event. Covers settles what the reader remembers in front of that one.
            if (item is PartitionItem.Gap && gap.Reason is GapReason.LivePositionMissing)
            {
                (_isGapOpen, _isNextNamed) = (true, gap.NextFound is not null);
            }
            return;
        }
        if (_isGapOpen)
        {
            _isGapOpen = false;
            _wait.Given(first.SequenceNumber - 1);
            _wait.Heard(first.SequenceNumber - 1);
            _seen = _seen?.SequenceNumber < first.SequenceNumber ? null : _seen;
            _seenWithoutTime = _seenWithoutTime?.Number < first.SequenceNumber ? null : _seenWithoutTime;
            _inFilesWithoutTime =
                _inFilesWithoutTime?.Number < first.SequenceNumber && !_isNextNamed ? null : _inFilesWithoutTime;
        }
    }

    /// <summary>What becomes of an event of the hub that the reader remembers.</summary>
    /// <returns>The event, if this item goes past it. Null otherwise.</returns>
    private EventPosition? MissedOfHub(EventPosition? known, PartitionItem item, List<EventHubsEvent> events, Gap gap)
    {
        if (known is not { } one)
        {
            return null;
        }
        Meeting meeting = Meet(one.SequenceNumber, one, item, events, gap);
        if (meeting is Meeting.IsThere)
        {
            _wait.Settled(one);
        }
        return meeting is Meeting.IsMissed ? one : null;
    }

    /// <summary>The first of these events that this item goes past. Null if it goes past none. <see cref="NoteHeard"/> forgets those that have come.</summary>
    private static EventPosition? MissedOf(KnownEvents left, PartitionItem item, List<EventHubsEvent> events, Gap gap)
    {
        while (left.Lowest is { } one)
        {
            Meeting meeting = Meet(one.SequenceNumber, one, item, events, gap);
            if (meeting is not Meeting.IsThere)
            {
                return meeting is Meeting.IsMissed ? one : null;
            }
            left = left.After(one.SequenceNumber);
        }
        return null;
    }

    private PartitionItem FromFiles(StorageFilesReader files, PartitionItem item)
    {
        if (_heard is null && item is PartitionItem.Events)
        {
            // What can be missing in front of the read's first event is for the rules of the start to say (ITEM-19).
            SetAhead(_ahead.After(files.Events[0].SequenceNumber));
        }
        // If the files lack the last event, their item says that, whatever else it covers (ITEM-18).
        bool coversKnown =
            item is PartitionItem.Gap
            && files.Gap.Reason is GapReason.FilesContinuityUnproven
            && (
                Covers(files.Gap, _wait.Remembered?.SequenceNumber)
                || Covers(files.Gap, _wait.Searched?.SequenceNumber)
                || Covers(files.Gap, _wait.Brought.Lowest?.SequenceNumber)
                || Covers(files.Gap, _ahead.Lowest?.SequenceNumber)
            );
        if (PassesOver(item, files.Events, files.Gap))
        {
            return PartitionItem.Failed;
        }
        switch (item)
        {
            case PartitionItem.Events:
                _hasGiven = true;
                Events = files.Events;
                Origin = ReadOrigin.Files;
                EventHubsEvent last = Events[^1];
                _last = PositionOf(last);
                (_offset, _mergeTime) = (last.Offset, last.MergeTime);
                _wait.Given(last.SequenceNumber);
                break;
            case PartitionItem.Gap:
                Gap = coversKnown ? files.Gap with { Reason = GapReason.KnownEventMissing } : files.Gap;
                break;
            default:
                Failure = new PartitionFailure { Files = files.Failure, LastSequenceNumber = LastGiven };
                break;
        }
        return item;
    }

    private PartitionItem FromHub(HubReader hub, PartitionItem item)
    {
        if (PassesOver(item, hub.Events, hub.Gap))
        {
            // The hub's reader has given this item, but it doesn't come out.
            Failure = WaitingIn(hub) ?? Failure;
            return PartitionItem.Failed;
        }
        switch (item)
        {
            case PartitionItem.Events:
                _hasGiven = true;
                Events = hub.Events;
                Origin = ReadOrigin.Live;
                _hasGivenLive = true;
                EventHubsEvent last = Events[^1];
                _last = PositionOf(last);
                // The hub's own offset: if the read goes on in the files and comes back before they have given an event, it is the measure.
                (_offset, _mergeTime) = (last.Offset, last.MergeTime);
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
        );
        hub.Remember(_named);
        return hub;
    }

    /// <summary>
    /// The read goes on in the files. What the hub has said still counts once it goes live (decision 0163). Only if the read leaves the hub at a jump, the answer about that one isn't in it.
    /// </summary>
    private void CloseHub()
    {
        if (_hub is not { } hub)
        {
            return;
        }
        hub.Close();
        _named = hub.Named;
        // As long as the hub disagrees, its numbers say nothing of the order (decision 0062, point 3).
        SetAhead(_wait.Disagrees ? default : _ahead.With(hub.NamedBehind(_heard)));
        _hub = null;
    }
}
