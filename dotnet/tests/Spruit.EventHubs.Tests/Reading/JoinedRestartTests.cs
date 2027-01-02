using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of files and hub stops behind an event, and another one goes on from the checkpoint there. Each has a hub of its own with the same events, as after a restart of the program.
/// </summary>
public sealed class JoinedRestartTests
{
    /// <summary>The switch from the files to the hub, behind this event.</summary>
    private static ModeChange SwitchBehind(long number) =>
        new(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.CaughtUp, number);

    /// <summary>An event that a read has given, without its contents.</summary>
    private sealed record Given(Checkpoint Place, ReadOrigin Origin);

    /// <summary>The event with this number, which came so many milliseconds after the moment from which the times count.</summary>
    private static Given Event(long number, ReadOrigin origin, long mergeTime, long? time = null) =>
        new(
            new Checkpoint(
                new Reference(
                    new EventPosition(number, FileSketch.Moment.AddMilliseconds(time ?? (number * 1000))),
                    FileSketch.OffsetOf($"{number}")
                ),
                FileSketch.Moment.AddMilliseconds(mergeTime)
            ),
            origin
        );

    /// <summary>What a read gives: each event as <see cref="Given"/>, each gap item and each mode change.</summary>
    private static async Task<List<object>> ReadUpToAsync(string[] files, HeldEvent[] inHub, Start start, long last)
    {
        List<object> told = [];
        await new Stage(files, HubWith(inHub)).PlayAsync(start, async reader =>
        {
            while (
                told.LastOrDefault() is not Given { Place.Event.Position.SequenceNumber: var number } || number < last
            )
            {
                PartitionItem item = await reader.ReadAsync();
                told.AddRange(
                    item switch
                    {
                        PartitionItem.Events => EventsOf(reader),
                        PartitionItem.Gap => [reader.Gap],
                        PartitionItem.ModeChange => [reader.ModeChange],
                        _ => throw new InvalidOperationException($"{item} {reader.Failure}"),
                    }
                );
            }
            reader.Close();
        });
        return told;
    }

    private static IEnumerable<object> EventsOf(PartitionReader reader) =>
        reader.Events.Select(one => new Given(
            new Checkpoint(
                new Reference(new EventPosition(one.SequenceNumber, one.EnqueuedTime), one.Offset),
                one.MergeTime
            ),
            reader.Origin
        ));

    /// <summary>The checkpoint after the event with this number, by a read that stops right behind it.</summary>
    private static async Task<Checkpoint> StopBehindAsync(string[] files, HeldEvent[] inHub, Start start, long number)
    {
        Checkpoint? place = null;
        await new Stage(files, HubWith(inHub)).PlayAsync(start, async reader =>
        {
            while (place is null)
            {
                if (await reader.ReadAsync() is not PartitionItem.Events)
                {
                    reader.Failure.ShouldBeNull();
                    continue;
                }
                int count = reader.Events.FindIndex(one => one.SequenceNumber == number) + 1;
                place = count > 0 ? Checkpoint.After(reader.Events.GetRange(0, count)) : null;
            }
            reader.Close();
        });
        return place.ShouldNotBeNull();
    }

    /// <summary>
    /// In the files, behind their last event (6), and live. Event 4 came later by the clock than all behind it, so a restart behind 4 or a later one has the merge time from the checkpoint
    /// alone. A read that begins live has made no switch, so it gives no mode change (ITEM-13).
    /// </summary>
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task ReadAsync_AgainFromTheCheckpointAfterAnEvent_GivesTheRestOfTheStream(long after)
    {
        string[] files = ["3 4@12000", "5 6"];
        HeldEvent[] inHub = [Held(5), Held(6), Held(7), Held(8), Held(9)];
        object[] whole =
        [
            Event(3, ReadOrigin.Files, mergeTime: 3000),
            Event(4, ReadOrigin.Files, mergeTime: 12000, time: 12000),
            Event(5, ReadOrigin.Files, mergeTime: 12000),
            Event(6, ReadOrigin.Files, mergeTime: 12000),
            SwitchBehind(6),
            Event(7, ReadOrigin.Live, mergeTime: 12000),
            Event(8, ReadOrigin.Live, mergeTime: 12000),
            Event(9, ReadOrigin.Live, mergeTime: 12000),
        ];
        (await ReadUpToAsync(files, inHub, new Start.Earliest(), last: 9)).ShouldBe(whole);
        int place = Array.FindIndex(whole, one =>
            one is Given given && given.Place.Event.Position.SequenceNumber == after
        );

        Checkpoint checkpoint = await StopBehindAsync(files, inHub, new Start.Earliest(), after);
        List<object> again = await ReadUpToAsync(files, inHub, checkpoint.ToStart(pastUnreadable: false), last: 9);

        checkpoint.ShouldBe(((Given)whole[place]).Place);
        again.ShouldBe(whole.Skip(place + 1).Where(item => after < 6 || item is not ModeChange));
    }

    /// <summary>A gap item in front of the event was told of by the first read. Behind the event it isn't told of again.</summary>
    [Fact]
    public async Task ReadAsync_AgainFromTheCheckpointBehindAGapItem_DoesNotGiveTheItemAgain()
    {
        string[] files = ["7 8"];
        HeldEvent[] inHub = [Held(7), Held(8), Held(9)];
        Start.Resume start = JoinedCheckpointTests.Resume(5);
        object[] rest =
        [
            Event(8, ReadOrigin.Files, mergeTime: 8000),
            SwitchBehind(8),
            Event(9, ReadOrigin.Live, mergeTime: 9000),
        ];
        (await ReadUpToAsync(files, inHub, start, last: 9)).ShouldBe([
            new Gap(GapReason.FilesPositionMissing, JoinedStartTests.Position(5), JoinedStartTests.Position(7)),
            Event(7, ReadOrigin.Files, mergeTime: 7000),
            .. rest,
        ]);

        Checkpoint checkpoint = await StopBehindAsync(files, inHub, start, number: 7);
        List<object> again = await ReadUpToAsync(files, inHub, checkpoint.ToStart(pastUnreadable: false), last: 9);

        again.ShouldBe(rest);
    }
}
