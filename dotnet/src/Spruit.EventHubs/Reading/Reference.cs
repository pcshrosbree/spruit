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

/// <summary>Two events under one sequence number (ITEM-18, "A mismatch"). It has nothing of their contents.</summary>
/// <param name="Expected">The event of the checkpoint.</param>
/// <param name="Found">The one in the files.</param>
internal sealed record Mismatch(Reference Expected, Reference Found);
