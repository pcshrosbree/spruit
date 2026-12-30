using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Retries;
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
/// So long the read waits for the hub's answer, the opening included: before it gives out the first event of the files, and at each look for their last one. Without an
/// event by then, the read ends the first time. At the end of the files it stays there and asks again later, unless the silence time is over. At a jump in the numbers of the
/// live read, and when it hears nothing, the hub has so long to say how far the partition goes.
/// </param>
/// <param name="Wait">How long the read waits at the end of the files.</param>
/// <param name="HubStrategy">Says when the hub is opened again, and when it is enough.</param>
/// <param name="HubTimeout">So long Spruit tries to open the hub. Null for no limit.</param>
/// <param name="HubMemory">Whether a name and a token have ever worked for the live hub. All its reads share it.</param>
/// <param name="HubQuestion">Asks the live hub how far the partition goes.</param>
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
    WaitTimes Wait,
    IRetryStrategy HubStrategy,
    TimeSpan? HubTimeout,
    StorageMemory HubMemory,
    IHubQuestion HubQuestion,
    TimeProvider Clock
);
