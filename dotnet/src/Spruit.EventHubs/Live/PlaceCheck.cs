using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>What came of looking for the place at the hub (ITEM-18, ITEM-19).</summary>
internal enum PlaceOutcome
{
    /// <summary>The hub has not answered yet. That decides nothing, and the question can be put again.</summary>
    NoAnswer,

    /// <summary>The hub holds the event, or the start has none to look for.</summary>
    Passed,

    /// <summary>The hub holds an event with the same number and time, and another offset. It is probably the same one, and a gap item says so.</summary>
    ProbablyPassed,

    /// <summary>The hub does not hold the event, and begins with a later one.</summary>
    SomethingLater,

    /// <summary>The hub holds another event under this number.</summary>
    AnotherEvent,

    /// <summary>The hub refused the place, the receiver did not open or ended, or what came can't be used. It never counts as passed.</summary>
    Failed,
}

/// <summary>What came of the look, before anything of the read has been given out.</summary>
/// <param name="Outcome">What came of it.</param>
/// <param name="Found">The hub's first event, if one was compared.</param>
/// <param name="Gap">The gap item that is due if the read goes on, or before it ends. Null if there is none.</param>
/// <param name="Failure">Why the read can't go on here. Null if it can.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct PlaceCheck(
    PlaceOutcome Outcome,
    Reference? Found = null,
    Gap? Gap = null,
    LiveFailure? Failure = null
);

/// <summary>The rules for where a live read begins, for a hub alone. They wait for nothing and ask nobody.</summary>
internal static class LivePlace
{
    /// <summary>What to ask the hub for. If the start names an event, that event comes first, so that it shows whether the hub still holds it.</summary>
    /// <exception cref="NotSupportedException">The start needs the hub's answer how far the partition goes, and nothing asks for that yet.</exception>
    public static HubPlace Of(Start start) =>
        start switch
        {
            Start.Earliest => HubPlace.Beginning,
            Start.Resume resume => HubPlace.At(resume.Event.Position.SequenceNumber),
            Start.AtOffset(var offset, _) => HubPlace.At(offset),
            Start.AfterOffset(var offset, _) => HubPlace.At(offset),
            _ => throw new NotSupportedException("A live read can't start there yet."),
        };

    /// <summary>The event that the program has had last, before the read has given one. Null if it has had none.</summary>
    public static EventPosition? LastHad(Start start) =>
        // An event that the program has not had gives no merge time.
        start is Start.Resume { IsDue: false, MergeTime: not null, Event: var last }
            ? last.Position
            : null;

    /// <summary>Whether the event that the start names stays out of the stream, once the hub has shown it.</summary>
    public static bool IsBehind(Start start) => start is Start.Resume { IsDue: false } or Start.AfterOffset;

    /// <summary>Compares the hub's first event with the one that the start names.</summary>
    /// <param name="start">The start.</param>
    /// <param name="first">The hub's first event. It counts also if the rest of its message can't be read.</param>
    /// <param name="next">The position of the event behind it, if that is in hand.</param>
    public static PlaceCheck Check(Start start, Reference first, EventPosition? next) =>
        start switch
        {
            Start.Resume resume => Check(resume, first, next),
            Start.AtOffset(var offset, var number) => Check(offset, number, first),
            Start.AfterOffset(var offset, var number) => Check(offset, number, first),
            _ => new PlaceCheck(PlaceOutcome.Passed, first),
        };

    /// <summary>
    /// The hub's first event ends the read, since one of its fields can't be used. If its number shows all the same that the hub begins behind the event that the
    /// start names, that is said first (ITEM-22).
    /// </summary>
    public static PlaceCheck CheckFaulty(Start start, LiveError error)
    {
        LiveFailure failure = LiveFailure.Of(error);
        if (start is not Start.Resume resume || !(error.SequenceNumber > resume.Event.Position.SequenceNumber))
        {
            return new PlaceCheck(PlaceOutcome.Failed, Failure: failure);
        }
        EventPosition? found = error is { SequenceNumber: { } number, EnqueuedTime: { } time }
            ? new EventPosition(number, time)
            : null;
        Gap gap = new(GapReason.LivePositionMissing, resume.LastKnown, found);
        return new PlaceCheck(PlaceOutcome.Failed, Gap: gap, Failure: failure);
    }

    private static PlaceCheck Check(string offset, long? number, Reference first)
    {
        bool hasOffset = string.Equals(first.Offset, offset, StringComparison.Ordinal);
        bool hasNumber = number is null || number == first.Position.SequenceNumber;
        return hasOffset && hasNumber
            ? new PlaceCheck(PlaceOutcome.Passed, first)
            : new PlaceCheck(
                PlaceOutcome.Failed,
                first,
                Failure: LiveFailure.OffsetNotFound(hasOffset ? first.Position.SequenceNumber : null)
            );
    }

    private static PlaceCheck Check(Start.Resume resume, Reference first, EventPosition? next)
    {
        EventPosition wanted = resume.Event.Position;
        EventPosition found = first.Position;
        if (found.SequenceNumber < wanted.SequenceNumber)
        {
            // The hub was asked for this number or a greater one.
            LiveError falls = new(LiveFault.SequenceNumberNotRising, found.SequenceNumber, found.EnqueuedTime);
            return new PlaceCheck(PlaceOutcome.Failed, first, Failure: LiveFailure.Of(falls));
        }
        if (found.SequenceNumber > wanted.SequenceNumber)
        {
            return new PlaceCheck(
                PlaceOutcome.SomethingLater,
                first,
                new Gap(GapReason.LivePositionMissing, resume.LastKnown, found)
            );
        }
        // Whole milliseconds: a checkpoint can hold a finer time (ITEM-18, "A probable match").
        if (found.EnqueuedTime.ToUnixTimeMilliseconds() != wanted.EnqueuedTime.ToUnixTimeMilliseconds())
        {
            return new PlaceCheck(
                PlaceOutcome.AnotherEvent,
                first,
                new Gap(GapReason.PositionMismatch, resume.LastKnown, NextFound: null),
                LiveFailure.Of(new Mismatch(resume.Event, first))
            );
        }
        // One that does not come behind it ends the read, and is no event to go on with.
        EventPosition? behind = next?.SequenceNumber > found.SequenceNumber ? next : null;
        return string.Equals(first.Offset, resume.Event.Offset, StringComparison.Ordinal)
            ? new PlaceCheck(PlaceOutcome.Passed, first)
            : new PlaceCheck(
                PlaceOutcome.ProbablyPassed,
                first,
                new Gap(GapReason.PositionUnproven, resume.LastKnown, resume.IsDue ? found : behind)
            );
    }
}
