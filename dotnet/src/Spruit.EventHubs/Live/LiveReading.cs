using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Live;

/// <summary>Why a message ends the read.</summary>
internal enum LiveFault
{
    /// <summary><c>x-opt-sequence-number</c> is missing, repeated or not a <c>long</c> (EVENT-5).</summary>
    SequenceNumberUnusable,

    /// <summary><c>x-opt-enqueued-time</c> is missing, repeated, not a <c>timestamp</c>, or outside the years 1 to 9999 (EVENT-4).</summary>
    EnqueuedTimeUnusable,

    /// <summary><c>x-opt-offset</c> is missing, repeated, empty or not a string (EVENT-5).</summary>
    OffsetUnusable,

    /// <summary>The sequence number is not greater than that of the event before it.</summary>
    SequenceNumberNotRising,
}

/// <summary>A message that ends the read. It has nothing of the message's contents but what says which event it is.</summary>
/// <param name="Fault">What is wrong with it.</param>
/// <param name="SequenceNumber">The event's number, if it can be used.</param>
/// <param name="EnqueuedTime">The event's time, if it can be used.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct LiveError(LiveFault Fault, long? SequenceNumber, DateTimeOffset? EnqueuedTime);

/// <summary>An event whose message cannot be read. A gap item comes in its place.</summary>
/// <param name="Position">The event's number and time.</param>
/// <param name="Offset">Its offset, which counts in comparisons like that of any event.</param>
/// <param name="Why">What is wrong with the message.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct UnreadableEvent(EventPosition Position, string Offset, MessageError Why);

/// <summary>What came of one message. One of the three is there.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct LiveReading
{
    /// <summary>The message is this event.</summary>
    public LiveReading(EventHubsEvent found) => Event = found;

    /// <summary>The message cannot be read, but says which event it is.</summary>
    public LiveReading(UnreadableEvent unreadable) => Unreadable = unreadable;

    /// <summary>The read cannot go on.</summary>
    /// <param name="error">Why.</param>
    /// <param name="offset">The event's offset. Null if it can't be used.</param>
    public LiveReading(LiveError error, string? offset) => (Error, OffsetAtFault) = (error, offset);

    /// <summary>The event, or null.</summary>
    public EventHubsEvent? Event { get; }

    /// <summary>The event that cannot be read, or null.</summary>
    public UnreadableEvent? Unreadable { get; }

    /// <summary>Why the read ends, or null.</summary>
    public LiveError? Error { get; }

    /// <summary>
    /// With <see cref="Error"/>: the event's offset, if it can be used. It says whether this is the event that a start at an offset looks for. It is any text from outside, so the error itself doesn't have it.
    /// </summary>
    public string? OffsetAtFault { get; }
}
