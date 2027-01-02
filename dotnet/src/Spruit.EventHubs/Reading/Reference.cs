using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>An event with the three fields that are compared (ITEM-18).</summary>
/// <param name="Position">Its sequence number and enqueued time.</param>
/// <param name="Offset">Its offset, which is compared for equality only. Empty if it can't be used: a mismatch can be found without it at a start (decision 0182).</param>
internal sealed record Reference(EventPosition Position, string Offset)
{
    /// <summary>Without the offset: in a file, it can be any text.</summary>
    public override string ToString() => $"{Position}";
}

/// <summary>
/// Two events that do not fit together (ITEM-18). Under one number, they are two different events. If the one in the files has a lower
/// number, it is so much later that the files seem to hold another history (decision 0097). It has nothing of their contents.
/// </summary>
/// <param name="Expected">The event of the checkpoint.</param>
/// <param name="Found">The one in the files, or the hub's.</param>
internal sealed record Mismatch(Reference Expected, Reference Found)
{
    /// <summary>
    /// If an event has a lower number than another one, and a time that is later by more than this, the numbers seem to have begun again in between (decision 0097). In
    /// ticks.
    /// </summary>
    public const long AnotherHistory = 10 * TimeSpan.TicksPerSecond;
}
