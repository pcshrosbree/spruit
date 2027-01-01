using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>Where a live read goes on once the hub no longer has its last event, by the rules alone (ITEM-18, "A lost place").</summary>
public sealed class WayBackTests
{
    /// <summary>The event of a sketch, such as <c>4</c> or <c>4@4500</c>. Null for no text.</summary>
    private static EventFields? EventOf(string? sketch) => sketch is null ? null : FileSketch.Of(sketch).Blocks[0][0];

    private static WayBackStep Choose(CheckpointStep step, string? next, string? inHub, string? behind = null) =>
        WayBack.Choose(
            EventOf("20").ShouldNotBeNull().Position.ShouldNotBeNull(),
            EventOf(inHub)?.Number,
            EventOf(inHub)?.Position,
            new CheckpointEnd(step, File: 0, EventOf(next), IsPastUnreadable: false),
            EventOf(behind)?.Position,
            canFollow: EventOf(inHub)?.FaultBehind(last: null) is null
        );

    [Theory]
    [InlineData("21", "25", WayBackStep.ToFiles)]
    [InlineData("25", "25", WayBackStep.ToFiles)]
    [InlineData(null, "25", WayBackStep.ToFiles)]
    [InlineData("21", null, WayBackStep.ToFiles)]
    [InlineData("26", "25", WayBackStep.StayLiveAndRemember)]
    // The hub's event is ten seconds later than the files' next one, and a millisecond more. Then the hub can have been made again.
    [InlineData("26@15000", "25", WayBackStep.StayLiveAndRemember)]
    [InlineData("26@14999", "25", WayBackStep.ToFiles)]
    // It can be as much earlier as it likes.
    [InlineData("26@50000", "25", WayBackStep.StayLiveAndRemember)]
    // It can't be used.
    [InlineData("26", "25-t", WayBackStep.ToFiles)]
    [InlineData("26", "25-o", WayBackStep.ToFiles)]
    // What stands behind the last event in the files comes next, whatever its time is.
    [InlineData("21@0", "25", WayBackStep.ToFiles)]
    internal void Choose_TheFilesHoldTheLastEvent_GoesThereUnlessTheyGoPastTheHubsEvent(
        string? behind,
        string? inHub,
        WayBackStep expected
    ) => Choose(CheckpointStep.AtCheckpoint, next: null, inHub, behind).ShouldBe(expected);

    [Theory]
    [InlineData("22", "25", WayBackStep.ToFiles)]
    [InlineData("22", null, WayBackStep.ToFiles)]
    [InlineData("25", "25", WayBackStep.StayLive)]
    [InlineData("25@25001", "25", WayBackStep.HistoriesDiffer)]
    [InlineData("26", "25", WayBackStep.StayLiveAndRemember)]
    // Ten seconds before the last event, and a millisecond more. Only the second one is of another history.
    [InlineData("22@10000", "25", WayBackStep.ToFiles)]
    [InlineData("22@9999", "25", WayBackStep.StayLive)]
    [InlineData("26@9999", "25", WayBackStep.StayLive)]
    // It is held against the last event first. Otherwise it would end the read.
    [InlineData("25@9999", "25", WayBackStep.StayLive)]
    // The hub's event is ten seconds later than the files' next one, and a millisecond more.
    [InlineData("26@15000", "25", WayBackStep.StayLiveAndRemember)]
    [InlineData("26@14999", "25", WayBackStep.HistoriesDiffer)]
    internal void Choose_TheFilesHoldOnlyALaterEvent_TakesTheEarlierOfTheTwo(
        string next,
        string? inHub,
        WayBackStep expected
    ) => Choose(CheckpointStep.AtLaterEvent, next, inHub).ShouldBe(expected);

    /// <summary>A file in front of that event can't be read, so the files can't go on. The event is remembered only if the hub still has to come to it.</summary>
    [Theory]
    [InlineData("26", "25", WayBackStep.StayLiveAndRemember)]
    [InlineData("22", "25", WayBackStep.StayLive)]
    [InlineData("25", "25", WayBackStep.StayLive)]
    [InlineData("25@25001", "25", WayBackStep.HistoriesDiffer)]
    // The hub has shown no next event yet.
    [InlineData("26", null, WayBackStep.StayLiveAndRemember)]
    [InlineData("26@9999", null, WayBackStep.StayLive)]
    // More than ten seconds before the last event, it is of another history.
    [InlineData("26@9999", "25", WayBackStep.StayLive)]
    internal void Choose_AFileInFrontOfTheLaterEventCannotBeRead_DoesNotGoToTheFiles(
        string next,
        string? inHub,
        WayBackStep expected
    ) => Choose(CheckpointStep.Failed, next, inHub).ShouldBe(expected);

    /// <summary>Without its offset, an event is no mismatch. If the hub has another event under its number, its own error ends the read. Otherwise it is remembered, if the hub still has to come to it.</summary>
    [Theory]
    [InlineData("25-o", WayBackStep.StayLive)]
    [InlineData("25@25001-o", WayBackStep.ErrorOfFiles)]
    [InlineData("26-o", WayBackStep.StayLiveAndRemember)]
    [InlineData("26@14999-o", WayBackStep.StayLiveAndRemember)]
    internal void Choose_TheLaterEventHasNoOffset_RemembersItUnlessItsNumberIsTaken(
        string next,
        WayBackStep expected
    ) => Choose(CheckpointStep.AtLaterEvent, next, inHub: "25").ShouldBe(expected);

    /// <summary>An event that can't be used is held against nothing.</summary>
    [Theory]
    [InlineData("22-t")]
    [InlineData("22-o")]
    public void Choose_TheLaterEventCannotBeUsed_StaysLive(string next) =>
        Choose(CheckpointStep.AtLaterEvent, next, inHub: "25").ShouldBe(WayBackStep.StayLive);

    [Theory]
    [InlineData(CheckpointStep.AtEnd, WayBackStep.StayLive)]
    [InlineData(CheckpointStep.Failed, WayBackStep.StayLive)]
    // The numbers have begun again in the files.
    [InlineData(CheckpointStep.OtherHistory, WayBackStep.AnotherEvent)]
    [InlineData(CheckpointStep.Mismatch, WayBackStep.AnotherEvent)]
    internal void Choose_TheSearchHasFoundNoLaterEvent_StaysLiveUnlessTheNumberIsTaken(
        CheckpointStep step,
        WayBackStep expected
    ) => Choose(step, next: null, inHub: "25").ShouldBe(expected);
}
