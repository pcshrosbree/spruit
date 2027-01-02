using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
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
/// <param name="Unusable">
/// The hub's first event, if its time or its offset can't be used and it isn't the one that the start names. At a start at an event, it lies behind that one. It has a number.
/// </param>
/// <param name="HasThrown">
/// The program's strategy has thrown as it heard of the hub's answer. That ends the read, whatever the caller could go on with. What was found still counts for what is said first (decision 0200).
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct PlaceCheck(
    PlaceOutcome Outcome,
    Reference? Found = null,
    Gap? Gap = null,
    LiveFailure? Failure = null,
    LiveError? Unusable = null,
    bool HasThrown = false
)
{
    /// <summary>At a start at an event: a later one that the hub has shown in its place. If its time can't be used, it is known by its number. Null if there is none.</summary>
    public KnownEvent? Later =>
        Outcome is PlaceOutcome.SomethingLater && Found is { Position: var found } ? new KnownEvent(found)
        : Unusable is { SequenceNumber: { } number } error ? new KnownEvent(number, error.EnqueuedTime)
        : null;
}

/// <summary>The rules for where a live read begins, for a hub alone. They wait for nothing and ask nobody.</summary>
internal static class LivePlace
{
    /// <summary>What to ask the hub for. If the start names an event, that event comes first, so that it shows whether the hub still holds it.</summary>
    /// <exception cref="NotSupportedException">The read can't start there yet.</exception>
    public static HubPlace Of(Start start) =>
        start switch
        {
            Start.Earliest => HubPlace.Beginning,
            Start.Resume resume => HubPlace.At(resume.Event.Position.SequenceNumber),
            Start.AtOffset(var offset, _) => HubPlace.At(offset),
            Start.AfterOffset(var offset, _) => HubPlace.At(offset),
            // The hub's answer says it: see below, and TimeStart.
            Start.Newest or Start.AtNumber or Start.AtTime => HubPlace.Beginning,
            // Each kind of start has its line above, so nothing gets here. The compiler can't see that, and a new kind would get here first.
            _ => throw new NotSupportedException("A live read can't start there yet."),
        };

    /// <summary>
    /// What to ask the hub for once it has said how far the partition goes. The hub refuses a number that it has not given yet. So a read that begins behind the newest event
    /// opens at that event, and passes over what comes before its own number. If the hub still has the newest event, it then shows that its numbers are the same as before.
    /// </summary>
    /// <param name="number">The number at which the read starts.</param>
    /// <param name="range">The hub's answer. Null if the partition never had an event.</param>
    public static HubPlace Of(long number, PartitionRange? range) =>
        range is null || number == 0 ? HubPlace.Beginning
        : number > range.NewestNumber ? HubPlace.At(range.NewestNumber)
        : HubPlace.After(number - 1);

    /// <summary>
    /// The number at which a start at the newest event begins: the one behind it, or 0 if there never was one. From then on it is a start at that number, so events that
    /// go before the first one comes are noticed in the same way.
    /// </summary>
    /// <param name="range">The hub's answer. Null if the partition never had an event.</param>
    /// <returns>The number. Null if the newest event has the highest one that there is.</returns>
    public static long? Behind(PartitionRange? range) =>
        range is null ? 0
        : range.NewestNumber < long.MaxValue ? range.NewestNumber + 1
        : null;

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
    public static PlaceCheck Check(Start start, Reference first) =>
        start switch
        {
            Start.Resume resume => Check(resume, first),
            Start.AtOffset(var offset, var number) => Check(offset, number, first),
            Start.AfterOffset(var offset, var number) => Check(offset, number, first),
            _ => new PlaceCheck(PlaceOutcome.Passed, first),
        };

    /// <summary>
    /// The hub's first event ends the read, since one of its fields can't be used. If its number shows all the same that the hub begins behind the event that the
    /// start names, that is said first (ITEM-22). At a start at an offset, it ends the read only if it can be the event.
    /// </summary>
    /// <param name="start">The start.</param>
    /// <param name="error">What is wrong with the event.</param>
    /// <param name="offset">Its offset. Null if that can't be used.</param>
    public static PlaceCheck CheckFaulty(Start start, LiveError error, string? offset)
    {
        PlaceCheck? another = start switch
        {
            Start.AtOffset(var at, var its) => CheckFaulty(at, its, error, offset),
            Start.AfterOffset(var after, var its) => CheckFaulty(after, its, error, offset),
            _ => null,
        };
        if (another is { } check)
        {
            return check;
        }
        LiveFailure failure = LiveFailure.Of(error);
        if (start is not Start.Resume resume || !(error.SequenceNumber > resume.Event.Position.SequenceNumber))
        {
            return new PlaceCheck(PlaceOutcome.Failed, Failure: failure);
        }
        EventPosition? found = error is { SequenceNumber: { } number, EnqueuedTime: { } time }
            ? new EventPosition(number, time)
            : null;
        Gap gap = new(GapReason.LivePositionMissing, resume.LastKnown, found);
        return new PlaceCheck(PlaceOutcome.Failed, Gap: gap, Failure: failure, Unusable: error);
    }

    /// <summary>
    /// Says that the hub's first event isn't the one, although something in it can't be used: it has another offset, or another number than the start names. Without a number, nobody could remember it, and
    /// the read could go past it without a sign. So it ends the read then.
    /// </summary>
    /// <returns>Null if it can be the one, and if it has no number.</returns>
    private static PlaceCheck? CheckFaulty(string wanted, long? number, LiveError error, string? offset)
    {
        bool hasOffset = string.Equals(offset, wanted, StringComparison.Ordinal);
        return error.SequenceNumber is { } its && ((offset is not null && !hasOffset) || (number ?? its) != its)
            ? new PlaceCheck(
                PlaceOutcome.Failed,
                Failure: LiveFailure.NotFound(OffsetAnswer.AnotherEvent, hasOffset ? its : null),
                Unusable: error
            )
            : null;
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
                Failure: LiveFailure.NotFound(
                    OffsetAnswer.AnotherEvent,
                    hasOffset ? first.Position.SequenceNumber : null
                )
            );
    }

    private static PlaceCheck Check(Start.Resume resume, Reference first)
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
        return string.Equals(first.Offset, resume.Event.Offset, StringComparison.Ordinal)
            ? new PlaceCheck(PlaceOutcome.Passed, first)
            : new PlaceCheck(
                PlaceOutcome.ProbablyPassed,
                first,
                // A later event doesn't count for it. Else the item would hang on how the hub divides its deliveries.
                new Gap(GapReason.PositionUnproven, resume.LastKnown, resume.IsDue ? found : null)
            );
    }
}
