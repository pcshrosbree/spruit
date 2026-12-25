using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>An event that stops the read. It says where the event is, and nothing of its contents.</summary>
/// <param name="Fault">What is wrong with it.</param>
/// <param name="Place">The event's place in its block, from 0.</param>
/// <param name="SequenceNumber">The event's sequence number.</param>
/// <param name="EnqueuedTime">Its time, if the check came that far and found it usable.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EventError(
    EventFault Fault,
    int Place,
    long SequenceNumber,
    DateTimeOffset? EnqueuedTime = null
)
{
    /// <summary>Where the event is, or null if its time cannot be used.</summary>
    public EventPosition? Position =>
        EnqueuedTime is DateTimeOffset time ? new EventPosition(SequenceNumber, time) : null;
}
