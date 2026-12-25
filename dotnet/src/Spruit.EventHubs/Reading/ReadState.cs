using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// What a read keeps from block to block, and from one file to the next: its merge time and its last event, and the memory
/// that it uses again.
/// </summary>
internal sealed class ReadState
{
    /// <summary>The objects and lists for events always stay if no block has had more events than this. That is well below 1 MB.</summary>
    private const int EventsAlwaysKept = 4096;
    private SpareRoom _spareEvents = new(EventsAlwaysKept);
    private bool _hasTooManyEvents;

    /// <summary>The block's events as the file stores them.</summary>
    public CaptureBatch Stored { get; } = new();

    /// <summary>Works out what they mean. It has the merge time and the last event.</summary>
    public EventResolver Resolver { get; } = new();

    /// <summary>The block's events as a program gets them, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events { get; } = [];

    /// <summary>Decompresses the blocks of all files, so that they share one buffer.</summary>
    public CaptureInflater Inflater { get; } = new();

    /// <summary>
    /// Lets go of the last block's events. If the last blocks had far fewer events than there is memory for, that is given back.
    /// </summary>
    public void StartBlock()
    {
        Events.Clear();
        if (_hasTooManyEvents)
        {
            ReleaseEvents();
        }
    }

    /// <summary>
    /// Counts the block that is now in <see cref="Stored"/>. To be called once for each block, also an empty one. Each buffer
    /// counts by what the block put into it, and goes or stays by itself: a block can need much of one and little of another. The
    /// decompressor counts its own.
    /// </summary>
    public void CountBlock()
    {
        Stored.CountBlock();
        _hasTooManyEvents = _spareEvents.IsTooMuchAfter(Stored.Events.Count);
    }

    /// <summary>
    /// Lets go of all events and gives back all memory that would be used again. The merge time and the last event's position
    /// stay. It allocates nothing, so that it can run while an error is on its way.
    /// </summary>
    public void Release()
    {
        ReleaseEvents();
        Stored.Release();
        Resolver.Release();
        Inflater.Release();
    }

    private void ReleaseEvents()
    {
        _spareEvents.StartAgain();
        Events.Clear();
        Events.TrimExcess();
        Stored.ReleaseEvents();
    }
}
