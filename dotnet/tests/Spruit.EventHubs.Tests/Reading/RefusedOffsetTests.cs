using System.Text.RegularExpressions;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedOffsetTests;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;
using static Spruit.EventHubs.Tests.Reading.UnusableFirstEventTests;

#pragma warning disable VSTHRD003 // One test starts the read, does something else meanwhile, and waits for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of files and hub starts at an offset, and the hub can't say whether it has the event: it refuses the offset, can't be asked for it, or gives another event in which something can't be used. The files
/// are searched then (ITEM-19, decisions 0098 and 0184).
/// </summary>
public sealed class RefusedOffsetTests
{
    /// <summary>A hub that knows its events by their numbers alone. Asked for an offset, it ends in these ways, one after the other, and from the last one on always so.</summary>
    private sealed class KnowsNoOffset(HubStandIn hub, params HubEnding[] endings) : IHubConnector
    {
        public List<HubPlace> Asked { get; } = [];

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            Asked.Add(request.Place);
            return request.Place.Kind is HubPlaceKind.AtOffset
                ? Task.FromResult(new HubOpening(endings[Math.Min(Asked.Count, endings.Length) - 1]))
                : hub.OpenAsync(request, stop);
        }
    }

    /// <summary>One hub answers the search for the offset, and another one everything behind that. So the hub can lose an event in between, and still have those around it.</summary>
    private sealed class LosesAnEvent(HubStandIn atOffset, HubStandIn later) : IHubConnector
    {
        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            (request.Place.Kind is HubPlaceKind.AtOffset ? atOffset : later).OpenAsync(request, stop);
    }

    private static HubEnding Refused(HubCondition said = HubCondition.InvalidOffset) =>
        new(HubEndingKind.PlaceRefused, HubStep.OpeningLink, said, 3);

    private static Start StartAt(string offset, bool isAfter, long? number = null) =>
        isAfter ? new Start.AfterOffset(offset, number) : new Start.AtOffset(offset, number);

    private static Task PlayAsync(
        Start start,
        string[] files,
        IHubConnector hub,
        Func<PartitionReader, Task> read,
        IRetryStrategy? strategy = null
    ) =>
        StoredPartition.JoinAsync(
            EntriesOf(files),
            new PartitionRead
            {
                Start = start,
                HubQuestion = new NothingGone(),
                HubStrategy = strategy,
            },
            hub,
            most: 100,
            new SetClock(),
            (reader, _) => read(reader.ShouldNotBeNull())
        );

    /// <summary>The files have the event, so the read begins there. At their end, the hub is asked for the last event by its number, and not for the offset again.</summary>
    [Theory]
    [InlineData(nameof(HubCondition.InvalidOffset), false, "2 3")]
    [InlineData(nameof(HubCondition.InvalidOffset), true, "3")]
    [InlineData(nameof(HubCondition.ArgumentError), false, "2 3")]
    [InlineData(nameof(HubCondition.ArgumentError), true, "3")]
    public async Task ReadAsync_TheHubRefusesTheOffset_BeginsInTheFiles(string condition, bool isAfter, string expected)
    {
        HubStandIn events = HubWith(Held(3), Held(4));
        KnowsNoOffset hub = new(events, Refused(Enum.Parse<HubCondition>(condition)));

        await PlayAsync(StartAt(OffsetOf(2), isAfter), ["1 2 3"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, [.. expected.Split(' ').Select(long.Parse)]);
            events.OpenReceivers.ShouldBe(0);
            await ShouldSwitchAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
        });

        hub.Asked.ShouldBe([HubPlace.At(OffsetOf(2)), HubPlace.At(3)]);
    }

    /// <summary>The first try breaks off, and the second one is refused. It is the same question.</summary>
    [Fact]
    public async Task ReadAsync_TheHubRefusesTheOffsetAtTheSecondTry_BeginsInTheFiles()
    {
        KnowsNoOffset hub = new(
            HubWith(Held(3)),
            new HubEnding(HubEndingKind.ConnectionFailed, HubStep.OpeningLink),
            Refused()
        );

        await PlayAsync(
            new Start.AtOffset(OffsetOf(2)),
            ["1 2 3"],
            hub,
            static reader => ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3),
            new CountedTries(most: 2)
        );

        hub.Asked.ShouldBe([HubPlace.At(OffsetOf(2)), HubPlace.At(OffsetOf(2))]);
    }

    /// <summary>The receiver opens, and the hub ends it before its first event. That is a refusal of the offset too (decision 0184, point 2).</summary>
    [Fact]
    public async Task ReadAsync_TheHubRefusesTheOffsetOnceTheReceiverIsOpen_BeginsInTheFiles()
    {
        HubStandIn hub = HubWith(Held(2));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AtOffset(OffsetOf(2)), ["1 2 3"], hub, async reader =>
        {
            Task reading = ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || reading.IsCompleted);
            hub.OpenCalls.ShouldBe(1);
            hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.At(OffsetOf(2)));
            hub.Partition().EndReceivers(HubEndingKind.PlaceRefused, HubCondition.InvalidOffset);
            await reading;
        });
    }

    /// <summary>Nobody has the event. The error says that the hub has refused the offset, and names the event of the files that has it under another number.</summary>
    [Fact]
    public async Task ReadAsync_TheHubRefusesTheOffsetAndNoFileHasIt_SaysBoth()
    {
        await PlayAsync(
            new Start.AtOffset(OffsetOf(2), Number: 7),
            ["1 2 3"],
            new KnowsNoOffset(HubWith(Held(3)), Refused()),
            static async reader =>
            {
                OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
                (failure.Hub, failure.OtherNumber).ShouldBe((OffsetAnswer.Refused, 2));
            }
        );
    }

    /// <summary>The program's strategy throws as it hears of the refusal. That ends the read, though the files have the event.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtTheRefusal_EndsWithThat()
    {
        InvalidOperationException mistake = new("the program's mistake");

        await PlayAsync(
            new Start.AtOffset(OffsetOf(2)),
            ["1 2 3"],
            new KnowsNoOffset(HubWith(Held(3)), Refused()),
            async reader =>
            {
                LiveFailure failure = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
                failure.Tries.ShouldNotBeNull().Exception.ShouldBe(mistake);
                failure.OffsetNotFound.ShouldBeNull();
            },
            new CountedTries { InEnded = _ => throw mistake }
        );
    }

    /// <summary>The hub can't be asked for such an offset, and a file can hold it all the same (EVENT-5). Nothing of it goes to the hub.</summary>
    [Theory]
    [InlineData("'")]
    [InlineData("\n")]
    public async Task ReadAsync_TheHubCannotBeAskedForTheOffset_BeginsInTheFiles(string end)
    {
        KnowsNoOffset hub = new(HubWith(Held(3), Held(4)), Refused());

        await PlayAsync(new Start.AtOffset(FileSketch.OffsetOf(end)), ["1", $"2#{end} 3"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            hub.Asked.ShouldBeEmpty();
            await ShouldSwitchAsync(reader, 3);
        });

        hub.Asked.ShouldBe([HubPlace.At(3)]);
    }

    /// <summary>The same, and no file has it. The error doesn't say that the hub has refused anything.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("@latest")]
    [InlineData("1'2")]
    [InlineData(@"1\n2")]
    [InlineData(@"1\ud83d2")]
    public async Task ReadAsync_NoFileHasAnOffsetThatTheHubCannotBeAskedFor_SaysThatItWasNotAsked(string escaped)
    {
        string offset = Regex.Unescape(escaped);
        KnowsNoOffset hub = new(HubWith(Held(3)), Refused());

        await PlayAsync(new Start.AfterOffset(offset), ["1 2 3"], hub, static async reader =>
        {
            OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
            (failure.Hub, failure.OtherNumber).ShouldBe((OffsetAnswer.NotAsked, null));
        });

        hub.Asked.ShouldBeEmpty();
    }

    /// <summary>
    /// The hub's first event is 5, which isn't the one, and something in it can't be used. The read begins in the files, and they go past 5 inside a block. Without a time, its own error says so. With one, it is
    /// an event that the reader knows of like any other. Nothing behind 5 comes out.
    /// </summary>
    [Theory]
    [InlineData(Lack.Time, null)]
    [InlineData(Lack.Time, 2L)]
    [InlineData(Lack.Offset, 2L)]
    public async Task ReadAsync_TheFilesPassOverTheHubsOtherEvent_SaysSo(Lack lack, long? number)
    {
        HubStandIn hub = HubWith(Held(2), Lacking(lack, 5), Held(6));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AtOffset(OffsetOf(2), number), ["1 2 | 3 6"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 3);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 3, 6);
        });
    }

    /// <summary>The read begins behind the event with the offset, and its very first event goes past the hub's one already. The item names the event of the start as the last one.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstEventBehindTheOffsetPassesOverTheHubsOne_SaysSo()
    {
        HubStandIn hub = HubWith(Held(2), Lacking(Lack.Time, 5), Held(6));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AfterOffset(OffsetOf(2), Number: 2), ["1 2 6"], hub, async reader =>
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 2, 6)
        );
    }

    /// <summary>The hub's other event has a higher number than the start's one, and its time isn't later. The number says that it comes behind, so the files can't go past it.</summary>
    [Theory]
    [InlineData(-3_000)]
    [InlineData(-4_000)]
    public async Task ReadAsync_TheHubsOtherEventIsLaterByItsNumberAlone_IsMissedAllTheSame(long later)
    {
        HubStandIn hub = HubWith(Held(2), Lacking(Lack.Offset, 5, later), Held(6));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AtOffset(OffsetOf(2), Number: 2), ["1 2 | 3 6"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 3);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 3, 6);
        });
    }

    /// <summary>The files end before the hub's other event, and the live read goes past its number. The reader still knows of it then.</summary>
    [Theory]
    [InlineData(Lack.Time)]
    [InlineData(Lack.Offset)]
    public async Task ReadAsync_TheLiveReadPassesOverTheHubsOtherEvent_SaysSo(Lack lack)
    {
        HubStandIn atOffset = HubWith(Held(2), Lacking(lack, 5));
        atOffset.Partition().AgeOut(2);
        LosesAnEvent hub = new(atOffset, HubWith(Held(3), Held(6)));

        await PlayAsync(new Start.AtOffset(OffsetOf(2), Number: 2), ["1 2 3"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            await ShouldSwitchAsync(reader, 3);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 3, 6);
        });
    }

    /// <summary>The files have that event, so nothing is missing.</summary>
    [Theory]
    [InlineData(Lack.Time, null)]
    [InlineData(Lack.Time, 2L)]
    [InlineData(Lack.Offset, 2L)]
    public async Task ReadAsync_TheFilesHaveTheHubsOtherEvent_GoesOnBehindIt(Lack lack, long? number)
    {
        HubStandIn hub = HubWith(Held(2), Lacking(lack, 5), Held(6));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AfterOffset(OffsetOf(2), number), ["1 2 | 5 | 6"], hub, static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6);
        });
    }

    /// <summary>In the hub, an earlier event has the offset, and no time. That is no sign of anything missing behind the event of the files.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsOtherEventIsAnEarlierOne_IsNotRemembered()
    {
        HubStandIn hub = HubWith(Lacking(Lack.Time, 1, offset: OffsetOf(2)), Held(3));

        await PlayAsync(new Start.AtOffset(OffsetOf(2), Number: 2), ["1 2 3"], hub, static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            await ShouldSwitchAsync(reader, 3);
        });
    }

    /// <summary>No file has the event either. The error names the number that the offset has in the hub.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsOtherEventHasTheOffsetAndNoTime_IsNamedInTheError()
    {
        HubStandIn hub = HubWith(Lacking(Lack.Time, 5));

        await PlayAsync(new Start.AtOffset(OffsetOf(5), Number: 7), ["1 2"], hub, static async reader =>
        {
            OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
            (failure.Hub, failure.OtherNumber).ShouldBe((OffsetAnswer.AnotherEvent, 5));
        });
    }

    /// <summary>The hub's first event can be the one, and something in it can't be used. Its error ends the read, also if a file has the event.</summary>
    [Theory]
    [InlineData(Lack.Time, null)]
    [InlineData(Lack.Time, 5L)]
    [InlineData(Lack.Offset, null)]
    [InlineData(Lack.Offset, 5L)]
    public async Task ReadAsync_TheHubsFirstEventCanBeTheOne_EndsWithItsError(Lack lack, long? number)
    {
        await PlayAsync(new Start.AtOffset(OffsetOf(5), number), ["4 5 6"], HubWith(Lacking(lack, 5)), async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(ErrorOf(lack, 5))
        );
    }
}
