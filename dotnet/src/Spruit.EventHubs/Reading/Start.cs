namespace Spruit.EventHubs.Reading;

/// <summary>Where a fresh read starts (ITEM-19).</summary>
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

    /// <summary>At the first event, in the order of the numbers, that was enqueued at this time or later.</summary>
    public sealed record AtTime(DateTimeOffset Time) : Start;

    /// <summary>At the event with exactly this offset.</summary>
    public sealed record AtOffset(string Offset) : Start;

    /// <summary>Right after the event with exactly this offset.</summary>
    public sealed record AfterOffset(string Offset) : Start;
}
