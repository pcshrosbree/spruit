using Shouldly;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>The one rule for whether an event can come behind another one (CAP-3, EVENT-4, EVENT-5).</summary>
public sealed class EventFieldsTests
{
    /// <summary>Each fault alone, each border, and which one is named if there are several.</summary>
    [Theory]
    [InlineData(5, true, "x", 4L, null)]
    [InlineData(5, true, "x", null, null)]
    [InlineData(long.MinValue, true, "x", null, null)]
    [InlineData(5, true, "x", 5L, EventFault.SequenceNumberNotRising)]
    [InlineData(5, true, "x", 6L, EventFault.SequenceNumberNotRising)]
    [InlineData(5, false, "x", 4L, EventFault.EnqueuedTimeUnusable)]
    [InlineData(5, true, "", 4L, EventFault.OffsetUnusable)]
    [InlineData(5, false, "", 4L, EventFault.EnqueuedTimeUnusable)]
    [InlineData(5, false, "", 5L, EventFault.SequenceNumberNotRising)]
    internal void FaultBehind_AnEvent_NamesTheFirstThingThatIsWrong(
        long number,
        bool hasTime,
        string offset,
        long? last,
        EventFault? expected
    ) =>
        new EventFields(number, hasTime ? DateTimeOffset.UnixEpoch : null, offset).FaultBehind(last).ShouldBe(expected);

    [Fact]
    public void Position_OfAnEvent_NeedsATime()
    {
        new EventFields(5, DateTimeOffset.UnixEpoch, "").Position.ShouldBe(
            new EventPosition(5, DateTimeOffset.UnixEpoch)
        );
        new EventFields(5, null, "x").Position.ShouldBeNull();
    }
}
