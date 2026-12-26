using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>An event with all three fields by which it is known again (invariant 5).</summary>
/// <param name="Position">Its sequence number and enqueued time.</param>
/// <param name="Offset">Its offset, which is compared for equality only.</param>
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
/// <param name="Found">The one in the files.</param>
internal sealed record Mismatch(Reference Expected, Reference Found);
