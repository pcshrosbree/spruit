using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The partition to read. Hub and partition stand here once, for the files and for the hub: if the files hold no event, nothing would show that the two don't belong
/// together.
/// </summary>
/// <param name="Host">The host name of the namespace. It need not be the name that the files have, since a program can use an alias.</param>
/// <param name="Format">How the hub's files are named. It has the hub's name.</param>
/// <param name="ConsumerGroup">The consumer group for the live read.</param>
/// <param name="Id">The partition's id.</param>
internal sealed record PartitionToRead(string Host, NameFormat Format, string ConsumerGroup, string Id)
{
    /// <summary>The names of its files.</summary>
    public PartitionNames FileNames() => new(Format, Id);

    /// <summary>What a receiver is to read. The live read sets the place.</summary>
    public ReceiverRequest LiveRequest(WaitingLimits waiting) =>
        new(Host, Format.Hub, ConsumerGroup, Id, HubPlace.Beginning, waiting);
}

/// <summary>Where a partition's events come from, and the limits.</summary>
/// <param name="Pages">For the list of the files.</param>
/// <param name="ListBounds">How long the list can get.</param>
/// <param name="Parts">For the bytes of the files.</param>
/// <param name="FileLimits">The limits for each file.</param>
/// <param name="Hub">Opens a receiver.</param>
/// <param name="Waiting">How much a receiver may hold.</param>
/// <param name="MostMapEntries">The most application properties that a live message may have, and the most annotations.</param>
/// <param name="AnswerTime">
/// So long the read waits for the hub's first event before it gives out the first one of the files, the opening included. Without an event by then, the read ends.
/// </param>
/// <param name="Clock">The clock.</param>
internal sealed record PartitionSources(
    PageSource Pages,
    ListBounds ListBounds,
    PartSource Parts,
    CaptureLimits FileLimits,
    IHubConnector Hub,
    WaitingLimits Waiting,
    int MostMapEntries,
    TimeSpan AnswerTime,
    TimeProvider Clock
);
