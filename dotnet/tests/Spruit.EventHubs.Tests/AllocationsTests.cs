using System.Runtime;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>What a measurement counts, and which value is taken from all of them.</summary>
[Collection(MeasuringTests.Name)]
public sealed class AllocationsTests
{
    private const int Rounds = 10;

    /// <summary>An object with no fields: its header, its type and room for one field, each as long as a pointer.</summary>
    private static readonly long s_object = 3 * IntPtr.Size;

    [Fact]
    public void InRounds_NothingAllocated_IsZero()
    {
        MeasureWhen(_ => false).ShouldBe(0);
    }

    [Fact]
    public void InRounds_AllocatesInEachCall_IsTheExactSizeOfAll()
    {
        MeasureWhen(_ => true).ShouldBe(Rounds * s_object);
    }

    [Fact]
    public void InRounds_AllocatesInTheLastCallOfEachGroup_IsTheExactSizeOfOne()
    {
        MeasureWhen(call => call % Rounds == Rounds - 1).ShouldBe(s_object);
    }

    [Fact]
    public void Middle_MoreInOneWarmGroup_IsTheOthersValue()
    {
        MiddleOf(group => group == 15 ? 5512 : 24).ShouldBe(24);
    }

    [Fact]
    public void Middle_FourOfTheTenWarmGroups_IsZero()
    {
        MiddleOf(group => group >= 16 ? 24 : 0).ShouldBe(0);
    }

    [Fact]
    public void Middle_FiveOfTheTenWarmGroupsInTurns_IsTheirValue()
    {
        MiddleOf(group => group % 2 == 0 ? 24 : 0).ShouldBe(24);
    }

    [Fact]
    public void Middle_OnlyInTheWarmUp_IsZero()
    {
        MiddleOf(group => group < 10 ? 24 : 0).ShouldBe(0);
    }

    /// <summary>A collection can change what is measured, so the result must not pass for one.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void InRounds_ACollectionMeanwhile_IsAnError(int generation)
    {
        int calls = 0;

        Should.Throw<InvalidOperationException>(() => Allocations.InRounds(1, () =>
            {
                if (++calls == Allocations.Groups)
                {
                    GC.Collect(generation);
                }
            }));

        calls.ShouldBe(Allocations.Groups);
        GCSettings.LatencyMode.ShouldNotBe(GCLatencyMode.NoGCRegion);
    }

    /// <summary>Then the runtime collects by itself.</summary>
    [Fact]
    public void InRounds_MoreThanThereIsRoomFor_IsAnError()
    {
        const int SixteenMegabytes = 16 * 1024 * 1024;
        int calls = 0;

        Should.Throw<InvalidOperationException>(() => Allocations.InRounds(1, () =>
            {
                GC.KeepAlive(new byte[SixteenMegabytes]);
                calls++;
            }));

        calls.ShouldBe(Allocations.Groups);
        GCSettings.LatencyMode.ShouldNotBe(GCLatencyMode.NoGCRegion);
    }

    [Fact]
    public void InRounds_AnErrorInTheCode_LetsTheRuntimeCollectAgain()
    {
        Should.Throw<FormatException>(() => Allocations.InRounds(1, () => throw new FormatException()));

        GCSettings.LatencyMode.ShouldNotBe(GCLatencyMode.NoGCRegion);
    }

    [Fact]
    public void InRounds_AnErrorInTheCodeAfterACollection_ComesOut()
    {
        Should.Throw<FormatException>(() => Allocations.InRounds(1, () =>
            {
                GC.Collect();
                throw new FormatException();
            }));
    }

    private static long MiddleOf(Func<int, long> allocated) =>
        Allocations.Middle([.. Enumerable.Range(0, 20).Select(allocated)]);

    /// <summary>Measures code that allocates one object in the calls named, counted from 0.</summary>
    private static long MeasureWhen(Func<int, bool> allocates)
    {
        int call = 0;
        object? kept = null;
        long allocated = Allocations.InRounds(Rounds, () =>
        {
            if (allocates(call++))
            {
                Volatile.Write(ref kept, new object());
            }
        });
        GC.KeepAlive(kept);
        call.ShouldBe(Rounds * Allocations.Groups);
        return allocated;
    }
}
