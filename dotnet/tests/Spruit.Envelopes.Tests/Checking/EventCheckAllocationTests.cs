using System.Globalization;
using Shouldly;
using Spruit.Envelopes.Checking;
using Spruit.EventHubs.Tests;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>Once its storage has grown, the check with its list takes no memory from the heap for an event.</summary>
[Collection(MeasuringTests.Name)]
public sealed class EventCheckAllocationTests
{
    /// <summary>With this room, a round of 40 different events always finds the list without the one that comes.</summary>
    private const int Room = 16;

    private static readonly EventParts s_rich = new()
    {
        PartitionKey = "k\u00E4y",
        Fields =
        [
            new NamedValue("subject", ContentValue.FromText(new string('s', 700))),
            new NamedValue("creation-time", ContentValue.FromTime(DateTimeOffset.UnixEpoch)),
        ],
        // More than the library's sort treats as a short list, and in the wrong order.
        Properties =
        [
            .. Enumerable
                .Range(0, 100)
                .Select(i => new NamedValue(
                    "p" + (99 - i).ToString(CultureInfo.InvariantCulture),
                    ContentValue.FromLong(i)
                )),
        ],
        Annotations = [new NamedValue("a", ContentValue.FromBytes(new byte[600]))],
        Body = new byte[2_000],
    };

    public static TheoryData<string> Kinds() =>
        ["repeats", "new events", "one number", "not comparable", "half of a pair"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Take_EventsOnceTheStorageHasGrown_AllocatesNothing(string kind)
    {
        using EventCheck check = new(PartitionCheck.MostHoles, PartitionCheck.MostRuns, Room, room => room.Fill(1));
        List<Finding> findings = [];
        bool isOneNumber = kind is "one number";
        Envelope[] envelopes = [.. Enumerable.Range(1, 40).Select(i => Step.Ours(1, isOneNumber ? 1 : i).Read())];
        EventParts[] parts =
        [
            .. Enumerable
                .Range(1, 40)
                .Select(i =>
                    kind switch
                    {
                        "one number" => s_rich with { Body = BitConverter.GetBytes(i) },
                        "not comparable" => s_rich with { Dropped = DroppedValues.Some },
                        "half of a pair" => s_rich with { PartitionKey = "\uD83D" },
                        _ => s_rich,
                    }
                ),
        ];
        int different = kind is "repeats" ? Room : 40;
        int next = 0;

        long allocated = Allocations.InRounds(400, () =>
        {
            check.Take(envelopes[next], parts[next].Content, 0, findings);
            next = (next + 1) % different;
        });

        allocated.ShouldBe(0);
        // Each kind has taken the way that it stands for.
        const int All = 400 * Allocations.Groups;
        check.Repeats.ShouldBe(kind is "repeats" ? All - Room : 0);
        check.NotCompared.ShouldBe(kind is "repeats" or "one number" ? 0 : All - 40);
        findings.Count.ShouldBe(isOneNumber ? 1 : 0);
    }

    /// <summary>A new check has no room for events, and the last step to the full list shows what a full one takes.</summary>
    [Fact]
    public void Add_EventsUpToTheLimit_GrowsFromLittleToItsBound()
    {
        long[] grown = Allocations.WithoutCollections(() =>
        {
            DeliveredEvents list = new(DeliveredEvents.Most);
            long[] steps = new long[DeliveredEvents.Most + 100];
            for (int i = 0; i < steps.Length; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                list.Add(new DeliveredEvent(new RunName(1), i, (UInt128)i), (uint)i);
                steps[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            list.Count.ShouldBe(DeliveredEvents.Most);
            return steps;
        });

        // The first event brings room for 16, with 72 bytes for each and the heads of five arrays.
        grown[0].ShouldBeInRange(16 * 72, (16 * 72) + 200);
        // Each doubling allocates the whole new storage, so the last one is the size of the full list.
        grown[DeliveredEvents.Most / 2].ShouldBeInRange(DeliveredEvents.Most * 72, (DeliveredEvents.Most * 72) + 200);
        grown.Count(step => step > 0).ShouldBe(11);
    }
}
