using Shouldly;
using Spruit.Envelopes.Checking;
using Spruit.EventHubs.Tests;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>Once its storage has grown, the check takes no memory from the heap, whoever sends the events.</summary>
[Collection(MeasuringTests.Name)]
public sealed class CheckAllocationTests
{
    /// <summary>With 9 runs in each, none of these is still held when its event comes again.</summary>
    private const int Flood = 40;

    private readonly PartitionCheck _check = new();
    private readonly List<Finding> _findings = [];

    private long InRounds(Envelope[] events)
    {
        int next = 0;
        return Allocations.InRounds(1_000, () =>
        {
            _check.Take(events[next], next, _findings);
            next = (next + 1) % events.Length;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Take_MadeUpRunsAndTheirFindings_AllocatesNothing(bool asBytes)
    {
        Envelope[] events =
        [
            .. Enumerable
                .Range(0, Flood)
                .Select(i =>
                    Step.Ours((9 * i) + 9, 1) with
                    {
                        More = true,
                        Named = [.. Enumerable.Range((9 * i) + 1, 8).Select(run => new Earlier(run, 0, 5, (1, 5)))],
                    }
                )
                .Select(step => step.Read(asBytes)),
        ];

        InRounds(events).ShouldBe(0);

        _check.Forgotten.ShouldBeGreaterThan(9 * 1_000);
    }

    /// <summary>A run that is forgotten and comes back gets 17 holes each time, and each event has a finding or an answer of its own.</summary>
    [Fact]
    public void Take_HolesThatComeAndGo_AllocatesNothing()
    {
        PartitionCheck check = new(PartitionCheck.MostHoles, mostRuns: 1);
        Envelope[] events =
        [
            .. Enumerable
                .Range(0, 60)
                .Select(i => Step.Ours(1 + (i / 30), 1 + (2 * (i % 30)), i % 5 == 0 ? 2 * (i % 30) : 0).Read()),
            Step.Failed(0).Read(),
            Step.CloudEvent.Read(),
            Step.Ordinary.Read(),
        ];
        int next = 0;

        long allocated = Allocations.InRounds(1_000, () =>
        {
            check.Take(events[next], next, _findings);
            next = (next + 1) % events.Length;
        });

        allocated.ShouldBe(0);
        check.Forgotten.ShouldBeGreaterThan(100);
        check.CannotTell.ShouldBe(0);
        check.Held.ShouldHaveSingleItem().First.ShouldBeGreaterThanOrEqualTo(1);
    }

    /// <summary>A partition with one run doesn't pay for 100, and one with the most has a bound.</summary>
    [Fact]
    public void Take_FirstEvents_TakesWhatTheyNeed()
    {
        Envelope[] one = [Step.Ours(1, 1).Read(), Step.Ours(1, 2, 1).Read()];
        Envelope[] most =
        [
            .. Enumerable
                .Range(1, PartitionCheck.MostRuns)
                .SelectMany(run => Enumerable.Range(0, 17).Select(i => Step.Ours(run, 1 + (2 * i)).Read())),
        ];
        Envelope[] oneWithAHole = [Step.Ours(1, 2).Read()];
        // The list for the findings gets its room here.
        AllocatedBy(oneWithAHole);

        long ofOne = AllocatedBy(one);
        ofOne.ShouldBeInRange(1, 500);
        // The first hole needs an array with one place.
        (AllocatedBy(oneWithAHole) - ofOne).ShouldBeInRange(1, 64);
        // With all that was outgrown on the way.
        AllocatedBy(most).ShouldBeInRange(100 * 16 * 16, 100_000);
    }

    private long AllocatedBy(Envelope[] events) =>
        Allocations.WithoutCollections(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            PartitionCheck check = new();
            foreach (Envelope one in events)
            {
                check.Take(one, 0, _findings);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
}
