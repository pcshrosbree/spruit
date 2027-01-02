using System.Diagnostics;
using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>What a read of a partition's files needs next, or how it has ended.</summary>
internal enum FilesStep
{
    /// <summary>The file at <see cref="FilesSteps{TError}.File"/>, from its beginning.</summary>
    OpenFile,

    /// <summary>The next block of the open file.</summary>
    NextBlock,

    /// <summary>Nothing. The program gets <see cref="FilesSteps{TError}.Gap"/>.</summary>
    GiveGap,

    /// <summary>
    /// Nothing. The program gets <see cref="FilesSteps{TError}.Count"/> events of the block that was told last, from <see cref="FilesSteps{TError}.First"/> on.
    /// </summary>
    GiveEvents,

    /// <summary>Nothing. The read is at the end of the list.</summary>
    End,

    /// <summary>Nothing. The read has ended with <see cref="FilesSteps{TError}.Failure"/>, <see cref="FilesSteps{TError}.NotFound"/> or <see cref="FilesSteps{TError}.Mismatch"/>.</summary>
    Failed,
}

/// <summary>Why a file cannot be read, as far as it matters for what comes next.</summary>
internal enum FailureKind
{
    /// <summary>It is no longer the file that was listed.</summary>
    ChangedOrGone,

    /// <summary>It has a schema or a codec that Spruit does not read, or an event that cannot be used.</summary>
    CannotBeUsed,

    /// <summary>It goes over a limit of the decoder, or storage has refused it. The file can be sound.</summary>
    SomebodyHasToAct,

    /// <summary>A request has failed for good, so another read can help.</summary>
    RequestFailed,

    /// <summary>Its bytes are no Capture file.</summary>
    Damaged,

    /// <summary>It has to be restored first.</summary>
    InArchiveTier,

    /// <summary>Nothing is wrong with the file. There was no memory for it.</summary>
    NoMemory,
}

/// <summary>An event that ends the read.</summary>
/// <param name="Block">Where its block is in the file, in the words of whoever told it.</param>
/// <param name="Place">Its place in the block, from 0.</param>
/// <param name="Number">Its sequence number.</param>
/// <param name="Fault">What is wrong with it.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EventAtFault(long Block, int Place, long Number, EventFault Fault);

/// <summary>What has ended a read. It is a value, since memory can be lacking when it is made or gets its new start.</summary>
/// <param name="File">The place of the file in the list.</param>
/// <param name="Kind">What is wrong with it.</param>
/// <param name="Error">What was told of it. Null if nothing was, and for an event.</param>
/// <param name="Event">The event, if one is at fault.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FilesFault<TError>(int File, FailureKind Kind, TError? Error, EventAtFault? Event)
    where TError : class
{
    /// <summary>The number of an event at which a new read could start (ITEM-22), or null if none was found.</summary>
    public long? NewStart { get; init; }

    /// <summary>
    /// The numbers begin again at the event at fault, and <see cref="NewStart"/> is its own (decision 0097). Any other new start has to be
    /// greater than the number of the last event that the program has had.
    /// </summary>
    public bool BeginsAgain { get; init; }
}

/// <summary>
/// The rules by which a read goes from file to file (ITEM-18, ITEM-22). It says what it needs, and is told what has come. It waits for nothing,
/// asks nobody and has no clock. It starts wherever a read can start (ITEM-19).
/// </summary>
/// <remarks>
/// While something waits to be given, it asks for nothing. So no error overtakes an event, and whoever drives it can leave off whenever it
/// asks. It knows how many files there are, and of an event the three fields that say where it is.
/// </remarks>
/// <typeparam name="TError">What is known of a failure. It is only carried.</typeparam>
internal sealed class FilesSteps<TError>
    where TError : class
{
    /// <summary>How many files the list has.</summary>
    private readonly int _files;

    /// <summary>The search for a start that is under way. At most one of the five is there.</summary>
    private NumberSearch? _number;
    private NewestSearch<TError>? _newest;
    private TimeSearch? _time;
    private OffsetSearch? _offset;
    private CheckpointSearch<TError>? _checkpoint;

    /// <summary>What the search for a checkpoint ends with, while the block with that event isn't at hand.</summary>
    private CheckpointDecision<TError>? _returnsTo;

    /// <summary>The search for a number still goes from the last file back, for the one at which it has to begin.</summary>
    private bool _goesBack;

    /// <summary>No further event comes out. The read is over, but for a gap item that it still has to give and the search for a new start.</summary>
    private bool _isOver;

    /// <summary>
    /// A fault on the way forward to a number, while a later file can still rule out the file that has it: one whose request failed on the way back
    /// (decision 0130, point 8).
    /// </summary>
    private FilesFault<TError>? _undecided;

    /// <summary>
    /// The file with the first event behind the start, while a later file can still hold the start itself (decision 0134, points 2 to 4; for a read that also uses the hub, decision 0201).
    /// </summary>
    private int? _foundIn;

    /// <summary>Where that event stands in the partition. Null if its number or time can't be used.</summary>
    private EventPosition? _foundAt;

    /// <summary>
    /// It is known how the search ends, and whether a gap item is due for it. But the block with the event that decided it isn't at hand any more, so its file is read
    /// once more up to there.
    /// </summary>
    private bool _isKnown;

    /// <summary>That file is opened as soon as the gap item has come out.</summary>
    private bool _isToBeOpenedAnew;

    /// <summary>The first request of the search that has failed for good. It counts if the time for the rest of the search ends.</summary>
    private FilesFault<TError>? _firstFailed;

    /// <summary>The read starts behind the event that is found, and not at it.</summary>
    private readonly bool _isAfter;

    /// <summary>The event with which the next one is compared.</summary>
    private EventPosition? _last;

    /// <summary>The greatest enqueued time so far (MERGE-2).</summary>
    private DateTimeOffset? _greatest;

    /// <summary>No event of the open file has been told yet.</summary>
    private bool _isFirst;
    private Gap? _gap;

    /// <summary>
    /// The gap item for a probable match. It waits until the first event that comes out is known, or that none does (ITEM-18). Then it goes before all else.
    /// </summary>
    private Gap? _unproven;

    /// <summary>The gap item that comes right behind that one.</summary>
    private Gap? _gapBehind;

    /// <param name="files">How many files the list has.</param>
    /// <param name="start">Where the read starts.</param>
    /// <exception cref="ArgumentException">There is no such kind of start.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory. A search for a checkpoint takes two bytes for each file, and more for some.</exception>
    public FilesSteps(int files, Start start)
    {
        _files = files;
        FirstCheckpoint = new FirstCheckpoint(start);
        switch (start)
        {
            case Start.Earliest:
                break;
            case Start.Newest:
                _newest = new NewestSearch<TError>();
                File = files - 1;
                break;
            case Start.AtNumber(long number):
                _number = new NumberSearch(number);
                _goesBack = true;
                File = files - 1;
                break;
            case Start.AtTime(DateTimeOffset time):
                _time = new TimeSearch(time);
                break;
            case Start.AtOffset(string offset, var number):
                _offset = new OffsetSearch(offset, number);
                break;
            case Start.AfterOffset(string offset, var number):
                _offset = new OffsetSearch(offset, number);
                _isAfter = true;
                break;
            case Start.Resume resume:
                _checkpoint = new CheckpointSearch<TError>(files, resume);
                // It is that of the checkpoint, and no event that the search passes over changes it.
                _greatest = resume.MergeTime;
                File = files - 1;
                break;
            default:
                throw new ArgumentException("There is no such kind of start.", nameof(start));
        }
        if (files == 0)
        {
            if (_newest is not null)
            {
                FirstCheckpoint.HasNoEventYet();
            }
            File = 0;
            EndList();
        }
    }

    /// <summary>The read goes on behind an event, with files that come after all that it has read.</summary>
    /// <param name="files">How many files the list has.</param>
    /// <param name="behind">Where the read stands.</param>
#pragma warning disable Ex0100 // This kind of start is known.
    public FilesSteps(int files, ReadPlace behind)
        : this(files, new Start.Earliest())
#pragma warning restore Ex0100
    {
        _last = behind.Last;
        _greatest = behind.MergeTime;
    }

    /// <summary>
    /// The read takes events from the hub too. Then no error says that a new read can start where the numbers begin again: that is for a read of files alone (ITEM-22).
    /// </summary>
    public bool AlsoUsesHub { get; init; }

    /// <summary>The checkpoint in front of the first event. Whoever drives this tells it what comes out.</summary>
    public FirstCheckpoint FirstCheckpoint { get; }

    /// <summary>What to do now. It changes only when something is told.</summary>
    public FilesStep Step { get; private set; } = FilesStep.OpenFile;

    /// <summary>
    /// The event at which the read starts is still being looked for. Once it is known, each request has a time of its own again, also if the file with that
    /// event has to be opened anew (decision 0130, points 8 and 9).
    /// </summary>
    public bool IsSearching => HasSearch && !_isKnown;

    private bool HasSearch =>
        _number is not null
        || _newest is not null
        || _time is not null
        || _offset is not null
        || _checkpoint is not null;

    /// <summary>The place in the list of the file that is open or is to be opened.</summary>
    public int File { get; private set; }

    /// <summary>The gap item to give.</summary>
    public Gap Gap => _gap.GetValueOrDefault();

    /// <summary>The place in the block of the first event to give.</summary>
    public int First { get; private set; }

    /// <summary>How many events of the block are to be given, from that one on.</summary>
    public int Count { get; private set; }

    /// <summary>The greatest enqueued time before these events, or null if they are the first.</summary>
    public DateTimeOffset? GreatestBefore { get; private set; }

    /// <summary>
    /// What ends the read. It is there as soon as it is known. If a file or a block is asked for after that, the search for a new start needs it.
    /// </summary>
    public FilesFault<TError>? Failure { get; private set; }

    /// <summary>What a search has met that went through the whole list and has not found its offset. That ends the read too.</summary>
    public OffsetSearch? NotFound { get; private set; }

    /// <summary>The event of the checkpoint, and the one in the files that doesn't fit it. That ends the read too, behind its gap item.</summary>
    public Mismatch? Mismatch { get; private set; }

    /// <summary>How the search for a checkpoint's event has ended. Null before that, for the other starts, and if a lack of memory or of time has ended it.</summary>
    public CheckpointEnd? CheckpointEnd { get; private set; }

    /// <summary>
    /// What is wrong with the next event behind the checkpoint's (<see cref="CheckpointEnd.Next"/>), if it can't be used. Null otherwise. So it is there for each one without a position. The search can have ended with the
    /// fault of a file in front of it.
    /// </summary>
    public FilesFault<TError>? NextFault { get; private set; }

    /// <summary>The event that has ended the read, since its time or its offset can't be used. Null if something else has, or nothing.</summary>
    public KnownEvent? Unusable { get; private set; }

    /// <summary>The file is open: its header has been read.</summary>
    public void Opened()
    {
        if (IsAsked(Step is FilesStep.OpenFile))
        {
            _isFirst = true;
            _number?.BeginFile();
            _time?.BeginFile();
            _checkpoint?.BeginFile();
            Step = FilesStep.NextBlock;
        }
    }

    /// <summary>The next block of the file has come.</summary>
    /// <param name="events">Its events, as stored. There can be none.</param>
    /// <param name="block">Where it is in the file. It is only carried.</param>
    public void Block<TEvents>(TEvents events, long block)
        where TEvents : struct, IBlockEvents
    {
        if (!IsAsked(Step is FilesStep.NextBlock) || events.Count == 0)
        {
            return;
        }
        if (Failure is not null)
        {
            // Only the first event counts, and not what is wrong with one behind it.
            EventFields first = events[0];
            EndWith(first.FaultBehind(last: null) is null ? first.Number : null);
            return;
        }
        if (_newest is not null)
        {
            // The file is read to its end all the same: what fails behind this block counts.
            _newest.MeetEvents(events[events.Count - 1]);
            return;
        }
        if (_checkpoint is not null)
        {
            LookForCheckpoint(_checkpoint, events, block);
            return;
        }
        if (_goesBack)
        {
            if (File > 0 && _number?.RulesOutEarlierFiles(events[0]) is false)
            {
                GoBack();
                return;
            }
            // From here on, the search goes forward, and this block is its first.
            _goesBack = false;
        }
        if (IsAskingAgain)
        {
            if (_number?.RulesOutEarlierFiles(events[0]) is not true)
            {
                Settle(fault: null);
                return;
            }
            // No file before this one is needed. The search goes on from here.
            _undecided = null;
            _foundIn = null;
        }
        if (!HasSearch)
        {
            Judge(events, block, first: 0);
            Step = WhatWaits();
        }
        else if (LookIn(events) is SearchStop stop)
        {
            StartAt(stop, events, block);
        }
        else if ((_number is not null || _time is not null) && events.Count > 0)
        {
            PassOver(events, events.Count);
        }
    }

    /// <summary>The search for a number, a time or an offset looks through this block.</summary>
    /// <returns>Null if it goes on behind it.</returns>
    private SearchStop? LookIn<TEvents>(TEvents events)
        where TEvents : struct, IBlockEvents =>
        _number?.Look(events, AlsoUsesHub) ?? _time?.Look(events) ?? _offset?.Look(events);

    /// <summary>The search has gone past these events, since they come before the start.</summary>
    /// <param name="events">Those of a block.</param>
    /// <param name="count">So many of them, from the first one on.</param>
    private void PassOver<TEvents>(TEvents events, int count)
        where TEvents : struct, IBlockEvents
    {
        LastPassed = events[count - 1];
        if (_time is null)
        {
            return;
        }
        for (int at = 0; at < count; at++)
        {
            if (events[at].Position is { } one && !(one.SequenceNumber <= GreatestPassed?.SequenceNumber))
            {
                GreatestPassed = one;
            }
        }
    }

    /// <summary>The search ends at this event, unless a later file has to be asked for again first.</summary>
    private void StartAt<TEvents>(SearchStop stop, TEvents events, long block)
        where TEvents : struct, IBlockEvents
    {
        EventFields found = events[stop.Place];
        if (stop.Fault is EventFault fault)
        {
            EventAtFault atFault = new(block, stop.Place, found.Number, fault);
            Settle(new FilesFault<TError>(File, FailureKind.CannotBeUsed, Error: null, atFault));
            return;
        }
        // If the file has been opened anew for this event, a gap item that was due has come out already.
        long? missing = !_isKnown && _number is { IsBeforeAll: true } search ? search.Number : null;
        // With the hub, the files alone don't settle the start before they have the very number, also if they hold events on both sides of it (decision 0201, point 2).
        bool isOpen = missing is not null || (AlsoUsesHub && found.Number > _number?.Number);
        if (isOpen && _number?.NextUnanswered(File) is int later)
        {
            _foundIn = File;
            _foundAt = found.Position;
            AskAgain(later);
            return;
        }
        Found = _offset is null ? null : found;
        if (_time is not null && stop.Place > 0)
        {
            PassOver(events, stop.Place);
        }
        HasFoundStart = true;
        EndSearch();
        // What the search has passed over is compared with nothing.
        _isFirst = false;
        if (_isAfter)
        {
            _last = found.Position;
            FirstCheckpoint.BeginsBehind(found);
        }
        Judge(events, block, _isAfter ? stop.Place + 1 : stop.Place);
        if (missing is long number)
        {
            _gap = MissingStart(number, found.Position);
        }
        Step = WhatWaits();
    }

    /// <summary>A block has come while the checkpoint's event is looked for, or while the read goes back to an event that is known.</summary>
    private void LookForCheckpoint<TEvents>(CheckpointSearch<TError> search, TEvents events, long block)
        where TEvents : struct, IBlockEvents
    {
        if (_returnsTo is { } known)
        {
            // Nothing on the way there is judged: the search has done that.
            if (known.Step is CheckpointStep.OtherHistory)
            {
                if (search.OtherHistoryIn(events) is { } other)
                {
                    EndAtMismatch(search.Checkpoint, other);
                }
            }
            else if (
                known.Block == block
                && known.Place < events.Count
                && events[known.Place].Position == known.FoundAt
            )
            {
                GoOnFrom(search.Checkpoint, known, events);
            }
            return;
        }
        if (search.Look(File, events, block))
        {
            return;
        }
        CheckpointDecision<TError> next = search.Decide();
        if (next.IsAtEvent && next.File == File)
        {
            // A look through a file ends at such an event, so it is in this block.
            Debug.Assert(next.Block == block, "The search has gone on behind the event.");
            GoOnFrom(search.Checkpoint, next, events);
        }
        else
        {
            Follow(search, next);
        }
    }

    /// <summary>The read goes on in the block at hand: at the checkpoint's event, behind it, or at a later one.</summary>
    private void GoOnFrom<TEvents>(Start.Resume checkpoint, in CheckpointDecision<TError> at, TEvents events)
        where TEvents : struct, IBlockEvents
    {
        NoteEnd(at);
        HasFoundStart = true;
        EndSearch();
        EventFields found = events[at.Place];
        // What the search has passed over is compared with nothing.
        _isFirst = false;
        if (at.Gap is GapReason.PositionUnproven)
        {
            _unproven = Unproven(checkpoint);
        }
        if (at.Step is CheckpointStep.AtCheckpoint && !checkpoint.IsDue)
        {
            _last = found.Position;
            Judge(events, at.Block, at.Place + 1);
        }
        else
        {
            Judge(events, at.Block, at.Place);
        }
        if (at.Gap is GapReason reason and not GapReason.PositionUnproven)
        {
            _gap = new Gap(reason, checkpoint.LastKnown, found.Position);
        }
        Step = WhatWaits();
    }

    /// <summary>Keeps how the search has ended. Once its event is known, the way back to that changes nothing.</summary>
    private void NoteEnd(in CheckpointDecision<TError> end)
    {
        if (CheckpointEnd is not null)
        {
            return;
        }
        EventFields? next = end.Step is CheckpointStep.AtCheckpoint ? null : end.Next;
        CheckpointEnd = new CheckpointEnd(end.Step, end.File, next, end.IsPastUnreadable);
        if (next is { } behind && behind.FaultBehind(last: null) is { } fault)
        {
            NextFault = new FilesFault<TError>(
                end.File,
                FailureKind.CannotBeUsed,
                Error: null,
                new EventAtFault(end.Block, end.Place, behind.Number, fault)
            );
        }
    }

    /// <summary>Does what the search for the checkpoint's event says, without a block at hand that it could use.</summary>
    private void Follow(CheckpointSearch<TError> search, in CheckpointDecision<TError> next)
    {
        if (next.Step is not CheckpointStep.AskForFile)
        {
            NoteEnd(next);
        }
        switch (next.Step)
        {
            case CheckpointStep.AskForFile:
                search.Asks(next.File, next.Ask);
                AskAgain(next.File);
                return;
            case CheckpointStep.Mismatch or CheckpointStep.OtherHistory when next.Found is { } found:
                EndAtMismatch(search.Checkpoint, found);
                return;
            case CheckpointStep.AtCheckpoint or CheckpointStep.AtLaterEvent or CheckpointStep.OtherHistory:
                OpenAnew(search.Checkpoint, next);
                return;
            case CheckpointStep.Failed when next.Fault is { } fault:
                Failure = fault;
                // A new start is looked for behind this file.
                File = fault.File;
                break;
            default:
                _isOver = true;
                _gap = next.Gap is GapReason reason
                    ? new Gap(reason, search.Checkpoint.LastKnown, NextFound: null)
                    : null;
                break;
        }
        EndSearch();
        Step = WhatWaits();
    }

    /// <summary>
    /// It is known where the read goes on or ends, but the block with that event isn't kept, so its file is opened anew. That can fail. So a gap item that is certain
    /// comes out before (ITEM-22). The one behind a probable match names the event that follows. It waits for that, or for the end of the read.
    /// </summary>
    private void OpenAnew(Start.Resume checkpoint, in CheckpointDecision<TError> known)
    {
        if (known.Gap is GapReason.PositionUnproven)
        {
            _unproven = Unproven(checkpoint);
        }
        else if (known.Step is CheckpointStep.OtherHistory)
        {
            _gap = MismatchAt(checkpoint);
        }
        else if (known.Gap is GapReason reason)
        {
            _gap = new Gap(reason, checkpoint.LastKnown, known.FoundAt);
        }
        _returnsTo = known with { Gap = null };
        _isKnown = true;
        HasFoundStart = known.IsAtEvent;
        _firstFailed = null;
        File = known.File;
        _isToBeOpenedAnew = true;
        Step = WhatWaits();
    }

    private static Gap Unproven(Start.Resume checkpoint) =>
        new(GapReason.PositionUnproven, checkpoint.LastKnown, NextFound: null);

    private static Gap MismatchAt(Start.Resume checkpoint) =>
        new(GapReason.PositionMismatch, checkpoint.LastKnown, NextFound: null);

    /// <summary>
    /// The files don't fit the checkpoint. The gap item comes first, and then the error with both events. If the file was opened anew for the other event, the item
    /// has come out already.
    /// </summary>
    private void EndAtMismatch(Start.Resume checkpoint, Reference found)
    {
        _gap = _returnsTo is null ? MismatchAt(checkpoint) : null;
        EndSearch();
        Mismatch = new Mismatch(checkpoint.Event, found);
        Step = WhatWaits();
    }

    /// <summary>Whether the search has met an event in this file that can't be used, and that can still end it.</summary>
    public bool HasMetUnusable(int file) => _undecided?.File == file || _checkpoint?.HasMetUnusable(file) is true;

    /// <summary>A file is asked for again, since it can rule out what has been met before it. Until then, neither a fault nor a gap item comes out.</summary>
    private bool IsAskingAgain => _undecided is not null || _foundIn is not null;

    private void AskAgain(int file)
    {
        File = file;
        Step = FilesStep.OpenFile;
    }

    /// <summary>
    /// A fault that ends the read, or a file that was asked for again and rules nothing out. As long as a request for a later file has failed only on the way
    /// back, that one is asked for first. If none of them rules out what was met before, the first fault stands, or the start is missing.
    /// </summary>
    private void Settle(FilesFault<TError>? fault)
    {
        // Whether the start is missing stays unknown only if a request has failed again. Any other fault comes out once the read gets to its file.
        if (_foundIn is null || fault is { Kind: FailureKind.RequestFailed })
        {
            _undecided ??= fault;
        }
        if (_number?.NextUnanswered(File) is int later)
        {
            AskAgain(later);
            return;
        }
        if (_undecided is not { } first)
        {
            // No file has the start. If it is certain that it is missing, that comes out before anything else can fail (ITEM-22). The block with the event behind it isn't
            // kept, so that is looked for once more in its file.
            _gap = _number is { IsBeforeAll: true } search ? MissingStart(search.Number, _foundAt) : null;
            File = _foundIn ?? File;
            _foundIn = null;
            _isKnown = true;
            HasFoundStart = true;
            _isToBeOpenedAnew = true;
            _firstFailed = null;
            Step = WhatWaits();
            return;
        }
        EndSearch();
        Failure = first;
        // A new start is looked for behind this file.
        File = first.File;
        Step = WhatWaits();
    }

    /// <summary>Nothing is known of the numbers between the start and the event that was found.</summary>
    private static Gap MissingStart(long number, EventPosition? found) =>
        new(GapReason.StartUnavailable, LastKnown: null, found, number);

    /// <summary>
    /// The event before the start that the search for a number or a time has met last. If the start lies behind all events of the files, it is their last one. Null if it has met none. At a
    /// number, events right in front of the first one, in its block, aren't looked at.
    /// </summary>
    public EventFields? LastPassed { get; private set; }

    /// <summary>
    /// At a start at a time: of the events before it that the search has met, the one with the greatest number. If two have that number, the one that came first. Null if there is none (decision 0191, point 2).
    /// </summary>
    public EventPosition? GreatestPassed { get; private set; }

    /// <summary>
    /// The search has found where the read starts, and the read goes on there. What the files hold that the search has left doesn't matter any more. An event right behind that one can end the read all the same.
    /// </summary>
    public bool HasFoundStart { get; private set; }

    /// <summary>The event that the search for an offset has found, also if the read starts behind it. Null before that, and for the other starts.</summary>
    public EventFields? Found { get; private set; }

    private void EndSearch()
    {
        _number = null;
        _newest = null;
        _goesBack = false;
        _time = null;
        _offset = null;
        _checkpoint = null;
        _returnsTo = null;
        _undecided = null;
        _foundIn = null;
        _firstFailed = null;
    }

    /// <summary>The file has no more blocks.</summary>
    public void EndOfFile()
    {
        if (!IsAsked(Step is FilesStep.NextBlock))
        {
            return;
        }
        if (_returnsTo is not null)
        {
            // The event was there before, in its place, so this is another file by now.
            Settle(new FilesFault<TError>(File, FailureKind.ChangedOrGone, Error: null, Event: null));
            return;
        }
        if (_checkpoint is not null)
        {
            _checkpoint.EndOfFile(File);
            Follow(_checkpoint, _checkpoint.Decide());
            return;
        }
        if (IsAskingAgain)
        {
            // Without an event, this file rules nothing out.
            Settle(fault: null);
            return;
        }
        LeaveFile();
    }

    /// <summary>Goes to the next file, or ends if there is none. A search from the last file back goes to the one before.</summary>
    private void LeaveFile()
    {
        if (File > 0 && (_goesBack || _newest is { HasEvent: false }))
        {
            GoBack();
            return;
        }
        // A search for a number that still goes back has got to the first file, so it goes forward from here.
        _goesBack = false;
        if (_newest is not null)
        {
            EndAtNewest(_newest);
        }
        else if (File + 1 < _files)
        {
            OpenNext();
        }
        else if (Failure is null)
        {
            EndList();
        }
        else
        {
            EndWith(newStart: null);
        }
    }

    /// <summary>Goes to the file before. If there is none, the first one has failed. Then the search goes forward, and asks for it again.</summary>
    private void GoBack()
    {
        if (File > 0)
        {
            File--;
        }
        else
        {
            _goesBack = false;
        }
        Step = FilesStep.OpenFile;
    }

    /// <summary>The last event is known, or that there is none, and what is wrong behind it.</summary>
    private void EndAtNewest(NewestSearch<TError> search)
    {
        EndSearch();
        _isOver = true;
        if (search.IsPastUnreadable)
        {
            // The end of the files is unknown, and so is every event before the next one.
            _gap = new Gap(GapReason.FileUnreadable, LastKnown: null, NextFound: null);
        }
        else if (search.Fault is { } fault)
        {
            Failure = fault;
            // A new start is looked for behind this file.
            File = fault.File;
        }
        else if (search.Last is { } last)
        {
            FirstCheckpoint.BeginsBehind(last);
        }
        else
        {
            FirstCheckpoint.HasNoEventYet();
        }
        Step = WhatWaits();
    }

    /// <summary>There is no further file. If an offset is still being looked for, no event that could be read has it. A time can be later than all events.</summary>
    private void EndList()
    {
        NotFound = _offset;
        EndSearch();
        _isOver = true;
        Step = NotFound is null ? WhatWaits() : FilesStep.Failed;
    }

    /// <summary>The file cannot be opened, or its next block cannot be read.</summary>
    /// <param name="kind">Why.</param>
    /// <param name="error">What is known of it.</param>
    /// <exception cref="OutOfMemoryException">There is not enough memory to remember that a request for this file has failed. The read has to end then.</exception>
    public void Fails(FailureKind kind, TError? error)
    {
        if (!IsAsked(Step is FilesStep.OpenFile or FilesStep.NextBlock))
        {
            return;
        }
        if (Failure is not null)
        {
            // The first error stands.
            EndWith(newStart: null);
            return;
        }
        FilesFault<TError> fault = new(File, kind, error, Event: null);
        if (kind is FailureKind.RequestFailed)
        {
            // If this ends the search, or none is under way, it is forgotten below.
            _firstFailed ??= fault;
        }
        if (kind is FailureKind.NoMemory)
        {
            // Without memory, no search goes on.
            EndSearch();
        }
        if (_newest is not null)
        {
            _newest.MeetFault(fault);
            LeaveFile();
            return;
        }
        if (_goesBack)
        {
            // If the search needs the file, it is asked for again on the way forward.
            if (kind is FailureKind.RequestFailed)
            {
                _number?.MeetFailedRequest(File);
            }
            GoBack();
            return;
        }
        if (_checkpoint is not null && _returnsTo is null)
        {
            _checkpoint.Fails(fault);
            Follow(_checkpoint, _checkpoint.Decide());
            return;
        }
        if (_offset is not null && kind is not FailureKind.RequestFailed)
        {
            // The event can be in a later file (decision 0093, point 14).
            _offset.PassOver(File);
            LeaveFile();
            return;
        }
        if (kind is FailureKind.RequestFailed && !_isKnown && _number?.GetsAnother(File) is true)
        {
            // Its beginning had come before, or the rest of it is missing.
            AskAgain(File);
            return;
        }
        Settle(fault);
    }

    /// <summary>
    /// A request has failed while the start was looked for, and the time that the rest of the search has from then on is over. Told in place of an answer. The
    /// program gets the error of that first request, whatever has been met since (decision 0130, point 10).
    /// </summary>
    public void SearchTimeIsOver()
    {
        if (IsAsked(Step is FilesStep.OpenFile or FilesStep.NextBlock && _firstFailed is not null))
        {
            Failure = _firstFailed;
            EndSearch();
            Step = FilesStep.Failed;
        }
    }

    /// <summary>What was to be given has been given, and the program asks for more.</summary>
    public void GoOn()
    {
        if (!IsAsked(Step is FilesStep.GiveGap or FilesStep.GiveEvents))
        {
            return;
        }
        if (_gap is not null)
        {
            _gap = _gapBehind;
            _gapBehind = null;
        }
        else
        {
            Count = 0;
        }
        Step = WhatWaits();
    }

    /// <summary>Whoever drives this tells only what was asked for. Anything else is a mistake there, and changes nothing here.</summary>
    private static bool IsAsked(bool isAsked)
    {
        Debug.Assert(isAsked, "This was not asked for.");
        return isAsked;
    }

    /// <summary>
    /// Finds what the events of a block bring: a gap item before the first one, the good events, and an event that ends the read behind them.
    /// </summary>
    /// <param name="events">The events.</param>
    /// <param name="block">Where the block is in the file.</param>
    /// <param name="first">The first one that counts. It can be behind the last.</param>
    private void Judge<TEvents>(TEvents events, long block, int first)
        where TEvents : struct, IBlockEvents
    {
        // Only from one file to the next. Within a file, a step is no gap.
        EventPosition? before = _isFirst ? _last : null;
        _isFirst = false;
        _gap = before is null ? null : GapBetween(before, events[first]);
        GreatestBefore = _greatest;
        First = first;
        if (_unproven is { } unproven && first < events.Count)
        {
            EventFields next = events[first];
            // It names only an event that comes out.
            _unproven = unproven with
            {
                NextFound = next.FaultBehind(_last?.SequenceNumber) is null ? next.Position : null,
            };
        }
        for (int place = first; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (found.FaultBehind(_last?.SequenceNumber) is EventFault fault)
            {
                bool beginsAgain = !AlsoUsesHub && place == first && BeginsAgain(before, found);
                Unusable =
                    fault is EventFault.SequenceNumberNotRising ? null : new KnownEvent(found.Number, found.Time);
                EventAtFault atFault = new(block, place, found.Number, fault);
                Failure = new FilesFault<TError>(File, FailureKind.CannotBeUsed, Error: null, atFault)
                {
                    NewStart = beginsAgain ? found.Number : null,
                    BeginsAgain = beginsAgain,
                };
                return;
            }
            _last = found.Position;
            _greatest = _greatest > found.Time ? _greatest : found.Time;
            Count++;
        }
    }

    /// <summary>
    /// The gap between an event of an earlier file and the first one of a later file, if a number lies between theirs (ITEM-18, "From blob to
    /// blob"). It looks at the number alone, whether the event can be used or not.
    /// </summary>
    private static Gap? GapBetween(EventPosition? before, EventFields first) =>
        // There is no number after the greatest, and so none that could be missing.
        before is EventPosition known
        && known.SequenceNumber < long.MaxValue
        && first.Number > known.SequenceNumber + 1
            ? new Gap(GapReason.FilesContinuityUnproven, known, first.Position)
            : null;

    /// <summary>
    /// Whether the numbers seem to begin again at a later file's first event, which is at fault (ITEM-22): it is later than the event before it,
    /// by any time. As its time and offset can be used, the fault is its number.
    /// </summary>
    private static bool BeginsAgain(EventPosition? before, EventFields first) =>
        before is EventPosition known && first.Time > known.EnqueuedTime && first.Offset.Length > 0;

    /// <summary>What comes next, in this order: a gap item, events, the failure, and only then the next block.</summary>
    private FilesStep WhatWaits()
    {
        if (_unproven is not null && (_gap is not null || Count > 0 || Failure is not null || _isOver))
        {
            _gapBehind = _gap;
            _gap = _unproven;
            _unproven = null;
        }
        if (_gap is not null)
        {
            return FilesStep.GiveGap;
        }
        if (Count > 0)
        {
            return FilesStep.GiveEvents;
        }
        if (_isToBeOpenedAnew)
        {
            _isToBeOpenedAnew = false;
            return FilesStep.OpenFile;
        }
        if (Mismatch is not null)
        {
            return FilesStep.Failed;
        }
        if (Failure is not { } failure)
        {
            return _isOver ? FilesStep.End : FilesStep.NextBlock;
        }
        if (failure.BeginsAgain || !IsFollowedBySearch(failure.Kind) || File + 1 == _files)
        {
            return FilesStep.Failed;
        }
        OpenNext();
        return Step;
    }

    /// <summary>
    /// Whether the reader looks for an event behind the file at which a new read could start. It does so only if the file cannot be used
    /// (ITEM-22).
    /// </summary>
    private static bool IsFollowedBySearch(FailureKind kind) =>
        kind is FailureKind.ChangedOrGone or FailureKind.CannotBeUsed or FailureKind.Damaged;

    private void OpenNext()
    {
        File++;
        Step = FilesStep.OpenFile;
    }

    /// <summary>The search for a new start is over.</summary>
    private void EndWith(long? newStart)
    {
        if (Failure is { } failure)
        {
            Failure = failure with { NewStart = newStart };
        }
        Step = FilesStep.Failed;
    }
}
