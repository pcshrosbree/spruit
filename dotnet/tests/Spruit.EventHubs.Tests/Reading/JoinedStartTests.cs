using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the shared cases (<see cref="SwitchCaseTests"/>) don't show of a read of files and hub that starts at a number or at the newest event: when the hub is asked and when
/// it is opened, what comes if it changes meanwhile, and how each failure ends the read (decisions 0161 and 0164).
/// </summary>
public sealed class JoinedStartTests
{
    private const long Wanted = 5;

    /// <summary>A read, its hub, and how often the hub was asked.</summary>
    internal sealed class Stage(
        string[] files,
        HubStandIn hub,
        IHubQuestion? question = null,
        IHubConnector? door = null
    )
    {
        public HubStandIn Hub => hub;

        public SetClock Clock { get; } = new();

        /// <summary>Null for <see cref="StoredPartition.AnswerTime"/>.</summary>
        public TimeSpan? AnswerTime { get; init; }

        /// <summary>So often the files have been listed.</summary>
        public int Listings { get; private set; }

        public Task PlayAsync(Start start, Func<PartitionReader, Task> read, EntryState state = EntryState.Sound) =>
            StoredPartition.JoinAsync(
                [.. EntriesOf(files).Select(entry => entry with { State = state })],
                new PartitionRead
                {
                    Start = start,
                    HubQuestion = question ?? hub,
                    AnswerTime = AnswerTime,
                    Answer = (_, request) =>
                    {
                        Listings += request.Query("comp") is "list" ? 1 : 0;
                        return null;
                    },
                },
                door ?? hub,
                most: 100,
                Clock,
                (reader, _) => read(reader.ShouldNotBeNull())
            );
    }

    internal static EventPosition Position(long number, long later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number).AddMilliseconds(later));

    internal static ScriptedQuestion Answers(params (long Oldest, long Newest)[] ranges)
    {
        ScriptedQuestion question = new();
        foreach ((long oldest, long newest) in ranges)
        {
            HeldEvent last = Held(newest);
            question.Answer(
                new RangeReply(
                    QuestionWay.Https,
                    new RangeAnswer(new PartitionRange(oldest, newest, last.Offset, last.Time))
                )
            );
        }
        return question;
    }

    /// <summary>No opening gets an answer, as behind a firewall that drops everything, or each gets this one.</summary>
    private sealed class ShutDoor(HubEnding? refusal = null) : IHubConnector
    {
        public bool IsAsked { get; private set; }

        public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
            IsAsked = true;
            if (refusal is { } ending)
            {
                return new HubOpening(ending);
            }
            await never.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Tcp));
        }
    }

    /// <summary>It has had these events, and has none of them any more.</summary>
    private static HubStandIn EmptyHub(params HeldEvent[] had)
    {
        HubStandIn hub = HubWith(had);
        hub.Partition().AgeOut(had[^1].Number);
        return hub;
    }

    internal static async Task ShouldGiveGapAsync(PartitionReader reader, Gap gap)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    internal static Gap Missing(long? next) =>
        new(GapReason.StartUnavailable, LastKnown: null, next is { } number ? Position(number) : null, Wanted);

    private static readonly Gap s_mismatch = new(GapReason.PositionMismatch, LastKnown: null, NextFound: null);

    /// <summary>Lets the answer time go by, once the read waits for the hub in this way.</summary>
    internal static async Task<PartitionItem> WaitInVainAsync(Stage stage, PartitionReader reader, Func<bool> waits)
    {
        Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
        await SignInStage.UntilAsync(() => (stage.Clock.Waiting > 0 && waits()) || waiting.IsCompleted);
        stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
        waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
        stage.Clock.Advance(TimeSpan.FromTicks(1));
        return await SignInStage.SoonAsync(waiting);
    }

    /// <summary>No event can lie between a number and itself. So the hub is neither asked nor opened before the files have run out.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHaveTheNumber_AsksNobody()
    {
        ScriptedQuestion question = new();
        Stage stage = new(["3 4 5 6", "7"], HubWith(Held(7), Held(8)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            stage.Hub.Openings.ShouldBeEmpty();
            await ShouldSwitchAsync(reader, 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });

        question.Asked.ShouldBe(0);
    }

    /// <summary>
    /// The hub's oldest event is behind the files' first one. A gap item comes only if the files have nothing at the number or below it either: otherwise the number lies in a hole.
    /// </summary>
    [Theory]
    [InlineData("7 8", true)]
    [InlineData("3 7 8", false)]
    public async Task ReadAsync_TheHubBeginsBehindTheFiles_OpensNoReceiver(string file, bool isMissing)
    {
        Stage stage = new([file], HubWith(Held(9), Held(10)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            if (isMissing)
            {
                await ShouldGiveGapAsync(reader, Missing(next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
            stage.Hub.Openings.ShouldBeEmpty();
        });
    }

    /// <summary>The hub still had 4 as it was asked, so the number lay in a hole. By its first event it has removed that, and nobody else would say so.</summary>
    [Theory]
    [InlineData("7 8 9", 7)]
    [InlineData("7 8 9", 8)]
    // The files have an event below the number too. But the hub had something in front of 7, and no longer has.
    [InlineData("3 7 8 9", 7)]
    [InlineData("3 7 8 9", 8)]
    public async Task ReadAsync_TheHubRemovesEventsBeforeItsFirstOneComes_SaysSoBeforeTheFiles(
        string file,
        long firstOfHub
    )
    {
        HubStandIn hub = HubWith(Held(4), Held(7), Held(8), Held(9));
        hub.Partition().AgeOut(firstOfHub - 1);
        Stage stage = new([file], hub, Answers((4, 9), (firstOfHub, 9)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: 7));
            // Nothing stays open for the time that the program takes.
            hub.OpenReceivers.ShouldBe(0);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
        });
    }

    /// <summary>
    /// The files hold nothing from the number on, and the hub's oldest event is their last one. That one lies in front of the number, so it says nothing of what the hub has removed behind
    /// it. The hub is asked again.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubBeginsWithTheFilesLastEventAndRemovesMore_SaysSoBeforeTheHub()
    {
        HubStandIn hub = HubWith(Held(4), Held(5), Held(7));
        hub.Partition().AgeOut(6);
        ScriptedQuestion question = Answers((4, 7), (7, 7));
        Stage stage = new(["3 4"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// What the hub says after its first event counts only if it reaches that event and the newest number that it has named before. Otherwise the answer is older than one of the
    /// two, and the hub is asked again.
    /// </summary>
    [Theory]
    [InlineData(9, 6, 7)]
    [InlineData(9, 8, 7)]
    // It reaches all that the first one has named, but not the event that the hub has given.
    [InlineData(9, 9, 10)]
    public async Task ReadAsync_TheSecondAnswerIsOld_AsksAgain(long newestOfFirst, long newestOfOld, long firstOfHub)
    {
        HubStandIn hub = HubWith(Held(4), Held(7), Held(8), Held(9), Held(10));
        hub.Partition().AgeOut(firstOfHub - 1);
        ScriptedQuestion question = Answers((4, newestOfFirst), (4, newestOfOld), (firstOfHub, 10));
        Stage stage = new(["7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            // The wait for the next question, its limit, and that of the look.
            await SignInStage.UntilAsync(() =>
                (question.Answered == 2 && stage.Clock.Waiting > 2) || waiting.IsCompleted
            );
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(next: 7));
        });
    }

    /// <summary>
    /// An answer is too old for its question, but it names 6 as the hub's oldest event. It comes before the hub's first event, or behind it. The ones that count name an oldest event
    /// that has long gone. So the old one alone shows that the hub has removed 5 or 6.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReadAsync_OnlyAnAnswerThatWasTooOldShowsTheLoss_SaysSo(int tooOld)
    {
        HubStandIn hub = HubWith(Held(4), Held(6), Held(7), Held(8), Held(9));
        hub.Partition().AgeOut(6);
        ScriptedQuestion question = tooOld == 1 ? Answers((6, 6), (4, 9), (4, 9)) : Answers((4, 9), (6, 8), (4, 9));
        Stage stage = new(["3 7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (question.Answered == tooOld && stage.Clock.Waiting > tooOld) || waiting.IsCompleted
            );
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(next: 7));
        });
    }

    /// <summary>
    /// The first answer doesn't come as far as the files. But it names an event between the start and the files' first one, as the hub's oldest or as its newest. By the next answer that
    /// has gone. The files hold 3, so they would say nothing.
    /// </summary>
    [Theory]
    [InlineData(4, 6, 7)]
    [InlineData(4, 6, 8)]
    [InlineData(6, 8, 7)]
    [InlineData(6, 8, 8)]
    // At the start's own number.
    [InlineData(4, 5, 7)]
    public async Task ReadAsync_OnlyAnAnswerThatWasTooOldNamesAnEventThatIsGone_SaysSo(
        long oldest,
        long newest,
        long firstOfHub
    )
    {
        HubStandIn hub = HubWith(Held(4), Held(5), Held(6), Held(7), Held(8), Held(9));
        hub.Partition().AgeOut(firstOfHub - 1);
        ScriptedQuestion question = Answers((oldest, newest), (firstOfHub, 9));
        Stage stage = new(["3 7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await AfterOneMoreQuestionAsync(stage, reader, question)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
        });
    }

    /// <summary>The first answer names 8, and doesn't come as far as the files. It doesn't settle the question, but the hub had 8. The files begin with 7 and lack 8, so the read must not go on to 9 without a sign.</summary>
    [Fact]
    public async Task ReadAsync_OnlyAnAnswerThatWasTooOldNamesAnEventBehindTheFirstOne_IsNotPassedInSilence()
    {
        ScriptedQuestion question = Answers((4, 8), (9, 10));
        Stage stage = new(["3 7 9 10"], HubWith(Held(9), Held(10)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await AfterOneMoreQuestionAsync(stage, reader, question)).ShouldBe(PartitionItem.Events);
            reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9, 10);
        });
    }

    /// <summary>
    /// The first answer names 8, and the next one is older still: it names 4, in front of the start, or the files' first event, with which the read begins. That says nothing of 8, and doesn't take its place. The
    /// files lack 8.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    public async Task ReadAsync_AnOlderAnswerNamesNoEventBehindTheFilesFirstOne_TheLaterOneIsStillRemembered(long older)
    {
        ScriptedQuestion question = Answers((4, 8), (4, older), (9, 10));
        Stage stage = new(["3 7 9 10"], HubWith(Held(9), Held(10)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            for (int answer = 1; answer <= 2; answer++)
            {
                await SignInStage.UntilAsync(() =>
                    (
                        question.Answered == answer
                        && stage.Clock.WaitsFor(
                            TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between
                        )
                    ) || waiting.IsCompleted
                );
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                stage.Clock.Advance(RepeatedQuestion.Between);
            }

            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events);
            reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9, 10);
        });
    }

    /// <summary>
    /// Of the oldest numbers that the answers have named, the greatest one counts, also if a later answer names a lower one. So the hub has nothing in front of the files' first event. Nor
    /// has any answer named one there: the number lies in a hole.
    /// </summary>
    [Theory]
    [InlineData(8, 0)]
    [InlineData(7, 1)]
    public async Task ReadAsync_AnAnswerThatWasTooOldNamesTheGreatestOldestNumber_BeginsInTheFiles(
        long oldest,
        int openings
    )
    {
        HubStandIn hub = HubWith(Held(7), Held(8), Held(9));
        hub.Partition().AgeOut(oldest - 1);
        ScriptedQuestion question = Answers((oldest, 8), (4, 9));
        Stage stage = new(["3 7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await AfterOneMoreQuestionAsync(stage, reader, question)).ShouldBe(
                PartitionItem.Events,
                $"{reader.Failure}"
            );
            reader.Events[0].SequenceNumber.ShouldBe(7);
        });

        (question.Asked, hub.Openings.Count).ShouldBe((2, openings));
    }

    /// <summary>
    /// The read goes on in the hub, whose first event is 8. An answer that was too old for that one had named 6, between two that name neither 6 nor 7. The greatest numbers don't show it.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AnAnswerBetweenTwoOthersNamesAnEventThatIsGone_SaysSoBeforeTheHub()
    {
        HubStandIn hub = HubWith(Held(4), Held(6), Held(8), Held(9));
        hub.Partition().AgeOut(6);
        ScriptedQuestion question = Answers((4, 9), (4, 6), (4, 9));
        Stage stage = new(["3 4"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (question.Answered == 2 && stage.Clock.Waiting > 1) || waiting.IsCompleted
            );
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(next: 8));
        });
    }

    /// <summary>
    /// By its first answer, the hub's newest event is 7. By its first event it has removed that one, and its oldest number still lags. But the files have 7, so the read begins there.
    /// From the start on, no answer has named an event in front of 7.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasRemovedOnlyWhatTheFilesHave_SaysNothing()
    {
        HubStandIn hub = HubWith(Held(4), Held(7), Held(8));
        hub.Partition().AgeOut(7);
        ScriptedQuestion question = Answers((4, 7), (4, 8));
        Stage stage = new(["3 7"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), static async reader =>
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7)
        );

        question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// Before the first event, the hub has named 8. That one has gone by the time its events come, and its oldest number still lags. So only what it said before the switch shows that 8
    /// was there.
    /// </summary>
    [Fact]
    public async Task ReadAsync_OnlyAnAnswerBeforeTheSwitchHasNamedALostEvent_SaysSo()
    {
        HubStandIn hub = HubWith(Held(4), Held(7), Held(9));
        ScriptedQuestion question = Answers((4, 8), (4, 8), (4, 9));
        Stage stage = new(["3 7"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await ShouldSwitchAsync(reader, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 7, 9);
        });

        question.Asked.ShouldBe(2, "an item is due at the jump anyway");
    }

    /// <summary>The first answer doesn't count, and the hub is asked again.</summary>
    private static async Task<PartitionItem> AfterOneMoreQuestionAsync(
        Stage stage,
        PartitionReader reader,
        ScriptedQuestion question
    )
    {
        Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
        await SignInStage.UntilAsync(() => (question.Answered == 1 && stage.Clock.Waiting > 1) || waiting.IsCompleted);
        waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
        stage.Clock.Advance(RepeatedQuestion.Between);
        return await SignInStage.SoonAsync(waiting);
    }

    /// <summary>
    /// By the first answer, the hub's oldest event is 6: behind the start, and in front of the files' first event. By its first event that one has gone too. So it is missing, whatever the hub still says. But it is asked what else it has
    /// removed, and if it doesn't say, the read ends behind the item.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheHubBeginsBetweenTheStartAndTheFiles_AsksOnceMore(bool isAnswered)
    {
        HubStandIn hub = HubWith(Held(6), Held(7), Held(8), Held(9));
        hub.Partition().AgeOut(6);
        ScriptedQuestion question = isAnswered ? Answers((6, 9), (7, 9)) : Answers((6, 9));
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoToken));
        Stage stage = new(["7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: 7));
            if (isAnswered)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
            }
            else
            {
                (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.NoToken);
            }
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The hub's first event is there, and the hub doesn't say in time what it has removed before it. That is an error of its own, and no silence. The question began just before
    /// the time for the event was over, and still has all of its own.
    /// </summary>
    [Fact]
    public async Task ReadAsync_NoSecondAnswerInTime_EndsWithThat()
    {
        HubStandIn hub = EmptyHub(Held(4), Held(5));
        ScriptedQuestion question = Answers((4, 9));
        Stage stage = new(["7 8 9"], hub, question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
            stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
            hub.Partition().Arrive(Held(7), Held(8), Held(9));
            await SignInStage.UntilAsync(() => question.Asked == 2 || waiting.IsCompleted);
            stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(TimeSpan.FromTicks(1));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Hub?.Question, failure.IsHubSilent).ShouldBe((QuestionFailure.GivenUp, false));
        });
    }

    /// <summary>The hub's oldest event is the files' first one, so nothing of it lies in front of that. Nobody has to ask a second time.</summary>
    [Theory]
    [InlineData("7 8", true)]
    [InlineData("3 7 8", false)]
    public async Task ReadAsync_BothBeginWithTheSameEvent_AsksOnce(string file, bool isMissing)
    {
        ScriptedQuestion question = Answers((7, 8));
        Stage stage = new([file], HubWith(Held(7), Held(8)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            if (isMissing)
            {
                await ShouldGiveGapAsync(reader, Missing(next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });

        question.Asked.ShouldBe(1);
    }

    /// <summary>The hub's first event comes later than the files' one. The hub still has 4, so 5 lies in a hole.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsFirstEventIsLater_BeginsInTheFiles()
    {
        Stage stage = new(["7 8 9"], HubWith(Held(4), Held(8), Held(9), Held(10)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
            await ShouldSwitchAsync(reader, 9);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>The look has seen 8 in the hub, and a file goes from 7 to 9.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesPassOverTheHubsFirstEvent_SaysSo()
    {
        Stage stage = new(["7 9"], HubWith(Held(4), Held(8), Held(9)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9);
        });
    }

    /// <summary>The hub has 6, so the read is live from there on. But it lacks 7, which the files have.</summary>
    [Fact]
    public async Task ReadAsync_TheLiveReadPassesOverTheFilesFirstEvent_SaysSo()
    {
        Stage stage = new(["7"], HubWith(Held(4), Held(6), Held(8)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    /// <summary>Both begin with 7, and the two are not the same event. If both lack the number of the start, that is said first. What is wrong in the file behind 7 isn't needed by then, so nobody hears of it.</summary>
    [Theory]
    [InlineData("7 8", true)]
    [InlineData("7 8", false)]
    [InlineData("7 6", true)]
    [InlineData("7 6", false)]
    public async Task ReadAsync_BothBeginWithAnotherEvent_EndsWithAnError(string file, bool bothLackTheStart)
    {
        HubStandIn hub = HubWith(Held(4), Held(7, later: 5), Held(8));
        if (bothLackTheStart)
        {
            hub.Partition().AgeOut(4);
        }
        Stage stage = new([file], hub);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            if (bothLackTheStart)
            {
                await ShouldGiveGapAsync(reader, Missing(next: null));
            }
            await ShouldGiveGapAsync(reader, s_mismatch);
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub).ShouldBe((Position(7), Position(7, later: 5)));
        });
    }

    /// <summary>
    /// Capture writes only what the hub has had. So a hub that hasn't come as far as an event of the files has another history, or its answer is old. The hub is asked again until
    /// the answer time is over. The files' event is the last one in hand from the number on, or their last one if there is none. No receiver is opened.
    /// </summary>
    [Theory]
    [InlineData("7 8", 6, 0, 8)]
    [InlineData("7 8", 3, 0, 8)]
    [InlineData("7 8", -1, 0, 8)]
    // It has come as far as the first one, and not as far as the last one.
    [InlineData("7 8", 7, 0, 8)]
    [InlineData("7 8", 7, 5, 8)]
    [InlineData("7 8", 8, 5, 8)]
    [InlineData("1", "3 4", 2, 0, 4)]
    [InlineData("1", "3 4", 4, 5, 4)]
    [InlineData("1", "3 4", -1, 0, 4)]
    public async Task ReadAsync_TheHubHasNotComeAsFarAsTheFiles_EndsWithAnError(params object[] row)
    {
        (string[] files, long newest, long later, long compared) = (
            [.. row[..^3].Select(file => $"{file}")],
            (int)row[^3],
            (int)row[^2],
            (int)row[^1]
        );
        HubStandIn hub = newest < 0 ? new HubStandIn() : HubWith(Held(1), Held(newest, later));
        Stage stage = new(files, hub);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            // An event with the same number and another time shows it at once.
            PartitionItem first =
                newest == compared ? await reader.ReadAsync() : await WaitInVainAsync(stage, reader, static () => true);
            (first, reader.Gap).ShouldBe((PartitionItem.Gap, s_mismatch));
            PartitionFailure failure = await ShouldFailAsync(reader);
            Reference? inHub = newest < 0 ? null : new Reference(Position(newest, later), Held(newest).Offset);
            failure.ShouldBe(
                new PartitionFailure
                {
                    Behind = new HubIsBehind(
                        new EventFields(compared, Position(compared).EnqueuedTime, Held(compared).Offset),
                        inHub
                    ),
                }
            );
            string inHubsTime = newest < 0 ? "no event ever" : $"{newest} of {Position(newest, later).EnqueuedTime:O}";
            $"{failure.Behind}".ShouldBe(
                $"{compared} of {Position(compared).EnqueuedTime:O} in the files, {inHubsTime} in the hub"
            );
            $"{failure}".ShouldNotContain(Held(compared).Offset);
        });

        stage.Hub.Openings.ShouldBeEmpty();
    }

    /// <summary>The first two answers are old: the hub has come further. By the third one it still has 4, and gives 6 first.</summary>
    [Fact]
    public async Task ReadAsync_ALaterAnswerComesAsFarAsTheFiles_GoesOnWithThat()
    {
        ScriptedQuestion question = Answers((1, 3), (1, 6), (4, 8), (4, 8));
        Stage stage = new(["7 8"], HubWith(Held(4), Held(6), Held(7), Held(8)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            for (int answer = 1; answer < 3; answer++)
            {
                await SignInStage.UntilAsync(() => question.Answered == answer || waiting.IsCompleted);
                await SignInStage.UntilAsync(() => stage.Clock.Waiting > 1 || waiting.IsCompleted);
                (waiting.IsCompleted, stage.Hub.Openings.Count).ShouldBe((false, 0));
                stage.Clock.Advance(RepeatedQuestion.Between);
            }
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, string.Join(' ', reader.Events.Select(one => one.SequenceNumber))).ShouldBe(
                (ReadOrigin.Live, "6 7 8")
            );
        });
    }

    /// <summary>An answer that is too old comes, and then the hub refuses the question. The error is that one: nobody knows whether the two fit together.</summary>
    [Fact]
    public async Task ReadAsync_AnOldAnswerAndThenAFailure_EndsWithTheFailure()
    {
        ScriptedQuestion question = Answers((1, 3));
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoToken));
        Stage stage = new(["7 8"], HubWith(Held(7)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (question.Answered == 1 && stage.Clock.Waiting > 1) || waiting.IsCompleted
            );
            stage.Clock.Advance(RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Hub?.Question, failure.Behind).ShouldBe((QuestionFailure.NoToken, null));
        });
    }

    /// <summary>An answer that is too old comes, then the hub can't be asked, and then the time is over. The old answer is still the best one, so the two don't fit together.</summary>
    [Fact]
    public async Task ReadAsync_AnOldAnswerAndThenNoneInTime_EndsWithTheOldOne()
    {
        ScriptedQuestion question = Answers((1, 3));
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoConnection));
        Stage stage = new(["7 8"], HubWith(Held(7)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            for (int answer = 1; answer < 3; answer++)
            {
                await SignInStage.UntilAsync(() =>
                    (question.Answered == answer && stage.Clock.Waiting > 1) || waiting.IsCompleted
                );
                waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                stage.Clock.Advance(RepeatedQuestion.Between);
            }
            await SignInStage.UntilAsync(() => question.Asked == 3 || waiting.IsCompleted);
            stage.Clock.Advance(StoredPartition.AnswerTime - (2 * RepeatedQuestion.Between));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(s_mismatch);
            HubIsBehind behind = (await ShouldFailAsync(reader)).Behind.ShouldNotBeNull();
            behind.NewestOfHub.ShouldNotBeNull().Position.ShouldBe(Position(3));
        });
    }

    /// <summary>The files end with 4, and so does the hub, with the same event. The read waits there for 5.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsNewestEventIsTheFilesLastOne_WaitsThereForTheNext()
    {
        HubStandIn hub = HubWith(Held(3), Held(4));
        Stage stage = new(["3 4"], hub);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            hub.Partition().Arrive(Held(5));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events);
            (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Live, 5));
        });
    }

    /// <summary>Without an event in the files, there is nothing to hold against the hub. The partition is new, and the read waits for its first event.</summary>
    [Theory]
    [InlineData]
    [InlineData("")]
    public async Task ReadAsync_NeitherHasEverHadAnEvent_Waits(params string[] files)
    {
        HubStandIn hub = new();
        Stage stage = new(files, hub);

        await stage.PlayAsync(new Start.AtNumber(0), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            hub.Partition().Arrive(Held(0));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events);
            reader.Origin.ShouldBe(ReadOrigin.Live);
        });
    }

    /// <summary>The hub names events in front of the files' first one, and then it gives none. It may still have them. That ends the read also if something is wrong in the file behind its first event.</summary>
    [Theory]
    [InlineData("7 8")]
    [InlineData("7 6")]
    public async Task ReadAsync_TheHubNamesEarlierEventsAndIsSilent_EndsWithAnError(string file)
    {
        Stage stage = new([file], EmptyHub(Held(7), Held(8)), Answers((3, 8)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { IsHubSilent = true });
        });
    }

    /// <summary>A hub that has removed all its events goes on naming the last one, and the files have that.</summary>
    [Theory]
    [InlineData("7", true)]
    [InlineData("3 7", false)]
    public async Task ReadAsync_TheHubNamesTheFilesFirstEventAndIsSilent_BeginsInTheFiles(string file, bool isMissing)
    {
        Stage stage = new([file], EmptyHub(Held(7)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => stage.Hub.OpenCalls == 1)).ShouldBe(
                isMissing ? PartitionItem.Gap : PartitionItem.Events
            );
            if (isMissing)
            {
                reader.Gap.ShouldBe(Missing(next: 7));
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Events);
            }
            (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Files, 7));
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>The hub has said that nothing of it lies in front of 7. Then nobody can reach it. The files have 7, so the read needs nothing from it yet.</summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesTheFilesFirstEventAndCannotBeReached_BeginsInTheFiles()
    {
        ShutDoor door = new();
        Stage stage = new(["3 7"], HubWith(Held(7)), door: door);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => door.IsAsked)).ShouldBe(
                PartitionItem.Events,
                $"{reader.Failure}"
            );
            (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Files, 7));
        });
    }

    /// <summary>The same, but the hub refuses for good. That is no silence, and ends the read at once.</summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesTheFilesFirstEventAndRefuses_EndsWithThat()
    {
        ShutDoor door = new(new HubEnding(HubEndingKind.NotFound, HubStep.Receiving));
        Stage stage = new(["3 7"], HubWith(Held(7)), door: door);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Ending.ShouldNotBeNull()
                .Kind.ShouldBe(HubEndingKind.NotFound)
        );
    }

    /// <summary>
    /// The hub has removed what it had in front of its first event, and that one has no time that can be used. The files have an event with the same number, so they begin the read, behind the gap item.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubsFirstEventHasNoTime_BeginsInTheFiles()
    {
        byte[] annotations = AmqpBytes.Section(
            0x72,
            AmqpBytes.LongMap([
                AmqpBytes.Symbol("x-opt-sequence-number"),
                LiveMessages.Number(7),
                AmqpBytes.Symbol("x-opt-offset"),
                AmqpBytes.Text(Held(7).Offset),
                AmqpBytes.Symbol("x-opt-enqueued-time"),
                AmqpBytes.Text("x"),
            ])
        );
        byte[] message = [.. annotations, .. AmqpBytes.Section(0x75, AmqpBytes.Binary(1, 2, 3))];
        HubStandIn hub = HubWith(Held(4), Held(7) with { Message = message });
        hub.Partition().AgeOut(6);
        Stage stage = new(["7 8", "9"], hub, Answers((4, 9), (7, 9)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9);
        });
    }

    /// <summary>The hub doesn't say how far the partition goes: with a first event in the files, and without one.</summary>
    [Theory]
    [InlineData("7")]
    [InlineData("4")]
    public async Task ReadAsync_TheQuestionFails_EndsWithThat(string file)
    {
        ScriptedQuestion question = new();
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoToken));
        Stage stage = new([file], HubWith(Held(7)), question);

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.NoToken)
        );

        stage.Hub.Openings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("7")]
    [InlineData("4")]
    public async Task ReadAsync_TheQuestionHasNoAnswerInTime_EndsWithThat(string file)
    {
        Stage stage = new([file], HubWith(Held(7)), new ScriptedQuestion());

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            (await WaitInVainAsync(stage, reader, static () => true)).ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(reader);
            (failure.Hub?.Question, failure.Behind).ShouldBe((QuestionFailure.GivenUp, null));
        });
    }

    /// <summary>The program gives up while the hub is asked. The next call doesn't begin in the files.</summary>
    [Fact]
    public async Task ReadAsync_CancelledDuringTheQuestion_IsCancelledForGood()
    {
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        ScriptedQuestion question = new();
        PartitionRead how = new()
        {
            Start = new Start.AtNumber(Wanted),
            HubQuestion = question,
            Stop = program.Token,
        };

        await StoredPartition.JoinAsync(
            EntriesOf("7"),
            how,
            HubWith(Held(7)),
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => question.Asked == 1 || waiting.IsCompleted);
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(waiting));
                await ShouldThrowAsync<OperationCanceledException>(reader);
            }
        );
    }

    /// <summary>A lower number and a much later time: the hub was made again, and its new events have come past the files' ones.</summary>
    [Fact]
    public async Task ReadAsync_TheHubWasMadeAgainAndIsAhead_EndsWithAnError()
    {
        Stage stage = new(["7"], HubWith(Held(4), Held(6, later: 20_000), Held(8, later: 20_000)));

        await stage.PlayAsync(new Start.AtNumber(Wanted), async reader =>
        {
            await ShouldGiveGapAsync(reader, s_mismatch);
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub).ShouldBe((Position(7), Position(6, later: 20_000)));
        });
    }

    /// <summary>The search needs the file, so the hub doesn't count.</summary>
    [Fact]
    public async Task ReadAsync_AFileOfTheSearchCannotBeRead_EndsWithItsError()
    {
        Stage stage = new(["7"], HubWith(Held(5), Held(7)));

        await stage.PlayAsync(
            new Start.AtNumber(Wanted),
            async reader => (await ShouldFailAsync(reader)).Files.ShouldNotBeNull(),
            EntryState.Gone
        );

        stage.Hub.Openings.ShouldBeEmpty();
    }

    [Fact]
    public async Task OpenAsync_ANegativeNumber_AsksNobody()
    {
        Stage stage = new(["7"], HubWith(Held(7)));

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            stage.PlayAsync(new Start.AtNumber(-1), static _ => Task.CompletedTask)
        );

        (stage.Listings, stage.Hub.Openings.Count).ShouldBe((0, 0));
    }

    /// <summary>Which files such a read leaves out is open for a read that also uses the hub (ITEM-19). It says so before it lists any.</summary>
    [Fact]
    public async Task OpenAsync_AStartThatIsNotBuilt_SaysSo()
    {
        Stage stage = new(["7"], HubWith(Held(7)));

        await Should.ThrowAsync<NotSupportedException>(() =>
            stage.PlayAsync(
                new Start.Resume(
                    new Reference(Position(7), Held(7).Offset),
                    IsDue: false,
                    MergeTime: null,
                    PastUnreadable: true
                ),
                static _ => Task.CompletedTask
            )
        );

        stage.Listings.ShouldBe(0);
    }

    /// <summary>No file can hold the first event. A list that fails would end a read that doesn't need it, and a count of 0 would say that there is no file.</summary>
    [Fact]
    public async Task OpenAsync_AtTheNewestEvent_ListsNothing()
    {
        HubStandIn hub = HubWith(Held(7), Held(8));
        Stage stage = new(["7"], hub);

        await stage.PlayAsync(new Start.Newest(), async reader =>
        {
            (reader.FileCount, reader.AlmostFitting).ShouldBe((null, null));
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
            hub.Partition().Arrive(Held(9));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events.ShouldHaveSingleItem().SequenceNumber).ShouldBe((ReadOrigin.Live, 9));
        });

        stage.Listings.ShouldBe(0);
    }
}
