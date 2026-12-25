using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// What a read keeps from block to block, and from one file to the next: its merge time and its last event, and the memory
/// that it uses again.
/// </summary>
internal sealed class ReadState
{
    /// <summary>The block's events as the file stores them.</summary>
    public CaptureBatch Stored { get; } = new();

    /// <summary>Works out what they mean. It has the merge time and the last event.</summary>
    public EventResolver Resolver { get; } = new();

    /// <summary>The block's events as a program gets them, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events { get; } = [];
}
