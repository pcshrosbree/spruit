using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>Where a read starts (ITEM-19).</summary>
internal abstract record Start
{
    // Private, so that there are no others.
    private Start() { }

    /// <summary>At the first event of the first file that holds one.</summary>
    public sealed record Earliest : Start;

    /// <summary>After the last event in the files.</summary>
    public sealed record Newest : Start;

    /// <summary>
    /// At the first event with this sequence number or a greater one. A start after a number is one at the next number.
    /// </summary>
    public sealed record AtNumber(long Number) : Start;

    /// <summary>At the first event, in the order of the files, that was enqueued at this time or later.</summary>
    public sealed record AtTime(DateTimeOffset Time) : Start;

    /// <summary>
    /// At the event with exactly this offset. Offsets can come again. With a number, only an event that has both counts (decision 0119).
    /// </summary>
    public sealed record AtOffset(string Offset, long? Number = null) : Start;

    /// <summary>Right after the event that <see cref="AtOffset"/> would begin at.</summary>
    public sealed record AfterOffset(string Offset, long? Number = null) : Start;

    /// <summary>At a checkpoint that names an event.</summary>
    /// <param name="Event">The event.</param>
    /// <param name="IsDue">Whether the event is still to come. Otherwise the read goes on after it.</param>
    /// <param name="MergeTime">
    /// The merge time of the checkpoint, or null if the program has not had the event (MERGE-3, MERGE-4).
    /// </param>
    /// <param name="PastUnreadable">
    /// Whether the program has chosen that the read goes past files that cannot be read and can hold the event, with a gap item
    /// (decision 0076).
    /// </param>
    public sealed record Resume(Reference Event, bool IsDue, DateTimeOffset? MergeTime, bool PastUnreadable) : Start
    {
        /// <summary>The last event that is known to have come before a break. One that is still to come is none.</summary>
        public EventPosition? LastKnown => IsDue ? null : Event.Position;

        /// <summary>
        /// Whether nothing can be missing between the checkpoint and an event with this number. If the checkpoint's event is
        /// still to come, it is missing itself.
        /// </summary>
        public bool IsFollowedBy(long number) =>
            !IsDue && Event.Position.SequenceNumber < long.MaxValue && number == Event.Position.SequenceNumber + 1;
    }
}
