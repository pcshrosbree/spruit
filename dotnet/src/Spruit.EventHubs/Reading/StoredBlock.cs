using System.Runtime.InteropServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>The events of a block as the decoder has stored them, for the rules.</summary>
/// <param name="events">They stay the reader's, and are valid until it reads the next block.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly struct StoredBlock(List<StoredEvent> events) : IBlockEvents
{
    /// <inheritdoc/>
    public int Count => events.Count;

    /// <inheritdoc/>
    public EventFields this[int place] =>
        new(events[place].SequenceNumber, EventResolver.EnqueuedTimeOf(events[place]), events[place].Offset);

    /// <inheritdoc/>
    public string OffsetAt(int place) => events[place].Offset;
}
