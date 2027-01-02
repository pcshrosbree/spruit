using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The place right after an event that the program has been given (ITEM-19). A later read goes on from it, in the files or in the hub: it doesn't say where the event came from. It keeps nothing of
/// the event's contents, and stays good when the reader goes on.
/// </summary>
/// <param name="Event">The event.</param>
/// <param name="MergeTime">Its merge time: the greatest enqueued time so far, its own included (MERGE-3).</param>
internal sealed record Checkpoint(Reference Event, DateTimeOffset MergeTime)
{
    /// <summary>The checkpoint of a batch, which is the one after its last event. Gap items and mode changes have none, since they don't move the place.</summary>
    /// <param name="batch">The events that a reader has just given, in its order.</param>
    /// <exception cref="ArgumentOutOfRangeException">The batch has no event. No reader gives such a one.</exception>
    public static Checkpoint After(List<EventHubsEvent> batch)
    {
        ArgumentOutOfRangeException.ThrowIfZero(batch.Count, nameof(batch));
        EventHubsEvent last = batch[^1];
        return new Checkpoint(
            new Reference(new EventPosition(last.SequenceNumber, last.EnqueuedTime), last.Offset),
            last.MergeTime
        );
    }

    /// <summary>The start of a read that goes on from here.</summary>
    /// <param name="pastUnreadable">Whether that read goes past files that can't be read and can hold the event (decision 0076). It is chosen anew for each read, so a checkpoint doesn't hold it.</param>
    public Start.Resume ToStart(bool pastUnreadable) => new(Event, IsDue: false, MergeTime, pastUnreadable);
}
