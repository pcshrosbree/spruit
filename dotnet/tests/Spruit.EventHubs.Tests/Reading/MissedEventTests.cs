using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>Whole reads that know of an event which never comes, and what they say of it (decision 0191). The shared cases have the ordinary ones.</summary>
public sealed class MissedEventTests
{
    private static RangeReply Names(long oldest, long newest, long later = 0)
    {
        HeldEvent last = Held(newest, later);
        return new RangeReply(
            QuestionWay.Https,
            new RangeAnswer(new PartitionRange(oldest, newest, last.Offset, last.Time))
        );
    }

    private static ScriptedQuestion Saying(params RangeReply[] replies)
    {
        ScriptedQuestion question = new();
        foreach (RangeReply one in replies)
        {
            question.Answer(one);
        }
        return question;
    }

    /// <summary>A hub that gives all that it holds, wherever a receiver is to begin.</summary>
    private sealed class BeginsEarlier(HubStandIn hub) : IHubConnector
    {
        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            hub.OpenAsync(request with { Place = HubPlace.Beginning }, stop);
    }

    private static Start.AtTime AtTime(double seconds) => new Start.AtTime(FileSketch.Moment.AddSeconds(seconds));

    private static async Task ShouldSayAsync(
        PartitionReader reader,
        GapReason reason,
        EventPosition last,
        EventPosition next
    )
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(new Gap(reason, last, next));
    }

    /// <summary>
    /// The files end with 2. At the start, the hub has shown 5, and then it removes that. So the hub was ahead, and the read goes live once the files have been silent for their time. Otherwise it would list the files for
    /// ever, and nobody would hear of 5 (ITEM-18, "Evidence of a stall").
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasShownALaterEventAtTheStartAndThenRemovedAll_GoesLiveAfterTheSilence()
    {
        SilenceTests.HeldQuestion question = new(BackToFilesTests.Names(5));
        question.Reply(BackToFilesTests.Names(5));
        BackToFilesTests.Stage stage = new() { Question = question, Hub = HubWith(Held(5)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            question.Asked.ShouldBe(0, "nobody has named 5");
            HubStandIn empty = HubWith(Held(5));
            empty.Partition().AgeOut(5);
            stage.Then = empty;
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () =>
                asked.IsCompleted || stage.Clock.GetElapsedTime(0) > StoredPartition.Wait.Silence * 20
            );

            asked.IsCompleted.ShouldBeTrue($"{stage.Clock.GetElapsedTime(0)} have gone by, {stage.Listings} listings");
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            reader.ModeChange.Reason.ShouldBe(ModeChangeReason.FilesStalled);
        });
    }

    /// <summary>
    /// A read of the hub alone. An answer that is too old for the question names another 7 than the one that comes. That one counts at once, and the item comes behind the one for a lost place, if the hub's oldest number
    /// says that the place is lost too.
    /// </summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public async Task ReadAsync_AnAnswerThatIsTooOldNamesAnotherEventThanTheNextOne_SaysSo(long oldest, bool isLost)
    {
        HubStandIn hub = HubWith(Held(5));
        ScriptedQuestion question = Saying(Names(5, 7, later: 1), Names(oldest, 8));
        Stage stage = new([], hub, question);

        await stage.PlayAsync(new Start.Earliest(), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            hub.Partition().Arrive(Held(7), Held(8));
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (
                    question.Answered == 1
                    && stage.Clock.WaitsFor(TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || waiting.IsCompleted
            );
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            if (isLost)
            {
                reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(5), Position(7)));
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            }
            reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(5), Position(7)));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7, 8);
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The hub names 10, then 12, then 14, and gives none of them. The answer at a jump names an event behind it, and must not push out the one that the jump goes past: it counts only from the next delivery on.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesAnEventAtEachJumpAndNeverGivesOne_TellsOfEach()
    {
        HubStandIn hub = HubWith(Held(5), Held(7));
        ScriptedQuestion question = Saying(Names(5, 10), Names(5, 12), Names(5, 14), Names(5, 14));
        Stage stage = new([], hub, question);

        await stage.PlayAsync(new Start.Earliest(), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            hub.Partition().Arrive(Held(9));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 9);
            hub.Partition().Arrive(Held(11));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(9), Position(11));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 11);
            hub.Partition().Arrive(Held(13));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(11), Position(13));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 13);
        });

        question.Asked.ShouldBe(4);
    }

    /// <summary>The hub's oldest event is from before the start. It isn't one of the read, so it takes no place, and the later 14 doesn't push out 10. The same holds for one up to a checkpoint's event.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubNamesAnOldestEventFromBeforeTheStart_RemembersTheLowestToCome(
        bool isAtACheckpoint
    )
    {
        HubStandIn hub = HubWith(Held(3), Held(4));
        RangeReply[] atJumps = [Names(1, 10), Names(1, 14), Names(1, 14)];
        Stage stage = new([], hub, Saying(isAtACheckpoint ? atJumps : [Names(1, 4), .. atJumps]));

        await stage.PlayAsync(
            isAtACheckpoint ? JoinedCheckpointTests.Resume(3, mergeTime: 3_000) : new Start.AtNumber(3),
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, isAtACheckpoint ? [4] : [3, 4]);
                hub.Partition().Arrive(Held(6));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                hub.Partition().Arrive(Held(8));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
                hub.Partition().Arrive(Held(12));
                await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(8), Position(12));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 12);
            }
        );
    }

    /// <summary>
    /// A start at 5. The hub names 5 and 9, and then it has removed 5 to 7, so 8 is the first event. What lies in front of that takes no place any more: 9 is the lowest to come, and the later 14 doesn't push it out.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasNamedAnEventInFrontOfTheFirstOne_RemembersTheLowestBehindThat()
    {
        HubStandIn hub = HubWith(Held(5), Held(8));
        hub.Partition().AgeOut(7);
        Stage stage = new([], hub, Saying(Names(5, 9), Names(8, 14), Names(8, 14)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(8), Requested: 5)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
            hub.Partition().Arrive(Held(10));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(8), Position(10));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>The hub has named another 6 than the one that comes. The item for that is due whatever the hub would say of the jump, so it isn't asked.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGivesAnotherEventThanItHasNamed_SaysSoAndAsksNothing()
    {
        HubStandIn hub = HubWith(Held(4));
        ScriptedQuestion question = Saying(Names(4, 6, later: 1));
        Stage stage = new([], hub, question);

        await stage.PlayAsync(new Start.AtNumber(4), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
            hub.Partition().Arrive(Held(6));
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 4, 6);
        });

        question.Asked.ShouldBe(1);
    }

    /// <summary>
    /// The files end with 2, and the hub goes on with a 7 whose time or offset can't be used. That is no failure of a check by choice: the hub has shown a later event, and the read waits for it in the files. A file
    /// that lacks it has the gap item.
    /// </summary>
    [Theory]
    [InlineData(UnusableFirstEventTests.Lack.Time)]
    [InlineData(UnusableFirstEventTests.Lack.Offset)]
    public async Task ReadAsync_ACheckFindsALaterEventThatCannotBeUsed_RemembersItInTheFiles(
        UnusableFirstEventTests.Lack lack
    )
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            HubStandIn then = HubWith(Held(2), UnusableFirstEventTests.Lacking(lack, 7));
            then.Partition().AgeOut(2);
            stage.Then = then;
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            asked.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Comes("3 8");
            await stage.WaitForAsync(asked);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Count.ShouldBe(1);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 3, 8);
        });
    }

    /// <summary>
    /// Neither the files nor the hub have the checkpoint's event, and the hub goes on with one whose time or offset can't be used. If the files go on with an earlier one, or with the same one, the read goes on there,
    /// and the hub's one has to come. If the hub's one is the earlier one, its error ends the read.
    /// </summary>
    [Theory]
    [InlineData(UnusableFirstEventTests.Lack.Time, "6 9", 6L, 9L)]
    [InlineData(UnusableFirstEventTests.Lack.Offset, "6 9", 6L, 9L)]
    [InlineData(UnusableFirstEventTests.Lack.Time, "8 9", 8L, null)]
    [InlineData(UnusableFirstEventTests.Lack.Offset, "8 9", 8L, null)]
    [InlineData(UnusableFirstEventTests.Lack.Time, "9", null, null)]
    [InlineData(UnusableFirstEventTests.Lack.Offset, "9", null, null)]
    public async Task ReadAsync_AtACheckpointTheHubsNextEventCannotBeUsed_TheEarliestOneCounts(
        UnusableFirstEventTests.Lack lack,
        string file,
        long? first,
        long? missed
    )
    {
        HubStandIn hub = HubWith(Held(5), UnusableFirstEventTests.Lacking(lack, 8));
        hub.Partition().AgeOut(5);
        Stage stage = new([file], hub);

        await stage.PlayAsync(JoinedCheckpointTests.Resume(5), async reader =>
        {
            if (first is not { } number)
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.Reason.ShouldBe(GapReason.LivePositionMissing);
                (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
                return;
            }
            await ShouldSayAsync(reader, GapReason.FilesPositionMissing, Position(5), Position(number));
            if (missed is { } next)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, number);
                await ShouldTellAsync(reader, ReadOrigin.Files, last: number, next);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 8, 9);
        });
    }

    /// <summary>
    /// At a checkpoint, the files go on with a 21 from more than ten seconds before it, so that one is of another history. The hub's 22 can't be used. The files' event counts for nothing, although its number is the lower
    /// one, and the hub's error ends the read.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtACheckpointTheFilesEarlierEventIsOfAnotherHistory_TheHubsErrorComes()
    {
        HubStandIn hub = HubWith(Held(20), UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 22));
        hub.Partition().AgeOut(20);
        Stage stage = new(["21@9999"], hub);

        await stage.PlayAsync(JoinedCheckpointTests.Resume(20), async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.Reason.ShouldBe(GapReason.LivePositionMissing);
            ((await ShouldFailAsync(reader)).Hub?.Error?.SequenceNumber).ShouldBe(22);
        });
    }

    /// <summary>
    /// Neither the files nor the hub have the checkpoint's event, and both go on with an 8, at two different times. The offset of the hub's one can't be used. Nothing says which of the two follows, so the read ends, with the
    /// hub's error.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtACheckpointBothGoOnWithOneNumberAtTwoTimes_TheHubsErrorComes()
    {
        HubStandIn hub = HubWith(
            Held(5),
            UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Offset, 8, later: 1)
        );
        hub.Partition().AgeOut(5);
        Stage stage = new(["8 9"], hub);

        await stage.PlayAsync(JoinedCheckpointTests.Resume(5), async reader =>
        {
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(5), Position(8, later: 1));
            ((await ShouldFailAsync(reader)).Hub?.Error?.SequenceNumber).ShouldBe(8);
        });
    }

    /// <summary>
    /// The same, and the files' 8 has no time. By its number alone, it is the hub's 8. Neither can be used, and a resume goes on in the files then. So their gap item comes, without a next event, and their error ends the read.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtACheckpointBothGoOnWithOneNumberAndNeitherCanBeUsed_TheFilesErrorComes()
    {
        HubStandIn hub = HubWith(Held(5), UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Offset, 8));
        hub.Partition().AgeOut(5);
        Stage stage = new(["8-t 9"], hub);

        await stage.PlayAsync(JoinedCheckpointTests.Resume(5), async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.FilesPositionMissing, Position(5), NextFound: null));
            await ShouldThrowAsync<CaptureFormatException>(reader);
        });
    }

    /// <summary>At a checkpoint, the hub goes on with 7, and the files with an 8 that has no time. The earliest later event comes first. So the read is live, and the 8 is known by its number.</summary>
    [Fact]
    public async Task ReadAsync_AtACheckpointTheFilesNextEventHasNoTimeAndIsBehindTheHubs_GoesLiveAndRemembersIt()
    {
        HubStandIn hub = HubWith(Held(5), Held(7));
        hub.Partition().AgeOut(5);
        Stage stage = new(["8-t 9"], hub);

        await stage.PlayAsync(JoinedCheckpointTests.Resume(5), async reader =>
        {
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(5), Position(7));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            hub.Partition().Arrive(Held(9));
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 7, 9);
        });
    }

    /// <summary>The first delivery begins with 5, so the hub is asked about the 4. Its answer names another 6 than the one that comes right behind the 5, in the same delivery.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstDeliveryHasAnotherEventThanTheAnswerToItNames_SaysSo()
    {
        HubStandIn hub = HubWith(Held(4), Held(5), Held(6));
        hub.Partition().AgeOut(4);
        Stage stage = new([], hub, Saying(Names(4, 5), Names(5, 6, later: 1)));

        await stage.PlayAsync(new Start.AtNumber(4), async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(5), Requested: 4)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 5, 6);
        });
    }

    /// <summary>
    /// A start at second 5. The hub begins earlier than it was asked to, and gives a 9 from before that time. The read begins in the files with 7. So it has to come to the 9, and the files go past it.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtATimeAndTheHubHasGivenAGreaterNumberFromBefore_HasToComeToItInTheFiles()
    {
        HubStandIn hub = HubWith(Held(9, later: -4_100), Held(10));
        Stage stage = new(["7 8 10"], hub, Saying(Names(6, 10), Names(6, 10)), new BeginsEarlier(hub));

        await stage.PlayAsync(AtTime(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 8, 10);
        });
    }

    /// <summary>
    /// A start at second 15, and the read begins with the files' 5. From before it, the files have shown one event and the hub another one. Each is judged by itself: one that is more than ten seconds older than the 5 is of
    /// another history, and doesn't hide the other source's (decision 0193, point 5).
    /// </summary>
    [Theory]
    // The files' 9 has the greater number, and is too old.
    [InlineData("9@4900", 8, 14_999, true)]
    // The hub's 9 is.
    [InlineData("8@14999", 9, 4_900, true)]
    // Both are.
    [InlineData("9@4900", 8, 4_800, false)]
    public async Task ReadAsync_AtATimeAndOneSourceHasAnEventThatIsTooOld_StillHasToComeToTheOther(
        string inFiles,
        long inHub,
        long time,
        bool isMissed
    )
    {
        HubStandIn hub = HubWith(Held(inHub, later: time - (inHub * 1_000)), Held(10, later: 6_000));
        Stage stage = new(
            [inFiles, "5@15100 10@16000"],
            hub,
            Saying(Names(4, 10, later: 6_000), Names(4, 10, later: 6_000)),
            new BeginsEarlier(hub)
        );

        await stage.PlayAsync(AtTime(15), async reader =>
        {
            if (!isMissed)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 5, 10);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            (reader.Gap.Reason, reader.Gap.LastKnown?.SequenceNumber, reader.Gap.NextFound?.SequenceNumber).ShouldBe(
                (GapReason.KnownEventMissing, 5, 10)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Files, 10);
        });
    }

    /// <summary>At the jump from 4 to 6, the hub has named another 7 than the one of the next delivery. That one comes without a jump, so nobody asks.</summary>
    [Fact]
    public async Task ReadAsync_AnAnswerAtAJumpNamesAnotherEventThanTheNextDeliveryHas_SaysSo()
    {
        HubStandIn hub = HubWith(Held(4));
        ScriptedQuestion question = Saying(Names(4, 4), Names(4, 7, later: 1));
        Stage stage = new([], hub, question);

        await stage.PlayAsync(new Start.AtNumber(4), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
            hub.Partition().Arrive(Held(6));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            hub.Partition().Arrive(Held(7));
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 7);
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// A start at 5. The files begin with 8, and the hub names 7 before it gives anything. Then it begins with 5, so the read does too, and the 7 lies in it. The hub never gives that one, and still names 1 as its oldest
    /// event. So only the name says that the place is lost between 6 and 8.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesAnEventInFrontOfTheFilesFirstOneAndBeginsLower_IsNotPassedInSilence()
    {
        ScriptedQuestion question = Saying(Names(1, 7), Names(1, 9), Names(1, 9));
        Stage stage = new(["8 9"], HubWith(Held(5), Held(6), Held(8), Held(9)), question);

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (
                    question.Answered == 1
                    && stage.Clock.WaitsFor(TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || waiting.IsCompleted
            );
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events.Count).ShouldBe((ReadOrigin.Live, 2));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(6), Position(8));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8, 9);
        });
    }

    /// <summary>
    /// The same with a start at a time, and with a name that comes in between. The hub has named an event of the stream before it gave the first one, and never gives it. Each other name from that time lies in front of the
    /// stream's first event, or is that event. It takes no place from the one that the stream goes past.
    /// </summary>
    [Theory]
    [InlineData(false, "8 9", new long[] { 7, 9 }, new long[] { 5, 6, 8, 9 }, 6, 8, false)]
    [InlineData(false, "8 9", new long[] { 7, 9 }, new long[] { 5, 6, 8, 9 }, 6, 8, true)]
    [InlineData(true, "8 9", new long[] { 7, 9 }, new long[] { 5, 6, 8, 9 }, 6, 8, false)]
    [InlineData(true, "8 9", new long[] { 7, 9 }, new long[] { 5, 6, 8, 9 }, 6, 8, true)]
    [InlineData(false, "20", new long[] { 8, 6, 20 }, new long[] { 6, 9, 20 }, 6, 9, false)]
    [InlineData(false, "20", new long[] { 8, 6, 20 }, new long[] { 6, 9, 20 }, 6, 9, true)]
    [InlineData(true, "20", new long[] { 8, 6, 20 }, new long[] { 6, 9, 20 }, 6, 9, false)]
    [InlineData(true, "20", new long[] { 8, 6, 20 }, new long[] { 6, 9, 20 }, 6, 9, true)]
    public async Task ReadAsync_TheHubNamesSeveralEventsBeforeTheFirstOneComes_TellsOfTheOneThatNeverComes(
        bool isAtTime,
        string file,
        long[] named,
        long[] held,
        long last,
        long next,
        bool showsTheLoss
    )
    {
        List<RangeReply> replies = [.. named.Select(static one => Names(1, one))];
        if (isAtTime)
        {
            // The place of the start is 1, so the hub is asked about the time in front of the first event.
            replies.Add(Names(1, named[^1]));
        }
        replies.Add(Names(showsTheLoss ? next : 1, named[^1]));
        ScriptedQuestion question = Saying([.. replies]);
        Stage stage = new([file], HubWith([.. held.Select(static one => Held(one))]), question);

        await stage.PlayAsync(isAtTime ? AtTime(held[0]) : new Start.AtNumber(held[0]), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            for (int answer = 1; answer < named.Length; answer++)
            {
                await SignInStage.UntilAsync(() =>
                    (
                        question.Answered == answer
                        && stage.Clock.WaitsFor(
                            TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between
                        )
                    ) || waiting.IsCompleted
                );
                stage.Clock.Advance(RepeatedQuestion.Between);
            }
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events[0].SequenceNumber, reader.Events[^1].SequenceNumber).ShouldBe(
                (ReadOrigin.Live, held[0], last)
            );

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(last), Position(next));
        });
    }

    /// <summary>A start at 6. Before the hub gives anything, it has named a 7. Then it gives 6, and another 7 right behind it. That is no jump, so nobody asks, and the read has to know of the first 7 by then.</summary>
    [Fact]
    public async Task ReadAsync_AnotherEventComesUnderANumberNamedBeforeTheFirstOne_TellsOfTheNamedOne()
    {
        ScriptedQuestion question = Saying(Names(4, 7, later: 1), Names(4, 20));
        Stage stage = new(["20"], HubWith(Held(6), Held(7)), question);

        await stage.PlayAsync(new Start.AtNumber(6), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (
                    question.Answered == 1
                    && stage.Clock.WaitsFor(TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || waiting.IsCompleted
            );
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Select(static one => one.SequenceNumber).ShouldBe([6]);
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 7);
        });
    }

    /// <summary>
    /// A start at 5. The hub names sixteen events from there on, 5 and 7 among them, and then its first event is 6. Before that comes out, the hub is asked once more, and names 70. That is the seventeenth, so the lowest but
    /// one is forgotten, which is 7. And by the hub's oldest number, nothing has gone between 6 and 8.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheAnswerAboutTheFirstEventNamesOneTooMany_TheLowestButOneIsForgotten()
    {
        long[] named = [5, 7, .. Enumerable.Range(20, 13), 60];
        named.Length.ShouldBe(NamedInbox.MostAtStart);
        ScriptedQuestion question = Saying([.. named.Select(static one => Names(4, one)), Names(4, 70), Names(4, 70)]);
        Stage stage = new(["60"], HubWith(Held(6), Held(8)), question) { AnswerTime = TimeSpan.FromMinutes(1) };

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            for (int answer = 1; answer < named.Length; answer++)
            {
                await SignInStage.UntilAsync(() =>
                    (
                        question.Answered == answer
                        && stage.Clock.WaitsFor(
                            TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between
                        )
                    ) || waiting.IsCompleted
                );
                stage.Clock.Advance(RepeatedQuestion.Between);
            }
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(next: 6));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
        question.Asked.ShouldBe(named.Length + 2);
    }

    /// <summary>
    /// A read of the hub alone from 5 on. Its first event is 6, so the hub is asked what was in front of that. This answer is the only one that names 9, and the hub never gives it. So it counts behind 6.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheAnswerAboutTheFirstEventNamesALaterOne_TellsOfIt()
    {
        ScriptedQuestion question = Saying(Names(4, 6), Names(4, 9), Names(4, 10));
        Stage stage = new([], HubWith(Held(6), Held(10)), question);

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(6), Position(10));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>
    /// A start at second 5. Of the events from before it, the one with the greatest number belongs to the read if it lies behind the first event: the stream has to come to it. It holds also if the files alone say where the
    /// read begins.
    /// </summary>
    [Theory]
    // Right in front of 5 is 4, so nobody asks the hub.
    [InlineData(5, new[] { "6@4900", "4@4800 5 7" }, 5, 7, true)]
    [InlineData(5, new[] { "6@4900", "4@4800 5", "6@4900 7" }, 5, 6, false)]
    // The greatest number counts, whichever came first.
    [InlineData(5, new[] { "9@4900", "6@4950", "4@4800 5 7 8 10" }, 8, 10, true)]
    // Two have the greatest number. The first one counts, and that is the one that comes again.
    [InlineData(5, new[] { "9@4900", "9@4950", "6@4960 7 8 9@4900" }, 8, 9, false)]
    [InlineData(5, new[] { "9@4950", "9@4900", "6@4960 7 8 9@4900" }, 8, 9, true)]
    // It is more than ten seconds older than the first event, so it is of another history. The 17 doesn't take its place.
    [InlineData(15, new[] { "19@4900", "17@14900", "14@14800 15 18" }, 15, 18, false)]
    [InlineData(15, new[] { "19@4900", "17@14900", "14@14800 15 18 20" }, 18, 20, false)]
    [InlineData(15, new[] { "19@5000", "17@14900", "14@14800 15 18 20" }, 18, 20, true)]
    public async Task ReadAsync_AtATimeAndTheFilesHaveAnEarlierEventWithAGreaterNumber_HasToComeToIt(
        double time,
        string[] files,
        long last,
        long next,
        bool isMissed
    )
    {
        HubStandIn hub = new();
        Stage stage = new(files, hub);

        await stage.PlayAsync(AtTime(time), async reader =>
        {
            List<long> given = [];
            EventPosition? told = null;
            while (!given.Contains(next))
            {
                PartitionItem item = await reader.ReadAsync();
                if (item is PartitionItem.Events)
                {
                    given.AddRange(reader.Events.Select(static one => one.SequenceNumber));
                    continue;
                }
                item.ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                if (reader.Gap.Reason is GapReason.KnownEventMissing)
                {
                    given[^1].ShouldBe(last);
                    (reader.Gap.LastKnown?.SequenceNumber, told).ShouldBe((last, null));
                    told = reader.Gap.NextFound;
                }
            }
            (told?.SequenceNumber).ShouldBe(isMissed ? next : null);
        });

        hub.Openings.ShouldBeEmpty();
    }

    /// <summary>
    /// The hub has shown an event from before the time behind the files' first one, by an answer or by giving it. That says nothing of what is missing in front of it: the hub had 5 when the read began, and has removed it by now.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtATimeAndTheHubNamesAGreaterNumberFromBefore_StillSaysWhatIsMissingInFront()
    {
        HubStandIn hub = HubWith(Held(5), Held(6), Held(7), Held(8));
        hub.Partition().AgeOut(6);
        ScriptedQuestion question = Saying(Names(5, 9, later: -4_500), Names(7, 9, later: -4_500));
        Stage stage = new(["7 8"], hub, question);

        await stage.PlayAsync(AtTime(5), async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(7), Requested: 5)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });
    }

    /// <summary>At a checkpoint, the hub has its event, and the files' next one has an offset that can't be used. By its number and its time, it is the hub's next event, or another one.</summary>
    [Theory]
    [InlineData("6-o", false)]
    [InlineData("6@6001-o", true)]
    public async Task ReadAsync_TheFilesNextEventHasNoOffset_IsComparedByItsTime(string file, bool isAnother)
    {
        Stage stage = new([file], HubWith(Held(5), Held(6), Held(7)));

        await stage.PlayAsync(JoinedCheckpointTests.Resume(5), async reader =>
        {
            if (isAnother)
            {
                await ShouldTellAsync(reader, ReadOrigin.Live, last: 5, 6, 7);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6, 7);
        });
    }

    /// <summary>
    /// The read has just come from the files, which end with 2, and loses its place before the hub has given anything. It goes back only if a file has come with something new. Otherwise it could go round between the
    /// two (decision 0191, point 7).
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("3 4 5", true)]
    // An event that can't be used doesn't bring it back.
    [InlineData("3-t", false)]
    // Nor does one behind a gap of the files.
    [InlineData("4-t", false)]
    [InlineData("4-o", false)]
    public async Task ReadAsync_ThePlaceIsLostRightBehindASwitch_GoesBackOnlyToSomethingNew(
        string? comes,
        bool goesBack
    )
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            if (comes is not null)
            {
                stage.Comes(comes);
            }
            stage.Loses(gone: 5, Held(3), Held(4), Held(5), Held(6));

            if (goesBack)
            {
                await BackToFilesTests.ShouldGoBackAsync(reader, 2);
                await ShouldGiveAsync(reader, ReadOrigin.Files, 3, 4, 5);
                return;
            }
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(2), Position(6));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>The same, and the files' event that can't be used lies behind the hub's next one. The read stays live, and has to come to it.</summary>
    [Theory]
    [InlineData("7-t")]
    [InlineData("7-o")]
    public async Task ReadAsync_ThePlaceIsLostRightBehindASwitchAndTheFilesHaveABadLaterEvent_RemembersIt(string comes)
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            stage.Comes(comes);
            stage.Loses(gone: 5, Held(3), Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, Position(2), Position(6));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            stage.Hub.Partition().Arrive(Held(8));
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    /// <summary>The same, and in front of the event that can't be used, the new file has a good one. That is something new, so the read goes back for it.</summary>
    [Fact]
    public async Task ReadAsync_ThePlaceIsLostRightBehindASwitchAndTheBadEventLiesBehindAGoodOne_GoesBackForThat()
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            stage.Comes("4 5-t");
            stage.Loses(gone: 5, Held(3), Held(4), Held(5), Held(6));

            await BackToFilesTests.ShouldGoBackAsync(reader, 2);
            await ShouldSayAsync(reader, GapReason.FilesContinuityUnproven, Position(2), Position(4));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
        });
    }

    /// <summary>The hub refuses the place right behind a switch. The read can't stay there, so it goes back also if the files end with the last event, and waits for the next one.</summary>
    [Fact]
    public async Task ReadAsync_ThePlaceIsRefusedRightBehindASwitch_GoesBackToTheFilesAllTheSame()
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            // It has only had a number below 2, by its own account.
            stage.Then = HubWith(Held(1));
            stage.Hub.Current.Break();

            await BackToFilesTests.ShouldGoBackAsync(reader, 2);
        });
    }

    /// <summary>The hub has given one event since the switch, and that can't be read. The program has heard of it, so a lost place behind it is one like any other: the files hold the last event.</summary>
    [Fact]
    public async Task ReadAsync_ThePlaceIsLostBehindAnUnreadableEvent_GoesBackToTheFiles()
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2), Unreadable(3)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.Reason.ShouldBe(GapReason.EventUnreadable);
            stage.Loses(gone: 4, Held(4), Held(5));

            await BackToFilesTests.ShouldGoBackAsync(reader, 2);
        });
    }

    /// <summary>
    /// At the start, the hub has said that it holds 7 to 9. Then it has another event 5 than the files. Nothing that it has said until then counts once it agrees again: neither the oldest number nor the events that it
    /// has named. So the jump from 6 to 8 is a hole.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasDisagreedSinceItsAnswer_TheAnswerCountsForNothing()
    {
        SilenceTests.HeldQuestion question = new(Names(6, 8));
        question.Reply(Names(7, 9));
        BackToFilesTests.Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(5, later: 5)),
            Start = new Start.AtNumber(2),
        };
        stage.Files.Clear();
        stage.Comes("1 3 4 5");
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 3, 4, 5);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.Reason.ShouldBe(GapReason.PositionMismatch);
            HubStandIn then = HubWith(Held(6));
            stage.Then = then;
            stage.Comes("6");
            foreach (PartitionItem expected in new[] { PartitionItem.Events, PartitionItem.ModeChange })
            {
                Task<PartitionItem> asked = reader.ReadAsync().AsTask();
                await stage.WaitForAsync(asked);
                (await asked).ShouldBe(expected, $"{reader.Failure}");
            }
            then.Partition().Arrive(Held(8));

            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    /// <summary>The same, and the new file lacks what the hub has removed too. The files say so by their own rules, and the hub's item for it doesn't come as well.</summary>
    [Fact]
    public async Task ReadAsync_ThePlaceIsLostRightBehindASwitchAndTheNewFileLacksTheEventsToo_SaysSoOnce()
    {
        BackToFilesTests.Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            stage.Comes("6 7");
            stage.Loses(gone: 5, Held(3), Held(4), Held(5), Held(6), Held(7), Held(8));

            await BackToFilesTests.ShouldGoBackAsync(reader, 2);
            await ShouldSayAsync(reader, GapReason.FilesContinuityUnproven, Position(2), Position(6));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
            await ShouldSwitchAsync(reader, 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }
}
