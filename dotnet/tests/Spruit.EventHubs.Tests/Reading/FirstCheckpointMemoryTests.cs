using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// As the first event comes out, the checkpoint that names it needs no memory. So none can run out there, and nothing that the reader knows of what stands behind that event gets lost (decision 0200, point 7).
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class FirstCheckpointMemoryTests
{
    private const int Rounds = 10;

    [Fact]
    public void Comes_TheFirstEvent_AllocatesNothing()
    {
        EventHubsEvent first = new()
        {
            SequenceNumber = 7,
            Offset = "700",
            EnqueuedTime = FileSketch.Moment,
        };
        List<EventHubsEvent> events = [first];
        // Each of them can have a first event only once.
        FirstCheckpoint[] fresh =
        [
            .. Enumerable
                .Range(0, Rounds * Allocations.Groups * Allocations.Starts)
                .Select(static _ => new FirstCheckpoint(new Start.Earliest())),
        ];
        int next = 0;

        Allocations.InRounds(Rounds, () => fresh[next++].Comes(PartitionItem.Events, events)).ShouldBe(0);

        next.ShouldBeGreaterThan(0);
        fresh[next - 1]
            .Place.ShouldBe(
                new Start.Resume(
                    new Reference(new EventPosition(7, FileSketch.Moment), "700"),
                    IsDue: true,
                    MergeTime: null,
                    PastUnreadable: false
                )
            );
    }
}
