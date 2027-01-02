using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedCheckpointTests;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;
using static Spruit.EventHubs.Tests.Reading.UnusableFirstEventTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of files and hub asks the hub for an event that the program has had. The hub's first event shows that the connection works, and the program's strategy throws as it hears of that. This ends the read.
/// What the two sources have shown by then is said first (decision 0200).
/// </summary>
public sealed class StrategyAtTheFirstEventTests
{
    private static EventPosition Position(long number, long later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number).AddMilliseconds(later));

    /// <summary>Reads on, until the read has ended.</summary>
    /// <param name="files">The files.</param>
    /// <param name="start">Where the read starts.</param>
    /// <param name="hub">What the hub holds.</param>
    /// <param name="before">What comes before the strategy begins to throw.</param>
    /// <param name="gap">The gap item in front of the failure. Null if there is none.</param>
    private static async Task ShouldEndAsync(string[] files, Start start, HubStandIn hub, long[] before, Gap? gap)
    {
        NotedStrategy strategy = new() { ThrowsIn = before.Length > 0 ? null : "Ended" };
        PartitionRead how = new() { Start = start, HubStrategy = strategy };

        await StoredPartition.JoinAsync(EntriesOf(files), how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            if (before.Length > 0)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, before);
                strategy.ThrowsIn = "Ended";
            }
            if (gap is { } item)
            {
                await ShouldGiveGapAsync(reader, item);
                // The program can take its time before it asks for the failure.
                hub.OpenReceivers.ShouldBe(0);
            }
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
            hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>Neither source has the checkpoint's event, and the hub's next one comes before the files' one, or the files have none. So the events in front of it are missing, whatever fails then.</summary>
    [Theory]
    [InlineData(21, "22")]
    [InlineData(22, "3 4")]
    [InlineData(22)]
    public async Task ReadAsync_TheHubBeginsLater_SaysWhatIsMissingFirst(long next, params string[] files) =>
        await ShouldEndAsync(
            files,
            Resume(20),
            HubWith(Held(next)),
            before: [],
            new Gap(GapReason.LivePositionMissing, Position(20), Position(next))
        );

    /// <summary>The files' next event comes first, or is the hub's one. So the read would go on in the files, behind the item for what is missing in front of it. That item needs no other question, so it comes.</summary>
    [Theory]
    [InlineData(22, "21", 21)]
    [InlineData(22, "22", 22)]
    public async Task ReadAsync_TheFilesNextEventComesFirst_SaysWhatIsMissingFirst(
        long inHub,
        string file,
        long next
    ) =>
        await ShouldEndAsync(
            [file],
            Resume(20),
            HubWith(Held(inHub)),
            before: [],
            new Gap(GapReason.FilesPositionMissing, Position(20), Position(next))
        );

    /// <summary>A file can't be read, and it could hold the checkpoint's event. So nobody knows whether anything is missing, and the strategy's failure comes alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AFileCannotBeRead_EndsWithTheStrategysFailureAlone(bool hasNoTime) =>
        await ShouldEndAsync(
            ["3", "!Damaged"],
            Resume(20),
            HubWith(hasNoTime ? Lacking(Lack.Time, 22) : Held(22)),
            before: [],
            gap: null
        );

    /// <summary>The same if the files go on behind that one, also if their next event and the hub's one differ, or if theirs is too old. That could be settled only if that file could be read.</summary>
    [Theory]
    [InlineData("24", 22, 0)]
    [InlineData("22", 22, 500)]
    [InlineData("22@9999", 23, 0)]
    public async Task ReadAsync_AFileInFrontOfTheNextEventCannotBeRead_EndsWithTheStrategysFailureAlone(
        string next,
        long inHub,
        long later
    ) => await ShouldEndAsync(["3", "!Damaged", next], Resume(20), HubWith(Held(inHub, later)), before: [], gap: null);

    /// <summary>The hub has the checkpoint's event, and so nothing is missing. The one behind it stays out, and comes after a restart.</summary>
    [Fact]
    public async Task ReadAsync_TheHubHasTheCheckpointsEvent_EndsWithTheStrategysFailureAlone() =>
        await ShouldEndAsync(["22"], Resume(20), HubWith(Held(20), Held(21)), before: [], gap: null);

    /// <summary>The events in hand can't be of one history. The item says so, and the strategy's failure comes in place of the error for that.</summary>
    [Theory]
    // Two events under the checkpoint's number.
    [InlineData("22", 20, 500)]
    // Two events under one number behind it.
    [InlineData("22", 22, 500)]
    // The hub's event has the lower number, and is more than ten seconds later.
    [InlineData("22", 21, 11_001)]
    // The files' next event is more than ten seconds older than the checkpoint's.
    [InlineData("21@9999", 22, 0)]
    public async Task ReadAsync_TheTwoShowAnotherHistory_SaysSoFirst(string file, long inHub, long later) =>
        await ShouldEndAsync(
            [file],
            Resume(20),
            HubWith(Held(inHub, later)),
            before: [],
            new Gap(GapReason.PositionMismatch, Position(20), NextFound: null)
        );

    /// <summary>The same with a time that differs by no more than a clock can go back.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsLowerEventIsTenSecondsLater_SaysWhatIsMissing() =>
        await ShouldEndAsync(
            ["22"],
            Resume(20),
            HubWith(Held(21, later: 11_000)),
            before: [],
            new Gap(GapReason.LivePositionMissing, Position(20), Position(21, later: 11_000))
        );

    /// <summary>The hub's next event can't be used, but it has a number. The files would go on with theirs, and then nobody would hear of the strategy.</summary>
    [Theory]
    // The files go on, with this event.
    [InlineData("21", 22, 21L)]
    [InlineData("22", 22, 22L)]
    // The hub does.
    [InlineData("22", 21, null)]
    // The files' next event is too old to count as a later one, and no sign, as long as the hub's one can't be used.
    [InlineData("21@9999", 22, null)]
    public async Task ReadAsync_TheHubsEventHasNoTime_EndsAllTheSame(string file, long inHub, long? inFiles) =>
        await ShouldEndAsync(
            [file],
            Resume(20),
            HubWith(Lacking(Lack.Time, inHub)),
            before: [],
            inFiles is { } next
                ? new Gap(GapReason.FilesPositionMissing, Position(20), Position(next))
                : new Gap(GapReason.LivePositionMissing, Position(20), NextFound: null)
        );

    /// <summary>The hub's next event has the number of the files' one, another time, and no offset that can be used. At a checkpoint, such an event isn't compared, so the read would go on in the files.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsEventHasNoOffset_SaysWhatIsMissingFirst() =>
        await ShouldEndAsync(
            ["22"],
            Resume(20),
            HubWith(Lacking(Lack.Offset, 22, later: 500)),
            before: [],
            new Gap(GapReason.FilesPositionMissing, Position(20), Position(22))
        );

    /// <summary>At the end of the files, the hub is asked for their last event. The read could stay in the files, but not behind such a failure.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(Lack.Time)]
    public async Task ReadAsync_AtTheEndOfTheFilesTheHubBeginsLater_EndsWithTheStrategysFailure(Lack? lack) =>
        await ShouldEndAsync(
            ["6 7"],
            new Start.Earliest(),
            HubWith(lack is { } which ? Lacking(which, 9) : Held(9)),
            before: [6, 7],
            gap: null
        );

    /// <summary>
    /// The hub refuses the place of the checkpoint, or that of the files' last event, and the strategy throws as it hears of that. Such a refusal can mean another history, and a later read can begin in the files and
    /// never ask there. So the program hears of it (decision 0200, point 2).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheHubRefusesThePlace_EndsWithTheRefusal(bool isAtACheckpoint)
    {
        NotedStrategy strategy = new() { ThrowsIn = isAtACheckpoint ? "Ended" : null };
        PartitionRead how = new()
        {
            Start = isAtACheckpoint ? Resume(20) : new Start.Earliest(),
            HubStrategy = strategy,
        };
        HubStandIn hub = HubWith(isAtACheckpoint ? Held(19) : Held(6));

        await StoredPartition.JoinAsync(EntriesOf("6 7"), how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            if (!isAtACheckpoint)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
                strategy.ThrowsIn = "Ended";
            }
            LiveFailure failure = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
            (failure.Ending?.Kind, failure.Tries).ShouldBe((HubEndingKind.PlaceRefused, null));
        });
    }

    /// <summary>
    /// Neither has the checkpoint's event, and the hub says nothing for the answer time. So the read waits there. Then event 22 comes, and the strategy throws as it hears of that. No event has come out, so there is no
    /// place for which the files would be looked at, and the item is due (decision 0200, points 5 and 6).
    /// </summary>
    [Fact]
    public async Task ReadAsync_ALaterEventComesOnceTheReadWaitsAtTheHub_SaysWhatIsMissingFirst()
    {
        NotedStrategy strategy = new();
        SetClock clock = new();
        HubStandIn hub = HubWith(Held(20));
        hub.Partition().AgeOut(20);
        PartitionRead how = new() { Start = Resume(20), HubStrategy = strategy };

        await StoredPartition.JoinAsync(EntriesOf("3 4"), how, hub, most: 100, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (clock.WaitsFor(StoredPartition.AnswerTime) && WaitsAtTheHub()) || waiting.IsCompleted
            );
            int made = clock.Made;
            clock.Advance(StoredPartition.AnswerTime);
            await SignInStage.UntilAsync(() => (clock.Made > made && WaitsAtTheHub()) || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            strategy.ThrowsIn = "Ended";
            hub.Partition().Arrive(Held(22));

            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(20), Position(22)));
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });

        bool WaitsAtTheHub() => hub.OpenCalls == 1 && clock.WaitsFor(LastingReceiver.RepairedAfter);
    }

    /// <summary>
    /// A start at number 5 or at its time. The files begin with 7, and the strategy throws at the hub's first event. If the two can't be of one history, the item says so first, as at a checkpoint. Otherwise events can be
    /// missing in front of 7, but only another answer of the hub could tell, and nobody asks any more.
    /// </summary>
    [Theory]
    [InlineData(7, 500, true, false)]
    [InlineData(7, 500, true, true)]
    [InlineData(6, 11_001, true, false)]
    [InlineData(6, 11_001, true, true)]
    [InlineData(6, 11_000, false, false)]
    [InlineData(7, 0, false, false)]
    [InlineData(8, 0, false, false)]
    [InlineData(8, 0, false, true)]
    public async Task ReadAsync_AtAStartWithAQuestion_SaysFirstIfTheTwoHaveTwoHistories(
        long inHub,
        long later,
        bool isAnother,
        bool isAtATime
    )
    {
        ScriptedQuestion question = Answers((4, 9), (4, 9));
        await ShouldEndAsync(
            question,
            HubWith(Held(4), Held(inHub, later)),
            isAtATime ? new Start.AtTime(Position(5).EnqueuedTime) : new Start.AtNumber(5),
            isAnother ? new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null) : null
        );
        question.Asked.ShouldBe(1);
    }

    /// <summary>
    /// The hub holds nothing in front of 7 any more, by its own answer, and the files begin with 7 too. So that 5 and 6 are missing is known before the hub's first event, and comes first. If that one is of another
    /// history, the item for it follows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AtAStartWhoseLossIsKnown_SaysSoFirst(bool isAnother)
    {
        NotedStrategy strategy = new() { ThrowsIn = "Ended" };
        PartitionRead how = new()
        {
            Start = new Start.AtNumber(5),
            HubStrategy = strategy,
            HubQuestion = Answers((7, 9)),
        };
        HubStandIn hub = HubWith(Held(7, isAnother ? 500 : 0));

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            await ShouldGiveGapAsync(reader, Missing(next: isAnother ? null : 7));
            if (isAnother)
            {
                await ShouldGiveGapAsync(reader, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
            }
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
    }

    /// <summary>The same answer, but then the hub gives 6, more than ten seconds after the files' 7. So it has another history, and the answer says nothing of this one. No other item comes (decision 0162, point 2).</summary>
    [Fact]
    public async Task ReadAsync_TheAnswerNamesALossAndTheHubsLowerEventIsOfAnotherHistory_SaysOnlyThat() =>
        await ShouldEndAsync(
            Answers((7, 9)),
            HubWith(Held(6, later: 11_001)),
            new Start.AtNumber(5),
            new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
        );

    /// <summary>The hub holds nothing in front of 7 by its own answer, and its first event is 8, in which something can't be used. Its number shows that the files' event comes first, so what is missing in front of that is known.</summary>
    [Theory]
    [InlineData(Lack.Offset)]
    [InlineData(Lack.Time)]
    public async Task ReadAsync_AtAStartWhoseLossIsKnownAndTheHubsEventCannotBeUsed_SaysSoFirst(Lack lack) =>
        await ShouldEndAsync(Answers((7, 9)), HubWith(Lacking(lack, 8)), new Start.AtNumber(5), Missing(next: 7));

    /// <summary>
    /// The files begin with 7, and something can't be used in the hub's first event, 8. An item for what is missing in front of 7 comes only if that is known. At a start at a time, nobody can say on which side of it an event
    /// without a time lies, so then there is no item (ITEM-19). The strategy's failure takes the place of what would come behind the item, or of the event's own error.
    /// </summary>
    [Theory]
    // By the hub's first answer, it has nothing in front of 7.
    [InlineData("number", 7, Lack.Offset, "StartUnavailable", "7 8 9")]
    [InlineData("number", 7, Lack.Time, "StartUnavailable", "7 8 9")]
    // It has something there, so it is asked once more behind its first event, but not after a failure.
    [InlineData("number", 4, Lack.Offset, "StartUnavailable", "7 8 9", false)]
    [InlineData("number", 4, Lack.Time, "StartUnavailable", "7 8 9", false)]
    [InlineData("time", 4, Lack.Offset, "StartUnavailable", "7 8 9", false)]
    [InlineData("time", 4, Lack.Time, null, "EnqueuedTimeUnusable")]
    // Neither has the checkpoint's event, and that is known without a question.
    [InlineData("checkpoint", 4, Lack.Offset, "FilesPositionMissing", "7 8 9")]
    [InlineData("checkpoint", 4, Lack.Time, "FilesPositionMissing", "7 8 9")]
    public async Task ReadAsync_TheHubsFirstEventCannotBeUsed_SaysOnlyWhatIsKnownToBeMissing(
        string start,
        long oldest,
        Lack lack,
        string? item,
        string then,
        bool isKnownAtOnce = true
    )
    {
        foreach (bool throws in (bool[])[false, true])
        {
            PartitionRead how = new()
            {
                Start = start switch
                {
                    "number" => new Start.AtNumber(5),
                    "time" => new Start.AtTime(Position(5).EnqueuedTime),
                    _ => Resume(4),
                },
                HubStrategy = new NotedStrategy { ThrowsIn = throws ? "Ended" : null },
                HubQuestion = Answers((oldest, 9), (8, 9)),
            };
            List<string> came = [];

            await StoredPartition.JoinAsync(
                EntriesOf("7 8 9"),
                how,
                HubWith(Lacking(lack, 8)),
                most: 100,
                new SetClock(),
                async (found, _) =>
                {
                    PartitionReader reader = found.ShouldNotBeNull();
                    for (
                        bool isOver = false;
                        !isOver;
                        isOver = came[^1] is not "StartUnavailable" and not "FilesPositionMissing"
                    )
                    {
                        came.Add(
                            await reader.ReadAsync() switch
                            {
                                PartitionItem.Gap => $"{reader.Gap.Reason}",
                                PartitionItem.Events => string.Join(
                                    ' ',
                                    reader.Events.Select(one => one.SequenceNumber)
                                ),
                                _ when reader.Failure?.Hub?.Tries is { Exception: not null } => "the strategy",
                                _ => $"{reader.Failure?.Hub?.Error?.Fault}",
                            }
                        );
                    }
                }
            );

            string[] wanted = item is null || (throws && !isKnownAtOnce) ? [] : [item];
            came.ShouldBe([.. wanted, throws ? "the strategy" : then], $"{start} {lack} {throws}");
        }
    }

    /// <summary>
    /// The hub's first answer has named 6 as its newest event, and the second one comes as far as the files, which begin with 7. Then the hub begins with 8. So 6 is missing, and nobody has to ask for that. It is said in front
    /// of the strategy's failure (decision 0200, point 5).
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadAsync_AnEarlierAnswerHasNamedAMissingEvent_SaysSoFirst(bool isAtATime, bool lacksOffset) =>
        await ShouldSayAndEndAsync(
            isAtATime ? new Start.AtTime(Position(5).EnqueuedTime) : new Start.AtNumber(5),
            named: 6,
            lacksOffset ? Lacking(Lack.Offset, 8) : Held(8),
            next: 7
        );

    /// <param name="start">Where the read starts.</param>
    /// <param name="named">The newest event by the hub's first answer. By the second one, that is 9.</param>
    /// <param name="inHub">The hub's first event.</param>
    /// <param name="next">The one that the item for what is missing names.</param>
    private static async Task ShouldSayAndEndAsync(Start start, long named, HeldEvent inHub, long next)
    {
        NotedStrategy strategy = new() { ThrowsIn = "Ended" };
        ScriptedQuestion question = Answers((4, named), (4, 9));
        SetClock clock = new();
        PartitionRead how = new()
        {
            Start = start,
            HubStrategy = strategy,
            HubQuestion = question,
        };

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, HubWith(inHub), most: 100, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (question.Answered == 1 && clock.Waiting > 1) || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            clock.Advance(RepeatedQuestion.Between);

            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            (reader.Gap.Reason, reader.Gap.NextFound).ShouldBe((GapReason.StartUnavailable, Position(next)));
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
        question.Asked.ShouldBe(2);
    }

    /// <summary>The same, but the hub has named 5 and begins with 6, in front of the files. So the read would go on in the hub, and the item names 6 as the next event.</summary>
    [Fact]
    public async Task ReadAsync_AnEarlierAnswerHasNamedAMissingEventInFrontOfTheHubsNext_NamesThatOne() =>
        await ShouldSayAndEndAsync(new Start.AtNumber(5), named: 5, Held(6), next: 6);

    /// <summary>What comes of the second question to the hub, which is asked once its first event is there.</summary>
    public enum SecondQuestion
    {
        /// <summary>The strategy throws at the event itself, so nobody asks.</summary>
        IsNotAsked,
        TheStrategyThrows,
        NoMemory,
        Refused,
        NoAnswerInTime,
        IsAnswered,
    }

    private static readonly Gap s_mismatch = new(GapReason.PositionMismatch, LastKnown: null, NextFound: null);

    /// <summary>
    /// A start at number 5, or at its time, and the files begin with 7. The hub's first answer has named an event, the next one comes as far as the files, and the hub's first event is this one. Then the hub is asked what it has removed.
    /// An item for the start names 5 as asked for, or at a time the hub's oldest number, 4, since no event from before that time is known (decision 0165, point 1).
    /// </summary>
    private static async Task ShouldEndAtTheSecondQuestionAsync(
        bool isAtATime,
        long named,
        HeldEvent inHub,
        SecondQuestion second,
        params Gap[] gaps
    )
    {
        RangeReply? reply = second switch
        {
            SecondQuestion.TheStrategyThrows => SilenceTests.EndsTheRead("the strategy throws"),
            SecondQuestion.NoMemory => SilenceTests.EndsTheRead("no memory"),
            SecondQuestion.Refused => new RangeReply(QuestionWay.Https, QuestionFailure.NoToken),
            _ => null,
        };
        ScriptedQuestion question =
            second is SecondQuestion.IsAnswered ? Answers((4, named), (4, 9), (4, 9)) : Answers((4, named), (4, 9));
        if (reply is not null)
        {
            question.Answer(reply);
        }
        NotedStrategy strategy = new() { ThrowsIn = second is SecondQuestion.IsNotAsked ? "Ended" : null };
        SetClock clock = new();
        PartitionRead how = new()
        {
            Start = isAtATime ? new Start.AtTime(Position(5).EnqueuedTime) : new Start.AtNumber(5),
            HubQuestion = question,
            HubStrategy = strategy,
        };

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, HubWith(inHub), most: 100, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (question.Answered == 1 && clock.Waiting > 1) || waiting.IsCompleted);
            clock.Advance(RepeatedQuestion.Between);
            if (second is SecondQuestion.NoAnswerInTime)
            {
                await SignInStage.UntilAsync(() => question.Asked == 3 || waiting.IsCompleted);
                clock.Advance(StoredPartition.AnswerTime);
            }
            PartitionItem item = await SignInStage.SoonAsync(waiting);
            foreach (Gap gap in gaps)
            {
                item.ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(
                    gap with
                    {
                        Requested =
                            gap.Reason is not GapReason.StartUnavailable ? null
                            : isAtATime ? 4
                            : 5,
                    }
                );
                item = await reader.ReadAsync();
            }
            item.ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(reader);
            // The error for two histories stands, unless the strategy has thrown or memory has run out.
            bool isOfTwoHistories =
                gaps.Contains(s_mismatch)
                && second is SecondQuestion.Refused or SecondQuestion.NoAnswerInTime or SecondQuestion.IsAnswered;
            (failure.Beginnings is not null, failure.Hub is null).ShouldBe((isOfTwoHistories, isOfTwoHistories));
            if (second is SecondQuestion.IsNotAsked)
            {
                failure.Hub.ShouldNotBeNull().Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(strategy.Mistake);
            }
            else if (!isOfTwoHistories)
            {
                LiveFailure ofHub = failure.Hub.ShouldNotBeNull();
                Exception? thrown = ofHub.Tries?.Exception;
                thrown.ShouldBeSameAs(reply?.Token?.Exception);
                ofHub.ShouldBe(
                    reply is null ? LiveFailure.Of(QuestionFailure.GivenUp, token: null) : LiveFailure.Of(reply)
                );
            }
        });
        question.Asked.ShouldBe(second is SecondQuestion.IsNotAsked ? 2 : 3);
    }

    /// <summary>The hub has named 6, and begins with 8. So 6 is missing whatever another answer would say, and a restart wouldn't know of it any more (decision 0200, point 5).</summary>
    [Theory]
    [InlineData(false, false, SecondQuestion.TheStrategyThrows)]
    [InlineData(false, true, SecondQuestion.TheStrategyThrows)]
    [InlineData(true, false, SecondQuestion.TheStrategyThrows)]
    [InlineData(true, true, SecondQuestion.TheStrategyThrows)]
    [InlineData(false, false, SecondQuestion.NoMemory)]
    [InlineData(false, true, SecondQuestion.NoMemory)]
    [InlineData(true, false, SecondQuestion.NoMemory)]
    [InlineData(true, true, SecondQuestion.NoMemory)]
    [InlineData(false, false, SecondQuestion.Refused)]
    [InlineData(false, true, SecondQuestion.Refused)]
    [InlineData(true, false, SecondQuestion.Refused)]
    [InlineData(true, true, SecondQuestion.Refused)]
    [InlineData(false, false, SecondQuestion.NoAnswerInTime)]
    [InlineData(false, true, SecondQuestion.NoAnswerInTime)]
    [InlineData(true, false, SecondQuestion.NoAnswerInTime)]
    [InlineData(true, true, SecondQuestion.NoAnswerInTime)]
    public async Task ReadAsync_TheSecondQuestionFailsAndAnEarlierAnswerHasNamedAMissingEvent_SaysSoFirst(
        bool isAtATime,
        bool lacksOffset,
        SecondQuestion fails
    ) =>
        await ShouldEndAtTheSecondQuestionAsync(
            isAtATime,
            named: 6,
            lacksOffset ? Lacking(Lack.Offset, 8) : Held(8),
            fails,
            new Gap(GapReason.StartUnavailable, LastKnown: null, Position(7))
        );

    /// <summary>The program gives up while the hub is asked. That is no such end: it gets its own cancellation, and no item (decision 0200, point 4).</summary>
    [Fact]
    public async Task ReadAsync_TheProgramCancelsAtTheSecondQuestion_IsCancelled()
    {
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        ScriptedQuestion question = Answers((4, 6), (4, 9));
        SetClock clock = new();
        PartitionRead how = new()
        {
            Start = new Start.AtNumber(5),
            HubQuestion = question,
            Stop = program.Token,
        };

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, HubWith(Held(8)), most: 100, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => (question.Answered == 1 && clock.Waiting > 1) || waiting.IsCompleted);
            clock.Advance(RepeatedQuestion.Between);
            await SignInStage.UntilAsync(() => question.Asked == 3 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");

            await program.CancelAsync();

            await SignInStage.UntilAsync(() => waiting.IsCompleted);
            waiting.Status.ShouldBe(TaskStatus.Canceled);
            await ShouldThrowAsync<OperationCanceledException>(reader);
        });
    }

    /// <summary>Nothing was named in front of the files' first event, so whether anything is missing stays open.</summary>
    [Theory]
    [InlineData(false, SecondQuestion.TheStrategyThrows)]
    [InlineData(true, SecondQuestion.NoMemory)]
    public async Task ReadAsync_TheSecondQuestionFails_EndsWithThatAlone(bool isAtATime, SecondQuestion fails) =>
        await ShouldEndAtTheSecondQuestionAsync(isAtATime, named: 4, Held(8), fails);

    /// <summary>
    /// Files and hub begin with two events under the number 7. That is said before the failure. If the hub has named 6 before, that one is missing in both, and this is said first of all (decision 0182, point 2).
    /// </summary>
    [Theory]
    [InlineData(false, false, SecondQuestion.IsNotAsked)]
    [InlineData(false, true, SecondQuestion.IsNotAsked)]
    [InlineData(true, false, SecondQuestion.IsNotAsked)]
    [InlineData(true, true, SecondQuestion.IsNotAsked)]
    [InlineData(false, false, SecondQuestion.TheStrategyThrows)]
    [InlineData(false, true, SecondQuestion.TheStrategyThrows)]
    [InlineData(true, false, SecondQuestion.TheStrategyThrows)]
    [InlineData(true, true, SecondQuestion.TheStrategyThrows)]
    [InlineData(false, false, SecondQuestion.NoMemory)]
    [InlineData(false, true, SecondQuestion.NoMemory)]
    [InlineData(true, false, SecondQuestion.NoMemory)]
    [InlineData(true, true, SecondQuestion.NoMemory)]
    [InlineData(false, false, SecondQuestion.Refused)]
    [InlineData(false, true, SecondQuestion.Refused)]
    [InlineData(true, false, SecondQuestion.Refused)]
    [InlineData(true, true, SecondQuestion.Refused)]
    [InlineData(false, false, SecondQuestion.NoAnswerInTime)]
    [InlineData(false, true, SecondQuestion.NoAnswerInTime)]
    [InlineData(true, false, SecondQuestion.NoAnswerInTime)]
    [InlineData(true, true, SecondQuestion.NoAnswerInTime)]
    [InlineData(false, false, SecondQuestion.IsAnswered)]
    [InlineData(false, true, SecondQuestion.IsAnswered)]
    [InlineData(true, false, SecondQuestion.IsAnswered)]
    [InlineData(true, true, SecondQuestion.IsAnswered)]
    public async Task ReadAsync_TheTwoHaveTwoEventsUnderOneNumber_SaysSoBehindAKnownLoss(
        bool isAtATime,
        bool isSixNamed,
        SecondQuestion second
    )
    {
        Gap missing = new(GapReason.StartUnavailable, LastKnown: null, NextFound: null);

        await ShouldEndAtTheSecondQuestionAsync(
            isAtATime,
            named: isSixNamed ? 6 : 4,
            Held(7, later: 500),
            second,
            isSixNamed ? [missing, s_mismatch] : [s_mismatch]
        );
    }

    /// <summary>
    /// The hub has named 5, and begins with 6, more than ten seconds after the files' 7. Such a lower event shows two histories by itself. So nobody asks what is missing in front of it, and no other item comes (decision 0162, point 2).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubsLowerEventIsOfAnotherHistory_SaysOnlyThat(bool isAtATime) =>
        await ShouldEndAtTheSecondQuestionAsync(
            isAtATime,
            named: 5,
            Held(6, later: 11_001),
            SecondQuestion.IsNotAsked,
            s_mismatch
        );

    /// <summary>The hub has the event at whose offset the read is to start behind, and the strategy throws as it hears of that. The checkpoint names the event all the same, so a later read looks for no offset.</summary>
    [Fact]
    public async Task ReadAsync_TheEventOfAnOffsetIsFound_TheCheckpointNamesIt()
    {
        NotedStrategy strategy = new() { ThrowsIn = "Ended" };
        PartitionRead how = new()
        {
            Start = new Start.AfterOffset(FileSketch.OffsetOf("20"), Number: null),
            HubStrategy = strategy,
        };

        await StoredPartition.JoinAsync(
            [],
            how,
            HubWith(Held(20), Held(21)),
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldFailAsync(reader);
                reader.FirstCheckpoint.ShouldBe(Resume(20));
            }
        );
    }

    /// <summary>The hub has the checkpoint's event with another offset. That it isn't proven is known by then, so it comes first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheHubHasTheEventWithAnotherOffset_SaysThatItIsNotProven(bool isDue) =>
        await ShouldEndAsync(
            [],
            Resume(20, isDue),
            HubWith(Held(20, offset: "another"), Held(21)),
            before: [],
            new Gap(GapReason.PositionUnproven, isDue ? null : Position(20), isDue ? Position(20) : null)
        );

    /// <summary>The same number and another time show that also if the hub's offset can't be used (decision 0182).</summary>
    [Fact]
    public async Task ReadAsync_AtAStartWithAQuestionAndWithoutAnOffset_SaysFirstIfTheTwoHaveTwoHistories() =>
        await ShouldEndAsync(
            Answers((4, 9), (4, 9)),
            HubWith(Held(4), Lacking(Lack.Offset, 7, later: 500)),
            new Start.AtNumber(5),
            new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
        );

    private static async Task ShouldEndAsync(ScriptedQuestion question, HubStandIn hub, Start start, Gap? gap)
    {
        NotedStrategy strategy = new() { ThrowsIn = "Ended" };
        PartitionRead how = new()
        {
            Start = start,
            HubStrategy = strategy,
            HubQuestion = question,
        };

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, hub, most: 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            if (gap is { } item)
            {
                await ShouldGiveGapAsync(reader, item);
            }
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
    }
}
