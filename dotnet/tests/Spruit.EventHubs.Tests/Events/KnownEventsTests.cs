using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>The events that the hub has only named (decision 0187, point 6).</summary>
public sealed class KnownEventsTests
{
    private static EventPosition At(long number) => new(number, FileSketch.Moment.AddSeconds(number));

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

        (left.Lowest?.SequenceNumber, left.Highest?.SequenceNumber).ShouldBe((lowest, highest));
    }

    /// <summary>The hub names 6 twice, and the second time with another time. The first one stays in both places.</summary>
    [Fact]
    public void With_TheSameNumberAgain_KeepsTheFirst()
    {
        KnownEvents first = default(KnownEvents).With(At(6));

        first.With(At(6) with { EnqueuedTime = At(7).EnqueuedTime }).ShouldBe(first);
    }

    /// <summary>An answer had named an event with a wrong time, and it stands in the lower place, in the higher one, or in both. The event that was really there takes each of them.</summary>
    [Theory]
    [InlineData(6, 6, 9)]
    [InlineData(9, 6, 9)]
    [InlineData(6, 6, 6)]
    [InlineData(7, 6, 9)]
    public void Corrected_OneWasNamedWrongly_TheRealOneTakesItsPlace(long number, long lowest, long highest)
    {
        EventPosition real = new(number, DateTimeOffset.UnixEpoch.AddDays(1));
        EventPosition Named(long its) => new(its, DateTimeOffset.UnixEpoch.AddSeconds(its));

        KnownEvents corrected = default(KnownEvents).With(Named(lowest)).With(Named(highest)).Corrected(real);

        corrected.ShouldBe(
            new KnownEvents(number == lowest ? real : Named(lowest), number == highest ? real : Named(highest))
        );
    }
}
