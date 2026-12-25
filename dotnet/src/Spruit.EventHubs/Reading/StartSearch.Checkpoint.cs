using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <content>
/// Finds the event that a checkpoint names. The files either hold it, or have not come as far, or have gone past it. A file that
/// cannot be read can hide which of the three it is.
/// </content>
internal sealed partial class StartSearch
{
    /// <summary>If the files hold another event under the number of the checkpoint's, both of them.</summary>
    public Mismatch? Mismatch { get; private set; }

    /// <exception cref="CaptureFormatException">A file that can hold the event cannot be read.</exception>
    private void FindCheckpoint(Start.Resume resume)
    {
        if (resume.MergeTime is DateTimeOffset mergeTime)
        {
            state.Resolver.StartAtMergeTime(mergeTime);
        }
        long number = resume.Event.Position.SequenceNumber;
        // Of the faults in files that can hold the event, the one that decides.
        FileFault? decides = null;
        bool isOpen = FindLastFileThatBeginsUpTo(number);
        while (isOpen || Next < files.Count)
        {
            CaptureFormatException? fault = null;
            bool isFound = false;
            bool isFirst = false;
            try
            {
                CaptureFileReader? file = isOpen ? File : Open(Next);
                isFound = file is not null && GoUpTo(file, number, ref fault, out isFirst);
            }
            catch (CaptureFormatException damage)
            {
                // A number before it that does not rise comes first in the file.
                fault ??= damage;
            }
            isOpen = false;
            if (isFound && Block[Place].SequenceNumber == number)
            {
                // The event is not in another file, so a fault of one does not count.
                ThrowIfAny(fault);
                GoOnFrom(resume);
                return;
            }
            int index = Next - 1;
            if (fault is not null)
            {
                decides = FileFault.DecidingBefore(decides, new(FaultGroups.Of(fault.Error), index, fault));
            }
            else if (files[index].Why is Unavailable why)
            {
                decides = FileFault.DecidingBefore(decides, new(FaultGroups.Of(why), index, Error: null));
            }
            if (isFound)
            {
                GoOnWithout(resume, isFirst, decides);
                return;
            }
        }
        // The files end without the event or a later one. If all of them can be read, they only trail.
        File = null;
        if (decides is not null && GoPast(decides, resume))
        {
            Next = files.Count;
            Gap = new Gap(GapReason.FileUnreadable, resume.LastKnown, NextFound: null);
        }
    }

    /// <summary>
    /// Goes to the first event with this number or a later one, from the first one of this block to the end of the file. False if
    /// there is none. The first number that does not rise goes into <paramref name="fall"/>, and the search goes on: if the
    /// event comes behind it, no other file can hold it.
    /// </summary>
    /// <exception cref="CaptureFormatException">A block cannot be read.</exception>
    private bool GoUpTo(CaptureFileReader file, long number, ref CaptureFormatException? fall, out bool isFirst)
    {
        long? last = null;
        do
        {
            for (int place = 0; place < Block.Count; place++)
            {
                long next = Block[place].SequenceNumber;
                if (fall is null && next <= last)
                {
                    fall = file.Unusable(EventFault.SequenceNumberNotRising, place);
                }
                if (next >= number)
                {
                    Place = place;
                    isFirst = last is null;
                    return true;
                }
                last = next;
            }
        } while (file.ReadStored());
        isFirst = false;
        return false;
    }

    /// <summary>The files hold an event with the checkpoint's number.</summary>
    /// <exception cref="CaptureFormatException">It has no usable time or offset.</exception>
    private void GoOnFrom(Start.Resume resume)
    {
        if (File is not CaptureFileReader file)
        {
            return;
        }
        Reference found = ReferenceAt(file);
        if (found != resume.Event)
        {
            File = null;
            Mismatch = new Mismatch(resume.Event, found);
            Gap = new Gap(GapReason.PositionMismatch, resume.LastKnown, NextFound: null);
        }
        else if (!resume.IsDue)
        {
            GoBehind(file);
        }
    }

    /// <summary>The files have gone past the checkpoint's event, and the one at <see cref="Place"/> is the first later one.</summary>
    /// <exception cref="CaptureFormatException">A file that can hold the event cannot be read.</exception>
    private void GoOnWithout(Start.Resume resume, bool isFirst, FileFault? decides)
    {
        bool isFollowed = resume.IsFollowedBy(Block[Place].SequenceNumber);
        if (decides is null)
        {
            if (!isFollowed || !isFirst)
            {
                Gap = new Gap(GapReason.FilesPositionMissing, resume.LastKnown, PositionAtPlace());
            }
            return;
        }
        // The next number shows that nothing came after the event in a file that cannot be read. This is the last group, so if it
        // decides, no file has another fault.
        if (isFollowed && decides.Group is FaultGroup.CannotBeRead)
        {
            return;
        }
        if (GoPast(decides, resume))
        {
            Gap = new Gap(GapReason.FileUnreadable, resume.LastKnown, PositionAtPlace());
        }
    }

    /// <summary>
    /// Whether the read goes past the files that cannot be read, of whose faults this one decides. Otherwise it ends the read.
    /// </summary>
    /// <exception cref="CaptureFormatException">The fault, if the bytes of its file are there.</exception>
    private bool GoPast(FileFault decides, Start.Resume resume)
    {
        if (decides.Group is FaultGroup.CannotBeRead && resume.PastUnreadable)
        {
            return true;
        }
        File = null;
        Next = decides.Index + 1;
        Unavailable = files[decides.Index].Why;
        ThrowIfAny(decides.Error);
        return false;
    }

    /// <exception cref="CaptureFormatException">If there is one.</exception>
    private static void ThrowIfAny(CaptureFormatException? error)
    {
        if (error is not null)
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }
}
