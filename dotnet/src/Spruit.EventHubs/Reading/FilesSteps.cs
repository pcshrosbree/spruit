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

    /// <summary>Nothing. The program gets the first <see cref="FilesSteps{TError}.Count"/> events of the block that was told last.</summary>
    GiveEvents,

    /// <summary>Nothing. The read is at the end of the list.</summary>
    End,

    /// <summary>Nothing. The read has ended with <see cref="FilesSteps{TError}.Failure"/>.</summary>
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
/// asks nobody and has no clock. It starts at the earliest event.
/// </summary>
/// <remarks>
/// While something waits to be given, it asks for nothing. So no error overtakes an event, and whoever drives it can leave off whenever it
/// asks. It knows how many files there are, and of an event the three fields that say where it is.
/// </remarks>
/// <typeparam name="TError">What is known of a failure. It is only carried.</typeparam>
/// <param name="files">How many files the list has.</param>
internal sealed class FilesSteps<TError>(int files)
    where TError : class
{
    /// <summary>The event with which the next one is compared.</summary>
    private EventPosition? _last;

    /// <summary>The greatest enqueued time so far (MERGE-2).</summary>
    private DateTimeOffset? _greatest;

    /// <summary>No event of the open file has been told yet.</summary>
    private bool _isFirst;
    private Gap? _gap;

    /// <summary>What to do now. It changes only when something is told.</summary>
    public FilesStep Step { get; private set; } = files == 0 ? FilesStep.End : FilesStep.OpenFile;

    /// <summary>The place in the list of the file that is open or is to be opened.</summary>
    public int File { get; private set; }

    /// <summary>The gap item to give.</summary>
    public Gap Gap => _gap.GetValueOrDefault();

    /// <summary>How many events of the block are to be given, from its first one on.</summary>
    public int Count { get; private set; }

    /// <summary>The greatest enqueued time before these events, or null if they are the first.</summary>
    public DateTimeOffset? GreatestBefore { get; private set; }

    /// <summary>
    /// What ends the read. It is there as soon as it is known. If a file or a block is asked for after that, the search for a new start needs it.
    /// </summary>
    public FilesFault<TError>? Failure { get; private set; }

    /// <summary>The file is open: its header has been read.</summary>
    public void Opened()
    {
        if (IsAsked(Step is FilesStep.OpenFile))
        {
            _isFirst = true;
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
        Judge(events, block);
        Step = WhatWaits();
    }

    /// <summary>The file has no more blocks.</summary>
    public void EndOfFile()
    {
        if (!IsAsked(Step is FilesStep.NextBlock))
        {
            return;
        }
        if (File + 1 < files)
        {
            OpenNext();
        }
        else if (Failure is null)
        {
            Step = FilesStep.End;
        }
        else
        {
            EndWith(newStart: null);
        }
    }

    /// <summary>The file cannot be opened, or its next block cannot be read.</summary>
    /// <param name="kind">Why.</param>
    /// <param name="error">What is known of it.</param>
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
        Failure = new FilesFault<TError>(File, kind, error, Event: null);
        Step = WhatWaits();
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
            _gap = null;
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
    private void Judge<TEvents>(TEvents events, long block)
        where TEvents : struct, IBlockEvents
    {
        // Only from one file to the next. Within a file, a step is no gap.
        EventPosition? before = _isFirst ? _last : null;
        _isFirst = false;
        _gap = GapBetween(before, events[0]);
        GreatestBefore = _greatest;
        for (int place = 0; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (found.FaultBehind(_last?.SequenceNumber) is EventFault fault)
            {
                bool beginsAgain = place == 0 && BeginsAgain(before, found);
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
        if (_gap is not null)
        {
            return FilesStep.GiveGap;
        }
        if (Count > 0)
        {
            return FilesStep.GiveEvents;
        }
        if (Failure is not { } failure)
        {
            return FilesStep.NextBlock;
        }
        if (failure.BeginsAgain || !IsFollowedBySearch(failure.Kind) || File + 1 == files)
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
