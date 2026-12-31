using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of a partition's files and its hub that starts at or after an offset (ITEM-19, decision 0119). The hub is looked at first, and the files only if it doesn't have the event. In a file,
/// the event with the number n has an offset of its own, and so it has in the hub.
/// </summary>
public sealed class JoinedOffsetTests
{
    internal static string OffsetOf(long number) => FileSketch.OffsetOf($"{number}");

    private static EventPosition Position(long number) => new(number, FileSketch.Moment.AddSeconds(number));

    private static Task PlayAsync(
        Start start,
        string[] files,
        IHubConnector hub,
        Func<PartitionReader, Task> read,
        SetClock? clock = null,
        CancellationTokenSource? program = null
    ) => PlayAsync(start, EntriesOf(files), hub, read, clock, program);

    private static Task PlayAsync(
        Start start,
        StoredEntry[] files,
        IHubConnector hub,
        Func<PartitionReader, Task> read,
        SetClock? clock = null,
        CancellationTokenSource? program = null
    ) =>
        StoredPartition.JoinAsync(
            files,
            new PartitionRead
            {
                Start = start,
                HubQuestion = new NothingGone(),
                Stop = program?.Token ?? TestContext.Current.CancellationToken,
            },
            hub,
            most: 100,
            clock ?? new SetClock(),
            (reader, _) => read(reader.ShouldNotBeNull())
        );

    /// <summary>The hub has the event, so the read is live from there on. No switch is reported: nothing came from a file.</summary>
    [Theory]
    [InlineData(false, "3 4")]
    [InlineData(true, "4")]
    public async Task ReadAsync_TheHubHasTheOffset_GoesLive(bool isAfter, string expected)
    {
        HubStandIn hub = HubWith(Held(2), Held(3), Held(4));
        Start start = isAfter ? new Start.AfterOffset(OffsetOf(3)) : new Start.AtOffset(OffsetOf(3));

        await PlayAsync(start, ["1 2 3"], hub, async reader =>
            await ShouldGiveAsync(reader, ReadOrigin.Live, [.. expected.Split(' ').Select(long.Parse)])
        );

        hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.At(OffsetOf(3)));
    }

    /// <summary>The hub has removed the event. The files have it, and nothing stays open at the hub while they are read.</summary>
    [Theory]
    [InlineData(false, "2 3")]
    [InlineData(true, "3")]
    public async Task ReadAsync_OnlyTheFilesHaveTheOffset_BeginsThere(bool isAfter, string expected)
    {
        HubStandIn hub = HubWith(Held(2), Held(3), Held(4));
        hub.Partition().AgeOut(2);
        Start start = isAfter ? new Start.AfterOffset(OffsetOf(2)) : new Start.AtOffset(OffsetOf(2));

        await PlayAsync(start, ["1 2 3"], hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, [.. expected.Split(' ').Select(long.Parse)]);
            hub.OpenReceivers.ShouldBe(0);
            await ShouldSwitchAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
        });
    }

    /// <summary>The hub has nothing from the offset on, so it says nothing. After the answer time, the files are searched.</summary>
    [Fact]
    public async Task ReadAsync_TheHubSaysNothing_SearchesTheFilesAfterTheAnswerTime()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        hub.Partition().AgeOut(2);
        SetClock clock = new();

        await PlayAsync(new Start.AtOffset(OffsetOf(1)), ["1 2"], hub, clock: clock, read: async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (hub.OpenCalls == 1 && clock.Waiting > 0) || waiting.IsCompleted);
            clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            clock.Advance(TimeSpan.FromTicks(1));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Files, 1));
        });
    }

    /// <summary>
    /// The hub has another event under the number of the one that the files have. One gap item says so, and the read goes on in the files. After the offset, the program knows of that
    /// event.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubHasAnotherEventUnderItsNumber_GivesOneGapItem(bool isAfter)
    {
        HubStandIn hub = HubWith(Held(1, offset: OffsetOf(2)), Held(2, later: 5, offset: OffsetOf(3)));
        hub.Partition().AgeOut(1);

        Start start = isAfter ? new Start.AfterOffset(OffsetOf(2)) : new Start.AtOffset(OffsetOf(2));

        await PlayAsync(start, ["1 2 3"], hub, async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(
                new Gap(GapReason.PositionMismatch, isAfter ? Position(2) : null, Position(isAfter ? 3 : 2))
            );
            await ShouldGiveAsync(reader, ReadOrigin.Files, isAfter ? [3] : [2, 3]);
        });
    }

    /// <summary>
    /// The files have the event, and the next one lies behind a step between two files, so a gap item is the first thing that they give. The one for the hub's other event comes before it,
    /// and neither takes the other one's place.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheFilesBeginWithAGapItem_ComesBehindTheOneForTheHub()
    {
        HubStandIn hub = HubWith(Held(1, offset: OffsetOf(2)), Held(2, later: 5, offset: OffsetOf(3)));
        hub.Partition().AgeOut(1);

        await PlayAsync(new Start.AfterOffset(OffsetOf(2)), ["1 2", "5 6"], hub, static async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(2), Position(5)));
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(2), Position(5)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5, 6);
        });
    }

    /// <summary>Behind the event, a file can't be had. The gap item for the hub's other event comes all the same, and names no next event, since there is none in hand.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesFailBehindTheEvent_TheGapItemNamesNoNextOne()
    {
        HubStandIn hub = HubWith(Held(1, offset: OffsetOf(2)), Held(2, later: 5, offset: OffsetOf(3)));
        hub.Partition().AgeOut(1);
        StoredEntry[] files = EntriesOf("1 2", "3");
        files[1] = files[1] with { State = EntryState.Gone };

        await PlayAsync(new Start.AfterOffset(OffsetOf(2)), files, hub, static async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(2), NextFound: null));
            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.Gone);
        });
    }

    /// <summary>For the offset, the hub has given event 5. The files step over it, so the gap item says that the hub had it.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesStepOverTheHubsEvent_TheGapItemSaysThatItIsKnown()
    {
        HubStandIn hub = HubWith(Held(2), Held(5), Held(6));
        hub.Partition().AgeOut(2);

        await PlayAsync(new Start.AtOffset(OffsetOf(2)), ["1 2", "6 7"], hub, static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(2), Position(6)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
        });
    }

    /// <summary>A file that can't be read may have had the event. The search goes past it, and the error names it.</summary>
    [Fact]
    public async Task ReadAsync_AFileOfTheSearchCannotBeRead_IsNamedInTheError()
    {
        HubStandIn hub = HubWith(Held(3), Held(4));
        hub.Partition().AgeOut(3);
        StoredEntry[] files = EntriesOf("1 2", "3");
        files[1] = files[1] with { Bytes = [1, 2, 3] };

        await PlayAsync(new Start.AtOffset(OffsetOf(3)), files, hub, async reader =>
        {
            OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
            failure.Files.UnreadFiles.ShouldBe([files[1].Name]);
        });
    }

    /// <summary>
    /// During the search, a request for a file fails for good. The file can be sound, so nobody can say whether the files have the offset. The error is that of the request, though a later file has
    /// the event.
    /// </summary>
    [Fact]
    public async Task ReadAsync_ARequestOfTheSearchFails_EndsWithThat()
    {
        HubStandIn hub = HubWith(Held(3), Held(4));
        hub.Partition().AgeOut(3);
        StoredEntry[] files = EntriesOf("1 2", "3");

        await StoredPartition.JoinAsync(
            files,
            new PartitionRead
            {
                Start = new Start.AtOffset(OffsetOf(3)),
                HubQuestion = new NothingGone(),
                Answer = (name, _) => files[0].IsNamed(name) ? StoredPartition.Refusal(503, "ServerBusy") : null,
            },
            hub,
            most: 100,
            new SetClock(),
            async (reader, _) =>
            {
                PartitionFailure failure = await ShouldFailAsync(reader.ShouldNotBeNull());
                StorageFilesFailure ofFiles = failure.Files.ShouldNotBeNull();
                (ofFiles.Kind, ofFiles.FileName).ShouldBe((FileFailureKind.RequestFailed, files[0].Name));
                failure.Offset.ShouldBeNull();
            }
        );
    }

    /// <summary>In the hub, an earlier event has the offset. That is no sign of anything missing, and the read begins with the event that has the number too.</summary>
    [Fact]
    public async Task ReadAsync_TheHubHasTheOffsetAtALowerNumber_BeginsInTheFiles()
    {
        HubStandIn hub = HubWith(Held(1, offset: OffsetOf(2)), Held(3), Held(4));

        await PlayAsync(new Start.AtOffset(OffsetOf(2), Number: 2), ["1 2 3"], hub, static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            await ShouldSwitchAsync(reader, 3);
        });
    }

    /// <summary>
    /// The start is at the offset of event 3, and names the number 7. The error says that the hub has given an event, and names the first one that has the offset and another number: the
    /// hub's one goes before the files' one.
    /// </summary>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, 4L)]
    [InlineData(false, true, 3L)]
    [InlineData(true, true, 4L)]
    public async Task ReadAsync_NobodyHasTheOffsetAndTheNumber_EndsWithWhatWasMet(
        bool isInHub,
        bool isInFiles,
        long? other
    )
    {
        HubStandIn hub = HubWith(Held(3), Held(4, offset: isInHub ? OffsetOf(3) : null));
        hub.Partition().AgeOut(3);
        string[] files = [isInFiles ? "1 2 3" : "1 2"];

        await PlayAsync(new Start.AtOffset(OffsetOf(3), Number: 7), files, hub, async reader =>
        {
            OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
            (failure.Hub, failure.OtherNumber, failure.Files.UnreadCount).ShouldBe(
                (OffsetAnswer.AnotherEvent, other, 0)
            );
        });

        hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>There is no file at all, and the hub says nothing. So the event can still be in the hub.</summary>
    [Fact]
    public async Task ReadAsync_NoFilesAndASilentHub_EndsAndSaysThatTheHubGaveNoAnswer()
    {
        HubStandIn hub = HubWith(Held(1));
        hub.Partition().AgeOut(1);
        SetClock clock = new();

        await PlayAsync(new Start.AfterOffset(OffsetOf(1)), (string[])[], hub, clock: clock, read: async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (hub.OpenCalls == 1 && clock.Waiting > 0) || waiting.IsCompleted);
            clock.Advance(StoredPartition.AnswerTime);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
            OffsetNotFound failure = (await ShouldFailAsync(reader)).Offset.ShouldNotBeNull();
            (failure.Hub, failure.OtherNumber).ShouldBe((OffsetAnswer.Nothing, null));
        });
    }

    /// <summary>The files have the event as their last one, and the hub doesn't have it. The read can't wait there yet, and says so. It doesn't say that nobody has the event.</summary>
    [Fact]
    public async Task ReadAsync_NothingIsBehindTheOffset_EndsWithAnErrorThatNamesIt()
    {
        HubStandIn hub = HubWith(Held(3), Held(4));
        hub.Partition().AgeOut(3);

        await PlayAsync(new Start.AfterOffset(OffsetOf(3)), ["1 2 3"], hub, static async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { NothingBehind = Position(3) })
        );
    }

    /// <summary>The identity has no right to read there. That is the hub's error, and no file is searched.</summary>
    [Fact]
    public async Task ReadAsync_TheHubRefuses_EndsWithItsError()
    {
        await PlayAsync(new Start.AtOffset(OffsetOf(2)), ["1 2 3"], new RefusingHub(), static async reader =>
        {
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.Hub.ShouldNotBeNull().OffsetNotFound.ShouldBeNull();
            failure.Offset.ShouldBeNull();
        });
    }

    private sealed class RefusingHub : IHubConnector
    {
        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Task.FromResult(new HubOpening(new HubEnding(HubEndingKind.RightRefused, HubStep.OpeningLink)));
    }

    /// <summary>
    /// The program cancels while the hub is asked. The read ends with that for good, and nothing stays open. Without a file, no request comes after the look, and the read must not say
    /// that nobody has the offset.
    /// </summary>
    [Theory]
    [InlineData("1 2")]
    [InlineData(null)]
    public async Task ReadAsync_CancelledDuringTheLook_IsCancelledForGood(string? file)
    {
        HubStandIn hub = HubWith(Held(1));
        hub.Partition().AgeOut(1);
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        string[] files = file is null ? [] : [file];

        await PlayAsync(new Start.AtOffset(OffsetOf(1)), files, hub, program: program, read: async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
            await program.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(waiting));
            await ShouldThrowAsync<OperationCanceledException>(reader);
        });

        hub.OpenReceivers.ShouldBe(0);
    }
}
