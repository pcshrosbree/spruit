using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <content>
/// Finds the event that a checkpoint names. The files either hold it, or have not come as far, or have gone past it. A file that
/// cannot be read can hide which of the three it is. And the files can hold another history of the partition, whose numbers begin
/// again (decision 0097).
/// </content>
internal sealed partial class StartSearch
{
    /// <summary>
    /// An event with a lower number than the checkpoint's shows another history if it is later by more than this, in ticks.
    /// </summary>
    private const long AnotherHistory = 10 * TimeSpan.TicksPerSecond;

    /// <summary>If the files disagree with the checkpoint, its event and theirs.</summary>
    public Mismatch? Mismatch { get; private set; }

    /// <summary>
    /// The gap item for a probable match, which comes before all else. It is to name the first event that comes out, which the search does
    /// not know.
    /// </summary>
    public Gap? Unproven { get; private set; }

    /// <exception cref="CaptureFormatException">A file that can hold the event cannot be read.</exception>
    private void FindCheckpoint(Start.Resume resume)
    {
        if (resume.MergeTime is DateTimeOffset mergeTime)
        {
            state.Resolver.StartAtMergeTime(mergeTime);
        }
        EventPosition wanted = resume.Event.Position;
        bool isOpen = FindLastFileThatBeginsUpTo(files.Count, wanted.SequenceNumber);
        // By its number, this file is where the event should be. If it begins too late for that, it can still hold the event, but
        // otherwise nothing in it counts yet, and neither does a probable match.
        if (isOpen && !CanFollow(Block[0], wanted.SequenceNumber, wanted.EnqueuedTime))
        {
            int index = Next - 1;
            if (Holds(resume.Event))
            {
                GoOnFrom(resume);
                return;
            }
            isOpen = FindLastFileThatBeginsUpTo(index, wanted.SequenceNumber, wanted.EnqueuedTime);
        }
        Met met = new();
        while (isOpen || Next < files.Count)
        {
            bool isFound = false;
            bool isFirst = false;
            try
            {
                CaptureFileReader? file = isOpen ? File : Open(Next);
                isFound = file is not null && GoUpTo(file, resume.Event, met, out isFirst);
            }
            catch (CaptureFormatException damage)
            {
                met.Add(new(FaultGroups.Of(damage.Error), Next - 1, damage));
            }
            isOpen = false;
            if (files[Next - 1].Why is Unavailable why)
            {
                met.Add(new(FaultGroups.Of(why), Next - 1, Error: null));
            }
            if (isFound)
            {
                if (Block[Place].SequenceNumber == wanted.SequenceNumber)
                {
                    GoOnAt(resume, met);
                }
                else
                {
                    GoOnWithout(resume, isFirst, met);
                }
                return;
            }
        }
        GoOnBehind(resume, met);
    }

    /// <summary>
    /// Whether the open file has the event, by an exact match, looked for from the first one of this block on. Nothing else in the file
    /// counts, and no fault. If the event is there, <see cref="Place"/> is its place.
    /// </summary>
    private bool Holds(Reference wanted)
    {
        Met met = new();
        try
        {
            return File is CaptureFileReader file
                && GoUpTo(file, wanted, met, out _)
                && !met.HasFallen
                && IsAtPlace(wanted);
        }
        catch (CaptureFormatException)
        {
            // It is met again if it counts.
            return false;
        }
    }

    /// <summary>
    /// Goes to the first event with the number of the checkpoint's or a later one, from the first one of this block to the end of
    /// the file. False if there is none. If a number does not rise before it, the search is over, but the file still says whether
    /// the files behind it count.
    /// </summary>
    /// <exception cref="CaptureFormatException">A block cannot be read.</exception>
    private bool GoUpTo(CaptureFileReader file, Reference wanted, Met met, out bool isFirst)
    {
        long? last = null;
        do
        {
            for (int place = 0; place < Block.Count; place++)
            {
                long next = Block[place].SequenceNumber;
                if (!met.HasFallen && next <= last)
                {
                    met.HasFallen = true;
                    CaptureFormatException fall = file.Unusable(EventFault.SequenceNumberNotRising, place);
                    met.Add(new(FaultGroups.Of(fall.Error), Next - 1, fall));
                }
                if (next >= wanted.Position.SequenceNumber)
                {
                    Place = place;
                    isFirst = last is null;
                    return true;
                }
                met.AnotherHistory ??= TooLateAfter(wanted, Block[place]);
                last = next;
            }
        } while (file.ReadStored());
        isFirst = false;
        return false;
    }

    /// <summary>This event, which has a lower number than the checkpoint's, if it shows another history.</summary>
    private static Reference? TooLateAfter(Reference wanted, StoredEvent stored) =>
        EventResolver.EnqueuedTimeOf(stored) is DateTimeOffset time
        && time.UtcTicks - wanted.Position.EnqueuedTime.UtcTicks > AnotherHistory
        && stored.Offset.Length > 0
            ? new Reference(new EventPosition(stored.SequenceNumber, time), stored.Offset)
            : null;

    /// <summary>Whether only the offset can differ (decision 0098). Without a usable time or offset, there is no such match.</summary>
    private bool IsProbablyAtPlace(Reference wanted) =>
        PositionAtPlace() == wanted.Position && Block[Place].Offset.Length > 0;

    /// <summary>Whether it is an exact match (ITEM-18).</summary>
    private bool IsAtPlace(Reference wanted) =>
        PositionAtPlace() == wanted.Position
        && string.Equals(Block[Place].Offset, wanted.Offset, StringComparison.Ordinal);

    /// <summary>The files hold an event with the checkpoint's number.</summary>
    /// <exception cref="CaptureFormatException">
    /// A file that can hold the event cannot be read, or the one that is there has no usable time or offset.
    /// </exception>
    private void GoOnAt(Start.Resume resume, Met met)
    {
        if (!met.HasFallen && IsProbablyAtPlace(resume.Event))
        {
            Unproven = IsAtPlace(resume.Event)
                ? null
                : new Gap(GapReason.PositionUnproven, resume.LastKnown, NextFound: null);
            GoOnFrom(resume);
        }
        else if (!EndsAtAFault(met) && File is CaptureFileReader file)
        {
            Disagree(resume, ReferenceAt(file));
        }
    }

    /// <summary>The checkpoint's event is at <see cref="Place"/>.</summary>
    /// <exception cref="CaptureFormatException">It has no usable time or offset, which the search has ruled out.</exception>
    private void GoOnFrom(Start.Resume resume)
    {
        if (!resume.IsDue && File is CaptureFileReader file)
        {
            GoBehind(file);
        }
    }

    /// <summary>The files have gone past the checkpoint's event, and the one at <see cref="Place"/> is the first later one.</summary>
    /// <exception cref="CaptureFormatException">A file that can hold the event cannot be read.</exception>
    private void GoOnWithout(Start.Resume resume, bool isFirst, Met met)
    {
        if (EndsAtAFault(met) || IsAnotherHistory(resume, met))
        {
            return;
        }
        // No number fits between the two events, so none can be missing, whatever the files hold that cannot be read.
        if (isFirst && resume.IsFollowedBy(Block[Place].SequenceNumber))
        {
            return;
        }
        if (met.Fault is null)
        {
            Gap = new Gap(GapReason.FilesPositionMissing, resume.LastKnown, PositionAtPlace());
        }
        else if (GoesPast(met.Fault, resume))
        {
            Gap = new Gap(GapReason.FileUnreadable, resume.LastKnown, PositionAtPlace());
        }
    }

    /// <summary>
    /// The files end without the event or a later one. If all of them can be read, and nothing shows another history, they only
    /// trail.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file that can hold the event cannot be read.</exception>
    private void GoOnBehind(Start.Resume resume, Met met)
    {
        File = null;
        if (
            !EndsAtAFault(met)
            && !IsAnotherHistory(resume, met)
            && met.Fault is not null
            && GoesPast(met.Fault, resume)
        )
        {
            Next = files.Count;
            Gap = new Gap(GapReason.FileUnreadable, resume.LastKnown, NextFound: null);
        }
    }

    /// <summary>Whether the search has met a fault that ends every resume. Then it ends the read.</summary>
    /// <exception cref="CaptureFormatException">The fault, if the bytes of its file are there.</exception>
    private bool EndsAtAFault(Met met)
    {
        if (met.Fault is null or { Group: FaultGroup.CannotBeRead })
        {
            return false;
        }
        EndAt(met.Fault);
        return true;
    }

    /// <summary>Whether the read goes past the files that cannot be read. Otherwise the first one ends it.</summary>
    /// <exception cref="CaptureFormatException">The fault, if the bytes of its file are there.</exception>
    private bool GoesPast(FileFault fault, Start.Resume resume)
    {
        if (!resume.PastUnreadable)
        {
            EndAt(fault);
        }
        return resume.PastUnreadable;
    }

    /// <exception cref="CaptureFormatException">The fault, if the bytes of its file are there.</exception>
    private void EndAt(FileFault fault)
    {
        File = null;
        Next = fault.Index + 1;
        Unavailable = files[fault.Index].Why;
        ThrowIfAny(fault.Error);
    }

    private bool IsAnotherHistory(Start.Resume resume, Met met)
    {
        if (met.AnotherHistory is null)
        {
            return false;
        }
        Disagree(resume, met.AnotherHistory);
        return true;
    }

    /// <summary>
    /// What comes out if the files disagree with the checkpoint: another event under its event's number, or another history.
    /// </summary>
    private void Disagree(Start.Resume resume, Reference found)
    {
        File = null;
        Mismatch = new Mismatch(resume.Event, found);
        Gap = new Gap(GapReason.PositionMismatch, resume.LastKnown, NextFound: null);
    }

    /// <exception cref="CaptureFormatException">If there is one.</exception>
    private static void ThrowIfAny(CaptureFormatException? error)
    {
        if (error is not null)
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }

    /// <summary>What the search has met on its way to the checkpoint's event. If it comes to that event, none of it counts.</summary>
    private sealed class Met
    {
        /// <summary>Of the faults in files that can hold the event, the one that decides.</summary>
        public FileFault? Fault { get; private set; }

        /// <summary>
        /// A number inside a file did not rise. The search is over then, and the files behind it can only give the error.
        /// </summary>
        public bool HasFallen { get; set; }

        /// <summary>The first event that shows another history. One is enough, and its offset can be large.</summary>
        public Reference? AnotherHistory { get; set; }

        /// <summary>To be called in the order of the list.</summary>
        public void Add(FileFault fault) => Fault = FileFault.DecidingBefore(Fault, fault);
    }
}
