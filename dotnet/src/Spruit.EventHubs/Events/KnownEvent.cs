using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Events;

/// <summary>An event that the read hasn't come to, and that the hub or the files have shown.</summary>
/// <param name="Number">Its sequence number.</param>
/// <param name="Time">Its enqueued time. Null if nobody has said it, or if it can't be used. Then the number alone says which event it is.</param>
/// <param name="IsSinceFiles">The hub has only named it, and the read has gone on in the files since (decision 0191, point 4).</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct KnownEvent(long Number, DateTimeOffset? Time, bool IsSinceFiles = false)
{
    /// <summary>An event whose number and time are known.</summary>
    public KnownEvent(EventPosition position)
        : this(position.SequenceNumber, position.EnqueuedTime) { }

    /// <summary>Whether this is that event, as far as it is known. Its offset can differ between the two origins (decision 0098).</summary>
    public bool Is(EventPosition other) =>
        Number == other.SequenceNumber
        && (Time is not { } time || time.ToUnixTimeMilliseconds() == other.EnqueuedTime.ToUnixTimeMilliseconds());

    /// <summary>Whether the read would go past this event without a sign if that one came next: it has a lower number, or the same one and is another event.</summary>
    public bool IsMissedBy(EventPosition next) =>
        Number < next.SequenceNumber || (Number == next.SequenceNumber && !Is(next));
}
