using System.Runtime.InteropServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Finds the event at which a read starts (ITEM-19). For one search. That for the event of a checkpoint is in a file of its own.
/// </summary>
/// <remarks>
/// It goes by the events as they are stored, since a fault in one before the start does no harm, unless it is one that the
/// search has to judge. The event that is due is judged in full by the caller, like every one behind it.
/// </remarks>
/// <param name="files">The files, in the order of their windows.</param>
/// <param name="limits">The limits for each file.</param>
/// <param name="state">The state of the read, which the search uses for one file at a time.</param>
internal sealed partial class StartSearch(IReadOnlyList<ListedFile> files, CaptureLimits limits, ReadState state)
{
    /// <summary>
    /// The place in the list of the file behind the one that was opened last, or could not be. After an exception, or with
    /// <see cref="Unavailable"/>, that one is at fault.
    /// </summary>
    public int Next { get; private set; }

    /// <summary>
    /// The file with the event at which the read starts, open at its block, or null if no event in the list is due.
    /// </summary>
    public CaptureFileReader? File { get; private set; }

    /// <summary>The place of that event in the block. It can be behind the last one.</summary>
    public int Place { get; private set; }

    /// <summary>A gap that comes before the event, or alone.</summary>
    public Gap? Gap { get; private set; }

    /// <summary>Why a file that the start needs cannot be had.</summary>
    public Unavailable? Unavailable { get; private set; }

    /// <summary>If the offset was not found, the first files that could not be read to their end.</summary>
    public List<string>? Unread { get; private set; }

    /// <summary>How many files those were in all.</summary>
    public int UnreadCount { get; private set; }

    /// <summary>The number of the first event that has the offset, and not the number that the start asks for.</summary>
    public long? OtherNumber { get; private set; }

    /// <summary>The event right behind which the read starts: the last one of the files, or the one with the offset. Null if there is none.</summary>
    public EventFields? Behind { get; private set; }

    /// <summary>At the newest event: no event is in the files. So each of them could be read.</summary>
    public bool HasNoEvent { get; private set; }

    /// <summary>The events of the open file's block, as stored.</summary>
    private List<StoredEvent> Block => state.Stored.Events;

    /// <summary>Looks for the start.</summary>
    /// <exception cref="CaptureFormatException">A file that the start needs cannot be read.</exception>
    public void Find(Start start)
    {
        switch (start)
        {
            case Start.Newest:
                FindEnd();
                break;
            case Start.AtNumber(long number):
                FindNumber(number);
                break;
            case Start.AtTime(DateTimeOffset time):
                // The files are read from the first one on: enqueued times can go backwards, so no later file rules out an
                // earlier one.
                _ = GoToNextBlock() && GoTo(new FromTime(time));
                break;
            case Start.AtOffset(string offset, var number):
                _ = FindOffset(offset, number);
                break;
            case Start.AfterOffset(string offset, var number):
                if (FindOffset(offset, number) is CaptureFileReader file)
                {
                    GoBehind(file);
                }
                break;
            case Start.Resume resume:
                FindCheckpoint(resume);
                break;
            default:
                // From the earliest event, there is nothing to look for.
                break;
        }
    }

    /// <exception cref="CaptureFormatException">A file that the start needs cannot be read.</exception>
    private void FindNumber(long number)
    {
        // A file that begins with that number or a lower one shows that the start is not before the earliest event.
        bool isBeforeAll = !FindLastFileThatBeginsUpTo(files.Count, number);
        if (isBeforeAll && !GoToNextBlock())
        {
            return;
        }
        if (GoTo(new FromNumber(number)) && isBeforeAll)
        {
            Gap = new Gap(GapReason.StartUnavailable, LastKnown: null, PositionAtPlace(), number);
        }
    }

    /// <summary>
    /// Looks for the last event that can be read, and for faults behind it. No file before the one with that event is needed.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file that the start needs cannot be read.</exception>
    private void FindEnd()
    {
        FileFault? decides = null;
        EventFields? last = null;
        for (int index = files.Count - 1; index >= 0 && last is null; index--)
        {
            try
            {
                if (Open(index) is not CaptureFileReader file)
                {
                    decides = FileFault.Deciding(decides, new(FaultGroups.Of(files[index].Why), index, Error: null));
                    continue;
                }
                while (file.ReadStored())
                {
                    last = Block.Count > 0 ? FieldsOf(Block[^1]) : last;
                }
            }
            catch (CaptureFormatException fault)
            {
                decides = FileFault.Deciding(decides, new(FaultGroups.Of(fault.Error), index, fault));
            }
        }
        File = null;
        Next = files.Count;
        if (decides is null)
        {
            (Behind, HasNoEvent) = (last, last is null);
            return;
        }
        if (decides.Group is FaultGroup.CannotBeRead)
        {
            // The end of the files is unknown, and so is every event before the next one.
            Gap = new Gap(GapReason.FileUnreadable, LastKnown: null, NextFound: null);
            return;
        }
        Next = decides.Index + 1;
        Unavailable = files[decides.Index].Why;
        ThrowIfAny(decides.Error);
    }

    /// <summary>
    /// Goes to the event with exactly this offset, and with this number if one is given. Gives its file. Nothing else of the events before it
    /// counts, and a file that cannot be read does not end the search. Null if it was not found: <see cref="Unread"/>.
    /// </summary>
    private CaptureFileReader? FindOffset(string offset, long? number)
    {
        List<string> unread = [];
        for (int index = 0; index < files.Count; index++)
        {
            bool isRead = false;
            try
            {
                if (Open(index) is CaptureFileReader file)
                {
                    while (file.ReadStored())
                    {
                        if (GoToOffset(offset, number))
                        {
                            return file;
                        }
                    }
                    isRead = true;
                }
            }
            catch (CaptureFormatException)
            {
                // The event can be in a later file.
            }
            if (!isRead)
            {
                UnreadCount++;
                if (unread.Count < FilesFailure.MostUnreadFiles)
                {
                    unread.Add(files[index].Name);
                }
            }
        }
        File = null;
        Unread = unread;
        return null;
    }

    private bool GoToOffset(string offset, long? number)
    {
        for (int place = 0; place < Block.Count; place++)
        {
            if (!string.Equals(Block[place].Offset, offset, StringComparison.Ordinal))
            {
                continue;
            }
            long found = Block[place].SequenceNumber;
            if (number is null || number == found)
            {
                Place = place;
                return true;
            }
            // It counts also if a later block of this file is damaged.
            OtherNumber ??= found;
        }
        return false;
    }

    /// <summary>Starts behind the event at <see cref="Place"/>, with which the next one is compared.</summary>
    /// <exception cref="CaptureFormatException">It has no usable time or offset.</exception>
    private void GoBehind(CaptureFileReader file)
    {
        state.Resolver.GoOnAfter(ReferenceAt(file).Position);
        Behind = FieldsOf(Block[Place]);
        Place++;
    }

    private static EventFields FieldsOf(StoredEvent one) =>
        new(one.SequenceNumber, EventResolver.EnqueuedTimeOf(one), one.Offset);

    /// <summary>The event at <see cref="Place"/>, which the read is to name.</summary>
    /// <exception cref="CaptureFormatException">It has no usable time or offset.</exception>
    private Reference ReferenceAt(CaptureFileReader file)
    {
        if (PositionAtPlace() is not EventPosition position)
        {
            throw file.Unusable(EventFault.EnqueuedTimeUnusable, Place);
        }
        string offset = Block[Place].Offset;
        return offset.Length > 0
            ? new Reference(position, offset)
            : throw file.Unusable(EventFault.OffsetUnusable, Place);
    }

    /// <summary>Where the event at <see cref="Place"/> is, or null if its time cannot be used.</summary>
    private EventPosition? PositionAtPlace() =>
        EventResolver.EnqueuedTimeOf(Block[Place]) is DateTimeOffset time
            ? new EventPosition(Block[Place].SequenceNumber, time)
            : null;

    /// <summary>
    /// Opens the last file that begins up to this number and time, at the block of its first event. It rules out every file before
    /// it. A fault in a file does not count here: if the file is needed, the read meets it again. False if there is no such file.
    /// Then the search is at the first one.
    /// </summary>
    /// <param name="among">So many files from the first one on are looked at.</param>
    /// <param name="number">The first event has this number or a lower one.</param>
    /// <param name="time">It is not later than this, if that is given.</param>
    private bool FindLastFileThatBeginsUpTo(int among, long number, DateTimeOffset? time = null)
    {
        for (int index = among - 1; index >= 0; index--)
        {
            try
            {
                CaptureFileReader? file = Open(index);
                while (file is not null && file.ReadStored())
                {
                    if (Block.Count == 0)
                    {
                        continue;
                    }
                    if (CanFollow(Block[0], number, time))
                    {
                        return true;
                    }
                    break;
                }
            }
            catch (CaptureFormatException)
            {
                // It is met again if it counts.
            }
        }
        File = null;
        Next = 0;
        return false;
    }

    /// <summary>
    /// Whether an event with this number and time can come after <paramref name="first"/>. One without a usable time counts by its
    /// number alone.
    /// </summary>
    private static bool CanFollow(StoredEvent first, long number, DateTimeOffset? time) =>
        first.SequenceNumber <= number
        && (time is null || EventResolver.EnqueuedTimeOf(first) is not DateTimeOffset begins || begins <= time);

    /// <summary>
    /// Goes forward to the first event that is due, from the first one of this block to the end of the list. In each file, the
    /// numbers have to rise. False if no event is due, or if a file on the way cannot be had: <see cref="Unavailable"/>.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read up to there, or has an event that cannot be judged.</exception>
    private bool GoTo<TCondition>(TCondition condition)
        where TCondition : struct, ICondition
    {
        do
        {
            if (File is CaptureFileReader file && GoToInFile(file, condition))
            {
                return true;
            }
        } while (GoToNextBlock());
        return false;
    }

    /// <summary>The same up to the end of this file.</summary>
    /// <exception cref="CaptureFormatException">The file cannot be read up to there, or has an event that cannot be judged.</exception>
    private bool GoToInFile<TCondition>(CaptureFileReader file, TCondition condition)
        where TCondition : struct, ICondition
    {
        long? last = null;
        do
        {
            if (GoToInBlock(file, condition, ref last))
            {
                return true;
            }
        } while (file.ReadStored());
        return false;
    }

    /// <summary>
    /// The same up to the end of this block. <paramref name="last"/> is the number of the event before it in the file, and then
    /// that of its last one.
    /// </summary>
    /// <exception cref="CaptureFormatException">An event cannot be judged.</exception>
    private bool GoToInBlock<TCondition>(CaptureFileReader file, TCondition condition, ref long? last)
        where TCondition : struct, ICondition
    {
        for (int place = 0; place < Block.Count; place++)
        {
            StoredEvent stored = Block[place];
            bool isDue = false;
            EventFault? fault =
                stored.SequenceNumber <= last ? EventFault.SequenceNumberNotRising : condition.Judge(stored, out isDue);
            if (fault is EventFault found)
            {
                file.ThrowUnusable(found, place);
            }
            if (isDue)
            {
                Place = place;
                return true;
            }
            last = stored.SequenceNumber;
        }
        return false;
    }

    /// <summary>
    /// Goes to the first block of the next file that has one. False at the end of the list, or if a file on the way cannot be
    /// had: <see cref="Unavailable"/>.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read up to there.</exception>
    private bool GoToNextBlock()
    {
        while (Next < files.Count)
        {
            if (Open(Next) is not CaptureFileReader file)
            {
                Unavailable = files[Next - 1].Why;
                return false;
            }
            if (file.ReadStored())
            {
                return true;
            }
        }
        File = null;
        return false;
    }

    /// <summary>Opens a file of the list. No block of it has been read. Null if it cannot be had.</summary>
    /// <exception cref="CaptureFormatException">Its header cannot be read.</exception>
    private CaptureFileReader? Open(int index)
    {
        File = null;
        // Otherwise the events of the file before would pass for this one's.
        state.Stored.Clear(0);
        Next = index + 1;
        File = files[index].Open(limits, state);
        return File;
    }

    /// <summary>A file that cannot be read, or not to its end.</summary>
    /// <param name="Group">What that means for the start.</param>
    /// <param name="Index">The place of the file in the list.</param>
    /// <param name="Error">What is wrong with its bytes, or null if they cannot be had.</param>
    private sealed record FileFault(FaultGroup Group, int Index, CaptureFormatException? Error)
    {
        /// <summary>
        /// The one of the two that decides, in a search from the last file backwards. The other is let go of, since the list can
        /// have any number of such files. Within a group, that is the first file of the list, and the search meets it last.
        /// </summary>
        public static FileFault Deciding(FileFault? known, FileFault next) =>
            known is null || next.Group <= known.Group ? next : known;

        /// <summary>The same in a search forward, which meets the first file of the list first.</summary>
        public static FileFault DecidingBefore(FileFault? known, FileFault next) =>
            known is null || next.Group < known.Group ? next : known;
    }

    /// <summary>Which event is due.</summary>
    private interface ICondition
    {
        /// <summary>Whether this event is due, or what is wrong with it.</summary>
        public EventFault? Judge(StoredEvent stored, out bool isDue);
    }

    /// <summary>The number alone counts.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct FromNumber(long number) : ICondition
    {
        public EventFault? Judge(StoredEvent stored, out bool isDue)
        {
            isDue = stored.SequenceNumber >= number;
            return null;
        }
    }

    /// <summary>
    /// The time counts too. The rule rounds the start up to a whole millisecond. That changes nothing here, since every enqueued
    /// time is one.
    /// </summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct FromTime(DateTimeOffset start) : ICondition
    {
        public EventFault? Judge(StoredEvent stored, out bool isDue)
        {
            DateTimeOffset? time = EventResolver.EnqueuedTimeOf(stored);
            isDue = time >= start;
            return time is null ? EventFault.EnqueuedTimeUnusable : null;
        }
    }
}
