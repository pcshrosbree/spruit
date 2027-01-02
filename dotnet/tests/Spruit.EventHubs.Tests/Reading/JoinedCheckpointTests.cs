using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the shared cases (<see cref="SwitchCaseTests"/>) don't show of a read of files and hub that goes on from a checkpoint: a hub that says nothing or refuses, a file that can't be read, and
/// events that can't be held against each other (decisions 0076 and 0177).
/// </summary>
public sealed class JoinedCheckpointTests
{
    private const string Unreadable = "!Damaged";

    /// <summary>It refuses each receiver.</summary>
    private sealed class Refusing : IHubConnector
    {
        public static HubEnding Refusal { get; } = new(HubEndingKind.RightRefused, HubStep.OpeningLink);

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Task.FromResult(new HubOpening(Refusal));
    }

    /// <summary>There is no memory for a question.</summary>
    private sealed class NoMemoryToAsk : IHubQuestion
    {
        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop) =>
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
            throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
    }

    private static EventPosition Position(long number, long later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number).AddMilliseconds(later));

    /// <summary>With the offset that a file and the hub give to each event with this number.</summary>
    private static Reference Whole(EventPosition at) => new(at, FileSketch.OffsetOf($"{at.SequenceNumber}"));

    private static HistoriesDiffer InBoth(EventPosition inFiles, EventPosition inHub) =>
        new(Whole(inFiles), ReadOrigin.Files, Whole(inHub), ReadOrigin.Live);

    /// <summary>No receiver ever opens, as behind a firewall that drops everything.</summary>
    private sealed class Unreachable : IHubConnector
    {
        public bool IsAsked { get; private set; }

        public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            IsAsked = true;
            await never.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Tcp));
        }
    }

    /// <summary>
    /// Something waits, and for longer than an answer may take. One look says both: between two of them, the only timer could go, and nothing would wait at all.
    /// </summary>
    private static bool WaitsForLong(SetClock clock) => clock.Next > StoredPartition.AnswerTime;

    /// <summary>The event of the checkpoint is the one that a file or the hub has under this number.</summary>
    internal static Start.Resume Resume(long number, bool isDue = false, long? mergeTime = null) =>
        new(
            new Reference(Position(number), FileSketch.OffsetOf($"{number}")),
            isDue,
            mergeTime is { } time ? FileSketch.Moment.AddMilliseconds(time) : null,
            PastUnreadable: false
        );

    /// <summary>The hub has had these events, and has removed all up to this number.</summary>
    private static HubStandIn HubWithout(long gone, params HeldEvent[] had)
    {
        HubStandIn hub = HubWith(had);
        hub.Partition().AgeOut(gone);
        return hub;
    }

    private static ScriptedQuestion Names(long newest, long later = 0, string? offset = null)
    {
        HeldEvent last = Held(newest, later, offset);
        ScriptedQuestion question = new();
        question.Answer(
            new RangeReply(
                QuestionWay.Https,
                new RangeAnswer(new PartitionRange(newest, newest, last.Offset, last.Time))
            )
        );
        return question;
    }

    private static Gap Missing(GapReason reason, long? lastKnown, EventPosition? next) =>
        new(reason, lastKnown is { } number ? Position(number) : null, next);

    /// <summary>The checkpoint's event is in the files. So the read needs nothing of the hub.</summary>
    [Theory]
    [InlineData(false, "6")]
    [InlineData(true, "5 6")]
    public async Task ReadAsync_TheFilesHoldTheEvent_AsksNobody(bool isDue, string first)
    {
        ScriptedQuestion question = new();
        Stage stage = new(["3 4 5 6", "7"], HubWith(Held(5), Held(6), Held(7)), question);

        await stage.PlayAsync(Resume(5, isDue), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, [.. first.Split(' ').Select(long.Parse)]);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
        });

        (question.Asked, stage.Hub.Openings.Count).ShouldBe((0, 0));
    }

    /// <summary>
    /// The files end with the checkpoint's event, and the hub no longer has that. The next file goes on right behind it. The merge time goes on from the checkpoint's, if the program has had the event.
    /// </summary>
    [Theory]
    [InlineData(null, 6000)]
    [InlineData(60_000L, 60_000)]
    public async Task ReadAsync_TheFilesEndWithTheEventAndOneMoreComes_GoesOnThere(long? mergeTime, long wanted)
    {
        List<StoredEntry> files = [.. EntriesOf("4 5")];
        SetClock clock = new();

        await StoredPartition.JoinAsync(
            files,
            new PartitionRead { Start = Resume(5, mergeTime: mergeTime) },
            HubWithout(5, Held(5), Held(6), Held(7)),
            most: 100,
            clock,
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(clock) || waiting.IsCompleted);
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                files.Add(EntriesOf("4 5", "6 7")[1]);
                clock.Advance(StoredPartition.Wait.BetweenLists);

                (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure} {reader.Gap}");
                (reader.Origin, reader.Events[0].SequenceNumber, reader.Events[0].MergeTime).ShouldBe(
                    (ReadOrigin.Files, 6, FileSketch.Moment.AddMilliseconds(wanted))
                );
            }
        );
    }

    /// <summary>The hub has the checkpoint's event and goes past the one with which the files go on. That can't stay unsaid.</summary>
    [Fact]
    public async Task ReadAsync_TheHubHasTheEventAndLacksTheFilesNextOne_DoesNotPassOverThat()
    {
        Stage stage = new(["7"], HubWith(Held(5), Held(8)));

        await stage.PlayAsync(Resume(5), static reader =>
            PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 5, 8)
        );
    }

    /// <summary>Neither has the event, and the hub says nothing in time. Behind the checkpoint, the item comes also in front of the next number. At the checkpoint, its own event is missing too.</summary>
    [Theory]
    [InlineData("6 7", false, 6)]
    [InlineData("7", false, 7)]
    [InlineData("6 7", true, 6)]
    public async Task ReadAsync_TheHubIsSilentAndTheFilesGoOn_SaysSoAndGoesOnInTheFiles(
        string file,
        bool isDue,
        long next
    )
    {
        Stage stage = new([file], HubWithout(7, Held(5), Held(7)));

        await stage.PlayAsync(Resume(5, isDue), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(Missing(GapReason.FilesPositionMissing, isDue ? null : 5, Position(next)));
            stage.Hub.OpenReceivers.ShouldBe(0);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Files, next));
        });
    }

    /// <summary>A program that stops between the item and the next event has the same checkpoint, so it hears of the gap again.</summary>
    [Fact]
    public async Task ReadAsync_StartsAgainBehindTheGapItem_GivesItAgain()
    {
        for (int run = 0; run < 2; run++)
        {
            Stage stage = new(["7 8"], HubWithout(6, Held(5), Held(7), Held(8)));

            await stage.PlayAsync(Resume(5), static reader =>
                ShouldGiveGapAsync(reader, Missing(GapReason.FilesPositionMissing, 5, Position(7)))
            );
        }
    }

    /// <summary>The files end before the event, or there are none, and the hub is silent. That is a quiet partition, and no failure. If an event comes, the item comes before it.</summary>
    [Theory]
    [InlineData(false, "3 4")]
    [InlineData(true, "3 4")]
    [InlineData(false)]
    public async Task ReadAsync_TheHubIsSilentAndTheFilesEndBefore_WaitsInTheHub(bool isDue, params string[] files)
    {
        Stage stage = new(files, HubWithout(5, Held(5)));

        await stage.PlayAsync(Resume(5, isDue), async reader =>
        {
            Task<PartitionItem> waiting = await StillWaitsAsync(stage, reader);
            stage.Hub.Partition().Arrive(Held(8));

            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(GapReason.LivePositionMissing, isDue ? null : 5, Position(8)));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });

        stage.Hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.At(5));
    }

    /// <summary>Lets the answer time go by. The read waits at the hub before and after.</summary>
    private static async Task<Task<PartitionItem>> StillWaitsAsync(Stage stage, PartitionReader reader)
    {
        Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
        await SignInStage.UntilAsync(() =>
            (stage.Clock.WaitsFor(StoredPartition.AnswerTime) && WaitsAtTheHub()) || waiting.IsCompleted
        );
        int made = stage.Clock.Made;
        stage.Clock.Advance(StoredPartition.AnswerTime);
        // A new timer shows that the look is over. That its limit is gone doesn't: the clock drops that also if nobody hears of it.
        await SignInStage.UntilAsync(() => (stage.Clock.Made > made && WaitsAtTheHub()) || waiting.IsCompleted);
        waiting.IsCompleted.ShouldBeFalse($"{reader.Failure} {reader.Gap}");
        return waiting;

        // The receiver's first call waits for nothing, and its timer is set only behind that. The opening has one for the same moment, which is gone by the first call. So the call is looked at first.
        bool WaitsAtTheHub() => stage.Hub.OpenCalls == 1 && stage.Clock.WaitsFor(LastingReceiver.RepairedAfter);
    }

    /// <summary>Nobody knows whether the hub has the event. So its error comes, also if the files would go on, or if theirs is of another history. No event has come out, and the error names none.</summary>
    [Theory]
    [InlineData("22")]
    [InlineData("3 4")]
    [InlineData("21@9999")]
    // The checkpoint's event is their last one, and hasn't come out in this read.
    [InlineData("19 20")]
    public async Task ReadAsync_TheHubRefusesTheRead_EndsWithItsError(string file)
    {
        Stage stage = new([file], new HubStandIn(), door: new Refusing());

        await stage.PlayAsync(Resume(20), static async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { Hub = LiveFailure.Of(Refusing.Refusal) })
        );
    }

    /// <summary>
    /// The hub has another event under the number of the checkpoint's. That is said first, whatever the files go on with: also if their next event is of another history, or if one of them can't be read.
    /// </summary>
    [Theory]
    [InlineData("22")]
    [InlineData("21@9999")]
    [InlineData("3", Unreadable)]
    public async Task ReadAsync_TheHubHasAnotherEventUnderTheNumber_EndsWithBoth(params string[] files)
    {
        HeldEvent other = Held(20, later: 500);
        Stage stage = new(files, HubWith(other, Held(22)));
        Start.Resume start = Resume(20);

        await stage.PlayAsync(start, async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.PositionMismatch, 20, next: null));
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Hub?.Mismatch).ShouldBe(
                new Mismatch(start.Event, new Reference(new EventPosition(20, other.Time), other.Offset))
            );
            failure.LastSequenceNumber.ShouldBeNull();
        });
    }

    /// <summary>The files hold another event under the number of the checkpoint's, or one with a lower number that is more than ten seconds later. The read ends there, and the hub isn't asked.</summary>
    [Theory]
    [InlineData("5@5500 6")]
    [InlineData("3@15001 8")]
    public async Task ReadAsync_TheFilesShowAnotherHistory_EndsWithoutTheHub(string file)
    {
        Stage stage = new([file], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(Resume(5), static async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.PositionMismatch, 5, next: null));
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Files is not null, failure.Hub, failure.Histories).ShouldBe((true, null, null));
        });

        stage.Hub.Openings.ShouldBeEmpty();
    }

    /// <summary>The files' next event is earlier than the checkpoint's. Up to ten seconds, only a clock went back. With more, it is of another history, and none of it comes out.</summary>
    [Theory]
    [InlineData(10_000, false)]
    [InlineData(9_999, true)]
    public async Task ReadAsync_TheFilesNextEventIsEarlier_EndsIfItIsOfAnotherHistory(long time, bool isOther)
    {
        Stage stage = new([$"21@{time}"], HubWithout(20, Held(20)));
        EventPosition next = new(21, FileSketch.Moment.AddMilliseconds(time));

        await stage.PlayAsync(Resume(20), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Gap);
            if (!isOther)
            {
                reader.Gap.ShouldBe(Missing(GapReason.FilesPositionMissing, 20, next));
                await ShouldGiveAsync(reader, ReadOrigin.Files, 21);
                return;
            }
            reader.Gap.ShouldBe(Missing(GapReason.PositionMismatch, 20, next: null));
            // Nothing stays open for the time that the program takes.
            stage.Hub.OpenReceivers.ShouldBe(0);
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure
                {
                    Histories = new HistoriesDiffer(Whole(Position(20)), KnownIn: null, Whole(next), ReadOrigin.Files),
                }
            );
        });
    }

    /// <summary>The files' next event is of another history, and no receiver opens in time. Nobody knows whether the hub has the checkpoint's event, so its error comes, and not that the two differ.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesNextEventIsOfAnotherHistoryAndTheHubCannotBeReached_EndsWithTheHubsError()
    {
        Unreachable door = new();
        Stage stage = new(["21@9999"], new HubStandIn(), door: door);

        await stage.PlayAsync(Resume(20), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => door.IsAsked)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure { Hub = LiveFailure.Of(new HubEnding(HubEndingKind.GivenUp, HubStep.Name)) }
            );
        });
    }

    /// <summary>The files' next event has no offset that can be used, so it is held against nothing. If the hub has the checkpoint's event, it isn't needed yet. The files end there with their error.</summary>
    [Theory]
    // Of another history, right behind the checkpoint and further on.
    [InlineData("21@9999-o", 21, 9999)]
    [InlineData("22@9999-o", 22, 9999)]
    // Of this one.
    [InlineData("21-o", 21, 21_000)]
    public async Task ReadAsync_TheFilesNextEventCannotBeUsed_SaysWhatIsMissingAndThenWhy(
        string file,
        long number,
        long time
    )
    {
        Stage stage = new([file], HubWithout(20, Held(20)));

        await stage.PlayAsync(Resume(20), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(
                Missing(
                    GapReason.FilesPositionMissing,
                    20,
                    new EventPosition(number, FileSketch.Moment.AddMilliseconds(time))
                )
            );
            await ShouldThrowAsync<CaptureFormatException>(reader);
        });
    }

    [Fact]
    public async Task ReadAsync_TheFilesNextEventCannotBeUsedAndTheHubHasTheCheckpoints_IsLive()
    {
        Stage stage = new(["6-o"], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(Resume(5), static reader => ShouldGiveAsync(reader, ReadOrigin.Live, 6));
    }

    /// <summary>
    /// The files' next event has no time that can be used. The hub has the checkpoint's event, and goes past that one. The files still hold it, so their error ends the read there, and nothing of the hub
    /// comes from behind it. If the hub's answer shows that events are gone there, the gap item comes first.
    /// </summary>
    [Theory]
    [InlineData("6-t", 6, false)]
    [InlineData("6-t", 6, true)]
    // Behind a hole of its own, the files say first that something is missing. The hub has what is there.
    [InlineData("7-t", 7, false)]
    [InlineData("7-t", 7, true)]
    // It is the second one in its block.
    [InlineData("4 7-t", 7, false)]
    public async Task ReadAsync_TheHubGoesPastTheFilesNextEventWithoutATime_SaysSo(
        string file,
        long number,
        bool saysGone
    )
    {
        HeldEvent[] had = number == 6 ? [Held(5), Held(8)] : [Held(5), Held(6), Held(8)];
        ScriptedQuestion question = Answers((saysGone ? 8 : 1, 8));
        Stage stage = new([file], HubWith(had), question);

        await stage.PlayAsync(Resume(5), async reader =>
        {
            if (number == 7)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            }
            // An item is due there anyway, so nobody asks what the hub would say.
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: number - 1, 8);
        });
        question.Asked.ShouldBe(0);
    }

    /// <summary>
    /// The hub is silent, names 7 as its newest event, and has nothing any more. The gap item for that can't name the next event, and it stands for all in front of that one, also for the files' event without a
    /// time.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubLosesAllBehindTheFilesNextEventWithoutATime_GoesOnBehindTheGapItem()
    {
        Stage stage = new(["6-t"], HubWith(Held(5)));

        await stage.PlayAsync(Resume(5), async reader =>
        {
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Hub.OpenCalls == 1 && stage.Clock.Next is not null);
            stage.Hub.Partition().ArriveAndAgeOut(7, Held(6), Held(7));
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(20, "the read never hears of it");
                TimeSpan? next = null;
                await SignInStage.UntilAsync(() =>
                    asked.IsCompleted || (stage.Hub.OpenCalls == 1 && (next = stage.Clock.Next) is not null)
                );
                stage.Clock.Advance(next.GetValueOrDefault());
            }
            (await asked).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(GapReason.LivePositionMissing, 5, next: null));
            stage.Hub.Partition().Arrive(Held(8));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
            reader.Close();
        });
    }

    /// <summary>
    /// A file in front of the one with the next event is damaged, or in the archive tier. The hub has the checkpoint's event, so that file isn't needed. If the hub goes past the next event, the error is the one
    /// for that event, and not the file's.
    /// </summary>
    [Theory]
    [InlineData(EntryState.Sound)]
    [InlineData(EntryState.Archived)]
    internal async Task ReadAsync_AFileInFrontOfTheNextEventCannotBeRead_StillTellsOfTheEvent(EntryState state)
    {
        StoredEntry[] files = EntriesOf("3 4", state is EntryState.Sound ? "!Damaged" : "4", "7-t");
        files[1] = files[1] with { State = state };
        await StoredPartition.JoinAsync(
            files,
            new PartitionRead { Start = Resume(5), HubQuestion = Answers((1, 8)) },
            HubWith(Held(5), Held(6), Held(8)),
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
            }
        );
    }

    /// <summary>The event that can't be read is another one, behind the files' next event. So the hub has gone past that one all the same.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGoesOnWithAnUnreadableEventBehindTheFilesNextOne_TellsOfBoth()
    {
        Stage stage = new(["6-t"], HubWith(Held(5), PartitionReaderTests.Unreadable(7)), Answers((1, 7)));

        await stage.PlayAsync(Resume(5, mergeTime: 5_000), static async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.KnownEventMissing, 5, Position(7)));
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.EventUnreadable, Position(5), NextFound: null, UnreadableEvent: Position(7))
            );
        });
    }

    /// <summary>The hub has the files' next event itself. Its number is all that can be compared, and it settles the matter, also if the hub's copy can't be read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubHasTheFilesNextEventWithoutATime_GoesOnLive(bool isUnreadable)
    {
        Stage stage = new(
            ["6-t"],
            HubWith(Held(5), isUnreadable ? PartitionReaderTests.Unreadable(6) : Held(6), Held(7))
        );

        await stage.PlayAsync(Resume(5), async reader =>
        {
            if (isUnreadable)
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.UnreadableEvent.ShouldBe(Position(6));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6, 7);
        });
    }

    /// <summary>The hub's first event has the number of the files' next one, and another time. Neither can be the one behind the checkpoint for sure.</summary>
    [Theory]
    [InlineData("6 7", true)]
    // Without an offset, the two can't be held against each other.
    [InlineData("6-o", false)]
    public async Task ReadAsync_BothGoOnWithTheSameNumberAndAnotherTime_EndsWithBoth(string file, bool isMismatch)
    {
        Stage stage = new([file], HubWithout(5, Held(5), Held(6, later: 500)));

        await stage.PlayAsync(Resume(5), async reader =>
        {
            if (!isMismatch)
            {
                await ShouldGiveGapAsync(reader, Missing(GapReason.FilesPositionMissing, 5, Position(6)));
                await ShouldThrowAsync<CaptureFormatException>(reader);
                return;
            }
            await ShouldGiveGapAsync(reader, Missing(GapReason.PositionMismatch, 5, next: null));
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure { Histories = InBoth(Position(6), Position(6, later: 500)) }
            );
        });
    }

    /// <summary>The hub's first event has a lower number than the files' next one, and is later. With more than ten seconds, the two are of two histories. What is wrong in the file behind its next event isn't needed by then.</summary>
    [Theory]
    [InlineData("8", 12_000, false)]
    [InlineData("8", 12_001, true)]
    [InlineData("8 7", 12_001, true)]
    public async Task ReadAsync_TheHubGoesOnBeforeTheFilesAndIsLater_EndsIfThereAreTwoHistories(
        string file,
        long later,
        bool isOther
    )
    {
        Stage stage = new([file], HubWithout(5, Held(5), Held(6, later)));

        await stage.PlayAsync(Resume(5), async reader =>
        {
            if (!isOther)
            {
                await ShouldGiveGapAsync(reader, Missing(GapReason.LivePositionMissing, 5, Position(6, later)));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                return;
            }
            await ShouldGiveGapAsync(reader, Missing(GapReason.PositionMismatch, 5, next: null));
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure { Histories = InBoth(Position(8), Position(6, later)) }
            );
        });
    }

    /// <summary>The hub goes on in front of the files' next event, and then past it. The reader knows of that one, so it doesn't stay unsaid.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGoesOnBeforeTheFilesAndPassesTheirEvent_DoesNotPassOverThat()
    {
        Stage stage = new(["8"], HubWithout(5, Held(5), Held(6), Held(9)));

        await stage.PlayAsync(Resume(5), static async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.LivePositionMissing, 5, Position(6)));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 9);
        });
    }

    /// <summary>The files go on in front of the hub's first event, and lack that one between two files. The reader has seen it in the hub, so the gap item says that it is missing.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesGoOnBeforeTheHubAndLackItsEvent_SaysThatItIsMissing()
    {
        Stage stage = new(["6", "9"], HubWithout(5, Held(5), Held(8), Held(9)));

        await stage.PlayAsync(Resume(5), static async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.FilesPositionMissing, 5, Position(6)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6);
            await ShouldGiveGapAsync(reader, Missing(GapReason.KnownEventMissing, 6, Position(9)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9);
        });
    }

    /// <summary>The event could be in the file that can't be read. But the hub has it, so the read doesn't need that file.</summary>
    [Fact]
    public async Task ReadAsync_AFileCannotBeReadAndTheHubHasTheEvent_IsLive()
    {
        Stage stage = new(["3", Unreadable, "8"], HubWith(Held(5), Held(6), Held(7), Held(8)));

        await stage.PlayAsync(Resume(5), static reader => ShouldGiveAsync(reader, ReadOrigin.Live, 6, 7, 8));
    }

    /// <summary>The files go on with the next number, so nothing can be missing in the file that can't be read.</summary>
    [Fact]
    public async Task ReadAsync_AFileCannotBeReadAndTheFilesGoOnWithTheNextNumber_SaysNothing()
    {
        Stage stage = new(["3", Unreadable, "6 7"], HubWithout(6, Held(5), Held(7)));

        await stage.PlayAsync(Resume(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>The same, but the hub has another event under that number, or the files' one is of another history. Then it isn't the next one.</summary>
    [Theory]
    [InlineData("21", 21)]
    [InlineData("21@9999", 22)]
    public async Task ReadAsync_AFileCannotBeReadAndTheNextNumberIsOfAnotherHistory_EndsWithBoth(
        string file,
        long firstOfHub
    )
    {
        Stage stage = new(["3", Unreadable, file], HubWithout(20, Held(20), Held(firstOfHub, later: 500)));

        await stage.PlayAsync(Resume(20), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(GapReason.PositionMismatch, 20, next: null));
            (await ShouldFailAsync(reader)).Histories.ShouldBe(
                firstOfHub == 21
                    ? InBoth(Position(21), Position(21, later: 500))
                    : new HistoriesDiffer(
                        Whole(Position(20)),
                        KnownIn: null,
                        Whole(new EventPosition(21, FileSketch.Moment.AddMilliseconds(9999))),
                        ReadOrigin.Files
                    )
            );
        });
    }

    /// <summary>
    /// The last file can't be read, and nothing comes from the hub. It names the checkpoint's event as its newest one, so nothing is missing: the read waits. It is asked only now, since an older
    /// answer says nothing of the files that were listed. The next event needs no gap item, though the hub no longer has the one that it named.
    /// </summary>
    [Theory]
    [InlineData(EntryState.Sound, "3", Unreadable)]
    [InlineData(EntryState.Archived, "3 4 5")]
    public async Task ReadAsync_TheLastFileCannotBeReadAndTheHubNamesTheEvent_Waits(
        EntryState state,
        params string[] files
    )
    {
        ScriptedQuestion question = Names(5);
        Stage stage = new(files, HubWithout(5, Held(5)), question);

        await stage.PlayAsync(
            Resume(5),
            async reader =>
            {
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() =>
                    (stage.Clock.Waiting > 0 && stage.Hub.OpenCalls == 1) || waiting.IsCompleted
                );
                question.Asked.ShouldBe(0);
                stage.Clock.Advance(StoredPartition.AnswerTime);
                await SignInStage.UntilAsync(() =>
                    (question.Answered == 1 && stage.Hub.OpenCalls == 1) || waiting.IsCompleted
                );
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                stage.Hub.Partition().Arrive(Held(6));

                (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure} {reader.Gap}");
                (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Live, 6));
            },
            state
        );
    }

    /// <summary>
    /// The hub has confirmed the checkpoint's event: it has given that, or named it as its newest one. Then the link breaks before anything new has come, and the hub no longer holds the event. That
    /// confirmation counts no more (0177, point 4). If the new receiver brings nothing in time and the hub names the event again, nothing is missing. If the next event comes before that, the gap item
    /// comes in front of it, though its number is the next one.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ReadAsync_TheLinkBreaksBehindAConfirmation_MakesItAnew(bool wasGiven, bool comesFirst)
    {
        HubStandIn hub = wasGiven ? HubWith(Held(5)) : HubWithout(5, Held(5));
        SetClock clock = new();
        PartitionRead how = new()
        {
            Start = Resume(5),
            HubQuestion = hub,
            HubStrategy = LiveCaseTests.OneMoreTry(),
        };

        await StoredPartition.JoinAsync(
            wasGiven ? EntriesOf("3 4") : EntriesOf("3", Unreadable),
            how,
            hub,
            most: 100,
            clock,
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => (clock.Waiting > 0 && hub.OpenCalls == 1) || waiting.IsCompleted);
                if (!wasGiven)
                {
                    clock.Advance(StoredPartition.AnswerTime);
                    await SignInStage.UntilAsync(() =>
                        (hub.Questions == 1 && hub.OpenCalls == 1) || waiting.IsCompleted
                    );
                }
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure} {reader.Gap}");
                int openings = hub.Openings.Count;
                hub.BreakAnd(() => hub.Partition().ArriveAndAgeOut(5, comesFirst ? [Held(6)] : []));
                await SignInStage.UntilAsync(() =>
                    (hub.Openings.Count > openings && hub.OpenCalls == 1) || waiting.IsCompleted
                );
                if (!comesFirst)
                {
                    waiting.IsCompleted.ShouldBeFalse($"{reader.Failure} {reader.Gap}");
                    int asked = hub.Questions;
                    clock.Advance(StoredPartition.AnswerTime);
                    // An event that comes together with the answer goes first. Once the answer has been heard, the next timer has longer to go than an answer may take.
                    await SignInStage.UntilAsync(() =>
                        (hub.Questions > asked && hub.OpenCalls == 1 && WaitsForLong(clock)) || waiting.IsCompleted
                    );
                    waiting.IsCompleted.ShouldBeFalse($"{reader.Failure} {reader.Gap}");
                    hub.Partition().Arrive(Held(6));
                }
                PartitionItem first = await SignInStage.SoonAsync(waiting);
                if (comesFirst)
                {
                    first.ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                    reader.Gap.ShouldBe(Missing(GapReason.LivePositionMissing, 5, Position(6)));
                    first = await reader.ReadAsync();
                }
                first.ShouldBe(PartitionItem.Events, $"{reader.Failure} {reader.Gap}");
                (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Live, 6));
            }
        );
    }

    /// <summary>The hub's newest event is the checkpoint's but for its offset. That is probably the same one, and the program hears of it at once.</summary>
    [Fact]
    public async Task ReadAsync_TheLastFileCannotBeReadAndTheHubNamesAProbableMatch_SaysSoAndWaits()
    {
        Stage stage = new(["3", Unreadable], HubWithout(5, Held(5)), Names(5, offset: "another"));

        await stage.PlayAsync(Resume(5), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(Missing(GapReason.PositionUnproven, 5, next: null));
            // The read goes on there, and that one item is enough.
            stage.Hub.Partition().Arrive(Held(6));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>Something can be missing in the file that can't be read, and nobody has it: the hub names another newest event, or the checkpoint's one is still due.</summary>
    [Theory]
    [InlineData(6, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    public async Task ReadAsync_TheLastFileCannotBeReadAndTheHubProvesNothing_EndsWithTheFilesError(
        long newest,
        bool isDue
    )
    {
        ScriptedQuestion question = Names(newest);
        Stage stage = new(["3", Unreadable], HubWithout(5, Held(5)), question);

        await stage.PlayAsync(Resume(5, isDue), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (stage.Clock.Waiting > 0 && stage.Hub.OpenCalls == 1) || waiting.IsCompleted
            );
            stage.Clock.Advance(StoredPartition.AnswerTime);
            await Should.ThrowAsync<CaptureFormatException>(() => SignInStage.SoonAsync(waiting));
            await ShouldThrowAsync<CaptureFormatException>(reader);
            stage.Hub.OpenReceivers.ShouldBe(0);
        });

        question.Asked.ShouldBe(isDue ? 0 : 1);
    }

    /// <summary>The hub names another event under the checkpoint's number. So it has another history than the checkpoint, and that goes before the files' error (ITEM-19).</summary>
    [Fact]
    public async Task ReadAsync_TheLastFileCannotBeReadAndTheHubNamesAnotherEvent_EndsWithTheMismatch()
    {
        ScriptedQuestion question = Names(5, later: 500);
        Stage stage = new(["3", Unreadable], HubWithout(5, Held(5)), question);

        await stage.PlayAsync(Resume(5), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(Missing(GapReason.PositionMismatch, 5, next: null));
            // Nobody needs the hub any more, also if the program doesn't ask again.
            stage.Hub.OpenReceivers.ShouldBe(0);
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure
                {
                    Hub = LiveFailure.Of(new Mismatch(Whole(Position(5)), Whole(Position(5, later: 500)))),
                }
            );
        });

        question.Asked.ShouldBe(1);
    }

    /// <summary>The program's strategy throws over the question for the newest event, or memory runs out for it. The program hears of that, and not of the file (decision 0200, point 1).</summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public async Task ReadAsync_TheLastFileCannotBeReadAndTheQuestionFails_EndsWithTheQuestion(string what)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        ScriptedQuestion question = new();
        question.Answer(reply);
        Stage stage = new(["3", Unreadable], HubWithout(5, Held(5)), question);

        await stage.PlayAsync(Resume(5), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { Hub = LiveFailure.Of(reply) });
            stage.Hub.OpenReceivers.ShouldBe(0);
        });

        question.Asked.ShouldBe(1);
    }

    /// <summary>The hub or the files have a later event, but not the next one. So the checkpoint's newest event proves nothing, and the hub isn't asked for it.</summary>
    [Theory]
    [InlineData(7)]
    [InlineData(null, "8")]
    public async Task ReadAsync_AFileCannotBeReadAndSomethingLaterIsThere_EndsWithTheFilesError(
        int? inHub,
        params string[] behind
    )
    {
        ScriptedQuestion question = Names(5);
        HubStandIn hub = inHub is { } number ? HubWithout(5, Held(5), Held(number)) : HubWithout(5, Held(5));
        Stage stage = new(["3", Unreadable, .. behind], hub, question);

        await stage.PlayAsync(Resume(5), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (stage.Clock.Waiting > 0 && hub.OpenCalls == 1) || waiting.IsCompleted);
            stage.Clock.Advance(StoredPartition.AnswerTime);
            await Should.ThrowAsync<CaptureFormatException>(() => SignInStage.SoonAsync(waiting));
            hub.OpenReceivers.ShouldBe(0);
        });

        question.Asked.ShouldBe(0);
    }

    /// <summary>Memory is lacking for the question about the newest event. The read ends with that, and nothing of the question or the receiver stays: no time runs on.</summary>
    [Fact]
    public async Task ReadAsync_ThereIsNoMemoryForTheQuestion_LeavesNothingOpen()
    {
        Stage stage = new(["3", Unreadable], HubWithout(5, Held(5)), new NoMemoryToAsk());

        await stage.PlayAsync(Resume(5), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (stage.Clock.Waiting > 0 && stage.Hub.OpenCalls == 1) || waiting.IsCompleted
            );
            stage.Clock.Advance(StoredPartition.AnswerTime);
            await Should.ThrowAsync<OutOfMemoryException>(() => SignInStage.SoonAsync(waiting));
            (stage.Clock.Waiting, stage.Hub.OpenReceivers).ShouldBe((0, 0));
        });
    }

    /// <summary>The program cancels while the hub is asked for its newest event. The read ends with that, and not with the files' error. The question is let go of, and no time runs on.</summary>
    [Fact]
    public async Task ReadAsync_CancelledDuringTheQuestionForTheNewestEvent_LeavesNothingOpen()
    {
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        ScriptedQuestion question = new();
        HubStandIn hub = HubWithout(5, Held(5));
        SetClock clock = new();
        PartitionRead how = new()
        {
            Start = Resume(5),
            HubQuestion = question,
            Stop = program.Token,
        };

        await StoredPartition.JoinAsync(EntriesOf("3", Unreadable), how, hub, most: 100, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (clock.WaitsFor(StoredPartition.AnswerTime) && hub.OpenCalls == 1) || waiting.IsCompleted
            );
            clock.Advance(StoredPartition.AnswerTime);
            await SignInStage.UntilAsync(() => question.Asked == 1 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            await program.CancelAsync();

            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(waiting));
            question.Stop.IsCancellationRequested.ShouldBeTrue();
            (clock.Waiting, hub.OpenReceivers).ShouldBe((0, 0));
        });
    }

    /// <summary>The last file is in the archive tier, which is no fault in its content. Its error comes too if the hub gives no answer in time.</summary>
    [Fact]
    public async Task ReadAsync_TheLastFileIsArchivedAndTheHubGivesNoAnswer_EndsWithTheFilesError()
    {
        ScriptedQuestion question = new();
        Stage stage = new(["3 4 5"], HubWithout(5, Held(5)), question);

        await stage.PlayAsync(
            Resume(5),
            async reader =>
            {
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() =>
                    (stage.Clock.Waiting > 0 && stage.Hub.OpenCalls == 1) || waiting.IsCompleted
                );
                stage.Clock.Advance(StoredPartition.AnswerTime);
                await SignInStage.UntilAsync(() =>
                    (question.Asked == 1 && stage.Clock.Waiting > 0) || waiting.IsCompleted
                );
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                stage.Clock.Advance(StoredPartition.AnswerTime);
                (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
                (reader.Failure?.Files?.Obstacle).ShouldBe(FileObstacle.InArchiveTier);
                stage.Hub.OpenReceivers.ShouldBe(0);
            },
            EntryState.Archived
        );
    }
}
