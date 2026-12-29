using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>The three fields of an event that say where it is, as they are stored.</summary>
/// <param name="Number">Its sequence number.</param>
/// <param name="Time">Its enqueued time, or null if that cannot be used (EVENT-4).</param>
/// <param name="Offset">Its offset. An empty one cannot be used (EVENT-5).</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct EventFields(long Number, DateTimeOffset? Time, string Offset)
{
    /// <summary>Where the event is, or null if its time cannot be used.</summary>
    public EventPosition? Position => Time is DateTimeOffset time ? new EventPosition(Number, time) : null;

    /// <summary>Whether an event with this number can come behind one with the number <paramref name="last"/>. Null stands for none.</summary>
    public static bool Rises(long number, long? last) => last is null || number > last;

    /// <summary>
    /// Why this event cannot come behind one with the number <paramref name="last"/>, or null if it can. The faults are looked for in the
    /// order that CAP-3 gives: the number, the time, the offset.
    /// </summary>
    /// <param name="last">The number that this one has to exceed. Null if there is none.</param>
    public EventFault? FaultBehind(long? last) =>
        !Rises(Number, last) ? EventFault.SequenceNumberNotRising
        : Time is null ? EventFault.EnqueuedTimeUnusable
        : Offset.Length == 0 ? EventFault.OffsetUnusable
        : null;
}

/// <summary>The events of one block, for code that looks at these fields alone.</summary>
internal interface IBlockEvents
{
    /// <summary>How many there are.</summary>
    public int Count { get; }

    /// <summary>The fields of one of them.</summary>
    /// <param name="place">Its place in the block, from 0.</param>
    public EventFields this[int place] { get; }

    /// <summary>The offset of one of them alone, for a search that looks at nothing else.</summary>
    /// <param name="place">Its place in the block, from 0.</param>
    public string OffsetAt(int place);
}
