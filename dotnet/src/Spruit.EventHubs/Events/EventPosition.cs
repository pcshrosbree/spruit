using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>
/// Where an event is in its partition: what a gap item says of the events on its two sides (ITEM-16).
/// </summary>
/// <param name="SequenceNumber">The event's sequence number.</param>
/// <param name="EnqueuedTime">Its own time, and not the merge time.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EventPosition(long SequenceNumber, DateTimeOffset EnqueuedTime);
