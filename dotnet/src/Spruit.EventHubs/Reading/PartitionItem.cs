namespace Spruit.EventHubs.Reading;

/// <summary>What a reader of one partition has found, from files, from a hub or from both. The reader has the thing itself.</summary>
internal enum PartitionItem
{
    /// <summary>The end. Nothing comes any more.</summary>
    End,

    /// <summary>Events, at least one.</summary>
    Events,

    /// <summary>A gap item.</summary>
    Gap,

    /// <summary>The read goes on from another origin (ITEM-9).</summary>
    ModeChange,

    /// <summary>The read has ended with a failure.</summary>
    Failed,
}
