using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>Two events of one kind that the read hasn't come to (decision 0191, point 1).</summary>
public sealed class KnownEventsTests
{
    private static KnownEvent At(long number) => new(number, FileSketch.Moment.AddSeconds(number));

    /// <summary>The numbers in the order in which the hub names them, the last one that the read has had, and what is left ahead.</summary>
    [Theory]
    [InlineData(new long[] { 6 }, null, 6L, 6L)]
    [InlineData(new long[] { 6, 9 }, null, 6L, 9L)]
    [InlineData(new long[] { 9, 6 }, null, 6L, 9L)]
    [InlineData(new long[] { 6, 8, 9 }, null, 6L, 9L)]
    [InlineData(new long[] { 6, 9 }, 5L, 6L, 9L)]
    [InlineData(new long[] { 6, 9 }, 6L, 9L, 9L)]
    [InlineData(new long[] { 6, 9 }, 8L, 9L, 9L)]
    [InlineData(new long[] { 6, 9 }, 9L, null, null)]
    [InlineData(new long[] { 6 }, 6L, null, null)]
    [InlineData(new long[0], 3L, null, null)]
    public void After_TheHubHasNamedSome_LeavesTheLowestAndTheHighestAhead(
        long[] named,
        long? last,
        long? lowest,
        long? highest
    )
    {
        KnownEvents all = named.Aggregate(default(KnownEvents), static (some, number) => some.With(At(number)));

        KnownEvents left = all.After(last);

        (left.Lowest?.Number, left.Highest?.Number).ShouldBe((lowest, highest));
    }

    /// <summary>The hub names 6 twice, and the second time with another time. The first one stays in both places.</summary>
    [Fact]
    public void With_TheSameNumberAgain_KeepsTheFirst()
    {
        KnownEvents first = default(KnownEvents).With(At(6));

        first.With(At(6) with { Time = At(7).Time }).ShouldBe(first);
    }
}
