using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>When the memory that a read uses again is given back.</summary>
public sealed class SpareRoomTests
{
    private const long AlwaysKept = 1000;
    private const long Large = 4 * AlwaysKept;

    /// <summary>The places of the blocks after which it is given back.</summary>
    private static List<int> After(params IEnumerable<long> sizes)
    {
        SpareRoom spare = new(AlwaysKept);
        List<int> places = [];
        foreach ((int place, long size) in sizes.Index())
        {
            if (spare.IsTooMuchAfter(size))
            {
                places.Add(place);
                spare.StartAgain();
            }
        }
        return places;
    }

    private static IEnumerable<long> Small(int blocks) => Enumerable.Repeat((Large / 4) - 1, blocks);

    /// <summary>Only once: the small blocks are the usual ones from then on.</summary>
    [Fact]
    public void IsTooMuchAfter_ManySmallBlocksBehindALargeOne_IsTrueAtTheSixteenth()
    {
        After([Large, .. Small(100)]).ShouldBe([16]);
    }

    /// <summary>A quarter of the largest is enough use. The count starts again after such a block.</summary>
    [Fact]
    public void IsTooMuchAfter_ALargerBlockBetween_StartsTheCountAgain()
    {
        After([Large, .. Small(15), Large / 4, .. Small(15)]).ShouldBeEmpty();
        After([Large, .. Small(15), Large / 4, .. Small(16)]).ShouldBe([32]);
    }

    [Fact]
    public void IsTooMuchAfter_BlocksOfLessThanAQuarterByAFraction_AreSmall()
    {
        After([Large + 1, .. Enumerable.Repeat(Large / 4, 16)]).ShouldBe([16]);
    }

    [Fact]
    public void IsTooMuchAfter_ALargestBlockThatIsAlwaysKept_IsNeverTrue()
    {
        After([AlwaysKept, .. Enumerable.Repeat(0L, 100)]).ShouldBeEmpty();
        After([AlwaysKept + 1, .. Enumerable.Repeat(0L, 100)]).ShouldBe([16]);
    }
}
