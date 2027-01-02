using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;
using Lack = Spruit.EventHubs.Tests.Reading.UnusableFirstEventTests.Lack;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the shared cases (<see cref="SwitchCaseTests"/>) don't show of a read of files and hub that starts at a time (decision 0165). If nothing else is said, the event with the number n
/// was enqueued at the second n, and the read starts at the second 5.
/// </summary>
public sealed class JoinedTimeTests
{
    private static Start.AtTime At(double second) => new(FileSketch.Moment.AddSeconds(second));

    private static EventPosition Position(long number, long later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number).AddMilliseconds(later));

    /// <summary>Events can be missing from this number on.</summary>
    private static Gap Missing(long from, long? next) =>
        new(GapReason.StartUnavailable, LastKnown: null, next is { } number ? Position(number) : null, from);

    private static readonly Gap s_mismatch = new(GapReason.PositionMismatch, LastKnown: null, NextFound: null);

    /// <summary>The hub's answers, in order. The newest event of each can come so many milliseconds later than its second, or earlier.</summary>
    private static ScriptedQuestion Answers(params (long Oldest, long Newest, long Later)[] ranges)
    {
        ScriptedQuestion question = new();
        foreach ((long oldest, long newest, long later) in ranges)
        {
            HeldEvent last = Held(newest, later);
            question.Answer(
                new RangeReply(
                    QuestionWay.Https,
                    new RangeAnswer(new PartitionRange(oldest, newest, last.Offset, last.Time))
                )
            );
        }
        return question;
    }

    /// <summary>Reads the first item. After each answer with one of these places in the order, the hub is asked again, and a second goes by before that.</summary>
    private static async Task<PartitionItem> AskedAgainAfterAsync(
        Stage stage,
        PartitionReader reader,
        ScriptedQuestion question,
        params int[] answers
    )
    {
        Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
        foreach (int answer in answers)
        {
            await SignInStage.UntilAsync(() =>
                (
                    question.Answered == answer
                    && stage.Clock.WaitsFor(TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || waiting.IsCompleted
            );
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(RepeatedQuestion.Between);
        }
        return await SignInStage.SoonAsync(waiting);
    }

    /// <summary>Nothing can lie between two events with neighbouring numbers. So the read needs nothing from the hub.</summary>
    [Theory]
    [InlineData("3 4 5 6")]
    [InlineData("3 4 | 5 6")]
    [InlineData("3 4", "5 6")]
    public async Task ReadAsync_TheFilesHoldTheEventBeforeTheirFirstOne_AsksTheHubNothing(params string[] files)
    {
        ScriptedQuestion question = new();
        Stage stage = new(files, HubWith(Held(1), Held(2)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5, 6);
        });

        (question.Asked, stage.Hub.Openings.Count).ShouldBe((0, 0));
    }

    /// <summary>
    /// Capture writes only what the hub has had. So the hub has to have come as far as the files' last event in hand, whatever the time of its newest one. Otherwise it is asked again until
    /// the answer time is over. No receiver is opened.
    /// </summary>
    [Theory]
    [InlineData("7 8", 6, 0, 8)]
    // Its newest event is from before the start.
    [InlineData("7 8", 2, 0, 8)]
    [InlineData("7 8", -1, 0, 8)]
    [InlineData("7 8", 7, 0, 8)]
    [InlineData("7 8", 8, 5, 8)]
    // The files have no event for this start.
    [InlineData("3 4", 2, 0, 4)]
    [InlineData("3 4", 4, 5, 4)]
    [InlineData("3 4", -1, 0, 4)]
    public async Task ReadAsync_TheHubHasNotComeAsFarAsTheFiles_EndsWithAnError(
        string file,
        long newest,
        long later,
        long compared
    )
    {
        HubStandIn hub = newest < 0 ? new HubStandIn() : HubWith(Held(1), Held(newest, later));
        Stage stage = new([file], hub);

        await stage.PlayAsync(At(5), async reader =>
        {
            // An event with the same number and another time shows it at once.
            PartitionItem first =
                newest == compared ? await reader.ReadAsync() : await WaitInVainAsync(stage, reader, static () => true);
            (first, reader.Gap).ShouldBe((PartitionItem.Gap, s_mismatch));
            Reference? inHub = newest < 0 ? null : new Reference(Position(newest, later), Held(newest).Offset);
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure
                {
                    Behind = new HubIsBehind(
                        new EventFields(compared, Position(compared).EnqueuedTime, Held(compared).Offset),
                        inHub
                    ),
                }
            );
        });

        hub.Openings.ShouldBeEmpty();
    }

    /// <summary>
    /// The hub's clock has gone back: 10 is from before the start, and 5 and 6 are not. So the hub is opened at the time, and not at its newest event. And that one says nothing of what is missing
    /// in front of the files' first event.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubsNewestEventIsFromBeforeTheStart_LooksAtThatTime(bool isGone)
    {
        HubStandIn hub = HubWith([.. Enumerable.Range(4, 6).Select(number => Held(number)), Held(10, later: -6_000)]);
        ScriptedQuestion question = Answers((4, 10, -6_000), (isGone ? 7 : 4, 10, -6_000));
        if (isGone)
        {
            hub.Partition().AgeOut(6);
        }
        Stage stage = new(["7 8 9"], hub, question);

        await stage.PlayAsync(At(5), async reader =>
        {
            if (isGone)
            {
                await ShouldGiveGapAsync(reader, Missing(from: 4, next: 7));
                await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
            }
            else
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5, 6, 7, 8, 9, 10);
            }
        });
    }

    /// <summary>The hub holds nothing in front of the files' first event, and never said that it did.</summary>
    [Theory]
    [InlineData("7 8", 9)]
    [InlineData("3 7 8", 9)]
    [InlineData("7 8", 7)]
    [InlineData("3 7 8", 7)]
    public async Task ReadAsync_TheHubBeginsWithTheFilesFirstEventOrBehindIt_OpensNoReceiver(string file, long oldest)
    {
        ScriptedQuestion question = Answers((oldest, 10, 0));
        Stage stage = new([file], HubWith(Held(oldest), Held(10)), question);

        await stage.PlayAsync(At(5), async reader => await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8));

        (question.Asked, stage.Hub.Openings.Count).ShouldBe((1, 0));
    }

    /// <summary>
    /// The first answer is too old for the files, and names an older event than the next one does. So the hub has removed something in front of the files' first event since. The gap item names
    /// the number behind the last event before the start that the reader knows of.
    /// </summary>
    [Theory]
    [InlineData("7 8", 2, 2, 3)]
    [InlineData("3 7 8", 2, 2, 4)]
    [InlineData("3 7 8", 4, 4, 5)]
    // Its newest event lies behind the files' first one. Only its oldest number shows that something was in front of that.
    [InlineData("7 8 9", 4, 8, 4)]
    public async Task ReadAsync_TheHubRemovesEventsBetweenTwoAnswers_SaysSoBeforeTheFiles(
        string file,
        long oldest,
        long newest,
        long from
    )
    {
        ScriptedQuestion question = Answers((oldest, newest, 0), (8, 9, 0));
        Stage stage = new([file], HubWith(Held(8), Held(9)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(from, next: 7));
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Files, 7));
        });

        stage.Hub.Openings.ShouldBeEmpty();
    }

    /// <summary>The first answer names 8, and doesn't come as far as the files. Only that one names it. The files begin with 7 and lack 8, so the read must not go on to 9 without a sign.</summary>
    [Fact]
    public async Task ReadAsync_OnlyAnAnswerThatWasTooOldNamesAnEventBehindTheFirstOne_IsNotPassedInSilence()
    {
        ScriptedQuestion question = Answers((4, 8, 0), (9, 10, 0));
        Stage stage = new(["2 7 9 10"], HubWith(Held(9), Held(10)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(from: 3, next: 7));
            await PartitionReaderTests.ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9, 10);
        });
    }

    /// <summary>
    /// The first answer names 8, and the next one is older still: it names 4, from before the start, or the files' first event, with which the read begins. That says nothing of 8, and doesn't take its place. The
    /// files lack 8.
    /// </summary>
    [Theory]
    [InlineData(4, 5)]
    [InlineData(7, 3)]
    public async Task ReadAsync_AnOlderAnswerNamesNoEventBehindTheFilesFirstOne_TheLaterOneIsStillRemembered(
        long older,
        long from
    )
    {
        ScriptedQuestion question = Answers((4, 8, 0), (4, older, 0), (9, 10, 0));
        Stage stage = new(["2 7 9 10"], HubWith(Held(9), Held(10)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1, 2)).ShouldBe(
                PartitionItem.Gap,
                $"{reader.Failure}"
            );
            reader.Gap.ShouldBe(Missing(from, next: 7));
            await PartitionReaderTests.ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9, 10);
        });
    }

    /// <summary>
    /// The numbers of the files go back: their last event before the start is 10, and their first one from then on is 7. So 10 says nothing of what is missing in front of 7. The hub holds 5 and 6 as
    /// it is asked, and by its first event they have gone.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheFilesLastEventBeforeTheStartHasAHigherNumber_DoesNotCountForTheGap()
    {
        HubStandIn hub = HubWith(Held(7), Held(8), Held(9));
        Stage stage = new(["10@4900", "7 8"], hub, Answers((4, 9, 0), (7, 9, 0)));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(from: 0, next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });
    }

    /// <summary>
    /// The same, and the files hold lower numbers than 7 from before the start too. They are from before the numbers went back, so they don't say where those in front of 7 begin. The hub holds nothing in front of its first
    /// event any more, so anything can be missing there.
    /// </summary>
    [Theory]
    [InlineData(5, "3 10@4900", "7 8")]
    [InlineData(5, "3 | 10@4900", "7 8")]
    // The hub's first event has a number that the files have too.
    [InlineData(5, "5@4000 10@4900", "7 8")]
    [InlineData(6, "1 4", "2 10@4900", "7 8")]
    // They go back twice.
    [InlineData(6, "5@4000", "3 10@4900", "7 8")]
    public async Task ReadAsync_TheFilesNumbersGoBackAtTheirFirstEvent_AnythingInFrontCanBeMissing(
        int oldest,
        params string[] files
    )
    {
        Stage stage = new(files, Holds(oldest));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(from: 0, next: oldest));
            await ShouldGiveAsync(reader, ReadOrigin.Live, NumbersFrom(oldest));
        });
    }

    /// <summary>The same, but the hub still holds an event in front of the read's first one, or that is the first event that a partition can have. So nothing is missing there.</summary>
    [Theory]
    [InlineData(2, 4)]
    [InlineData(0, 0)]
    public async Task ReadAsync_TheFilesNumbersGoBackAndTheHubHoldsWhatIsInFront_NothingIsMissing(long held, long next)
    {
        HubStandIn hub = HubWith([
            .. held < next ? [Held(held)] : Array.Empty<HeldEvent>(),
            Held(next, later: 6_000),
            Held(7),
            Held(8),
        ]);
        Stage stage = new(["3 10@4900", "7 8"], hub);

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, next);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7, 8);
        });
    }

    /// <summary>The numbers go back in front of the files' last event before the start. So that one counts as always, and not the greatest number.</summary>
    [Theory]
    [InlineData("10@4900", "3", "7 8")]
    [InlineData("1 4", "10@4900", "2 3", "7 8")]
    public async Task ReadAsync_TheFilesNumbersGoBackEarlier_TheLastEventInFrontCounts(params string[] files)
    {
        Stage stage = new(files, Holds(5));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(from: 4, next: 5));
            await ShouldGiveAsync(reader, ReadOrigin.Live, NumbersFrom(5));
        });
    }

    /// <summary>
    /// The files have the number right in front of their first event, from before the numbers went back. That one is no neighbour of it: the hub has other events there, and gives them.
    /// </summary>
    [Theory]
    [InlineData("5@4000", "3", "6 7")]
    [InlineData("5@4000 10@4900", "6 7")]
    public async Task ReadAsync_TheFilesNumbersGoBackAndTheyHoldTheNumberInFront_TheHubIsAsked(params string[] files)
    {
        HubStandIn hub = HubWith(Held(3), Held(4, later: 1_500), Held(5, later: 600), Held(6), Held(7));
        Stage stage = new(files, hub);

        await stage.PlayAsync(At(5), async reader =>
        {
            if (files[0] is "5@4000")
            {
                // The files have another event 5, from a second and a half before the read's first one.
                await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(
                    new Gap(GapReason.KnownEventMissing, Position(4, later: 1_500), Position(5, later: 600))
                );
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5, 6, 7);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4, 5, 6, 7);
        });
    }

    /// <summary>The hub goes on with 4, behind the files' 3, and long after their 9. That 9 is from before the numbers went back, so it is no sign of another history.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGoesOnLongAfterTheFilesGreatestNumber_IsNoSignOfAnotherHistory()
    {
        Stage stage = new(["9@4000", "3", "20"], HubWith(Held(3), Held(4, later: 16_000), Held(20)));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
        });
    }

    /// <summary>The files hold no event of the read. Then their last event counts, 3, and not their greatest number, 9. The hub's first event can be numbered above 9 or below it.</summary>
    [Theory]
    [InlineData(12, 0)]
    [InlineData(6, 2_000)]
    public async Task ReadAsync_AllEventsOfTheFilesAreFromBeforeTheStartAndTheirNumbersGoBack_TheLastCounts(
        long next,
        long later
    )
    {
        Stage stage = new(["9@4000", "3"], HubWith(Held(next, later), Held(next + 1, later)));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(next, later), Requested: 4)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Live, next, next + 1);
        });
    }

    /// <summary>
    /// The hub has to have come as far as the last event of the files, 3, and not as far as their greatest number. So the two fit together, and the read begins with the hub's 4, also if that came more than ten seconds
    /// after the files' 9.
    /// </summary>
    [Theory]
    [InlineData(2_000)]
    [InlineData(16_000)]
    public async Task ReadAsync_TheHubHasComeAsFarAsTheFilesLastEventAndNotAsTheirGreatest_BeginsThere(long later)
    {
        Stage stage = new(["9@4000", "3"], HubWith(Held(3), Held(4, later)));

        await stage.PlayAsync(At(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
            stage.Hub.Questions.ShouldBe(1, "the files' 3 has told the place, so nothing can be missing in front of 4");
        });
    }

    private static long[] NumbersFrom(int oldest) =>
        [.. Enumerable.Range(oldest, 10 - oldest).Select(static number => (long)number)];

    /// <summary>A hub that holds the events from this number to 9.</summary>
    private static HubStandIn Holds(int oldest) =>
        HubWith([.. NumbersFrom(oldest).Select(static number => Held(number))]);

    /// <summary>The same, and 7 was enqueued more than ten seconds after 10. The hub has the same 7, so the two fit together.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesLastEventBeforeTheStartHasAHigherNumber_IsNoSignOfAnotherHistory()
    {
        HubStandIn hub = HubWith(Held(4), Held(7, later: 14_000), Held(8, later: 14_000));
        Stage stage = new(["10@4900", "7@21000 8@22000"], hub);

        await stage.PlayAsync(At(20), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });
    }

    /// <summary>The first answer says that the partition never had an event. It is too old, and names nothing that could have gone.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstAnswerNamesNoEvent_ShowsNoLoss()
    {
        ScriptedQuestion question = new();
        question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(Range: null)));
        question.Answer(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(7, 9, Held(9).Offset, Held(9).Time)))
        );
        Stage stage = new(["7 8"], HubWith(Held(7), Held(8), Held(9)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1)).ShouldBe(PartitionItem.Events, $"{reader.Gap}");
        });

        stage.Hub.Openings.ShouldBeEmpty();
    }

    /// <summary>
    /// An answer has named 5, which belongs to the read, and the next one names 6 as the newest, from before the start. So nothing can lie between 6 and the files' 7. But 5 was there, and nobody
    /// has it. It is so whether the hub now begins behind the files' first event, or gives a later one than that.
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(4)]
    public async Task ReadAsync_AnAnswerHasNamedAnEventOfTheReadInFrontOfTheFiles_SaysSo(long oldestThen)
    {
        HubStandIn hub = HubWith(Held(4), Held(8), Held(9));
        hub.Partition().AgeOut(4);
        ScriptedQuestion question = Answers((4, 5, 0), (4, 6, -2_000), (oldestThen, 9, 0));
        Stage stage = new(["7 8"], hub, question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1, 2)).ShouldBe(
                PartitionItem.Gap,
                $"{reader.Failure}"
            );
            reader.Gap.ShouldBe(Missing(from: 7, next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });

        question.Asked.ShouldBe(3);
    }

    /// <summary>
    /// The first answer names 6 as the newest event, from before the start. So nothing can lie in front of the files' 7, whatever the hub has removed, and it isn't asked once more. It has named 8 too,
    /// which the files have.
    /// </summary>
    [Theory]
    [InlineData(2, 1)]
    [InlineData(9, 0)]
    public async Task ReadAsync_TheFilesFirstEventIsRightBehindOneThatTheHubNamed_SaysNothing(
        long oldestThen,
        int openings
    )
    {
        HubStandIn hub = HubWith(Held(9), Held(10));
        ScriptedQuestion question = Answers((2, 6, 0), (2, 8, 0), (oldestThen, 9, 0));
        Stage stage = new(["7 8 9"], hub, question);

        await stage.PlayAsync(At(6.5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1, 2)).ShouldBe(PartitionItem.Events, $"{reader.Gap}");
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Files, 7));
        });

        (question.Asked, hub.Openings.Count).ShouldBe((3, openings));
    }

    /// <summary>Nobody knows an event from before the start. So events can be missing from the oldest number of the first answer on, and a later answer changes nothing about that.</summary>
    [Fact]
    public async Task ReadAsync_NoEventBeforeTheStartIsKnown_TheFirstAnswerSaysFromWhereOnEventsCanBeMissing()
    {
        ScriptedQuestion question = Answers((2, 6, 0), (8, 9, 0));
        Stage stage = new(["7 8"], HubWith(Held(8), Held(9)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(from: 2, next: 7));
        });
    }

    /// <summary>All events of the hub are from the start on, and the files have only the last one. The read begins in the hub.</summary>
    [Fact]
    public async Task ReadAsync_TheHubHoldsEarlierEventsOfThatTime_BeginsThere()
    {
        Stage stage = new(["3"], HubWith(Held(1), Held(2), Held(3)));

        await stage.PlayAsync(At(1), async reader => await ShouldGiveAsync(reader, ReadOrigin.Live, 1, 2, 3));
    }

    /// <summary>The hub had named 7, which lies in front of the files' first event. But the read begins with 5, and 7 comes behind it.</summary>
    [Fact]
    public async Task ReadAsync_TheReadBeginsInTheHubInFrontOfANamedEvent_SaysNothing()
    {
        ScriptedQuestion question = Answers((5, 7, 0), (5, 10, 0));
        HubStandIn hub = HubWith(Held(5), Held(6), Held(7), Held(9), Held(10));
        Stage stage = new(["9 10"], hub, question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 1)).ShouldBe(
                PartitionItem.Events,
                $"{reader.Failure}"
            );
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Live, 5));
        });
    }

    /// <summary>
    /// The hub's first event has a lower number than the files' one. If it came by more than ten seconds later, the hub was made again (decision 0097). By up to ten, its clock may have gone back.
    /// </summary>
    [Theory]
    [InlineData(12_000, false)]
    [InlineData(12_001, true)]
    public async Task ReadAsync_TheHubsLowerEventIsLater_CountsAsAnotherHistoryAfterTenSeconds(
        long later,
        bool isAnother
    )
    {
        Stage stage = new(["3"], HubWith(Held(1, later), Held(3)));

        await stage.PlayAsync(At(1), async reader =>
        {
            if (!isAnother)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 1);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
                return;
            }
            await ShouldGiveGapAsync(reader, s_mismatch);
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub).ShouldBe((Position(3), Position(1, later)));
        });
    }

    /// <summary>Both begin with 7, and the two are not the same event. If the hub has removed events in front of it, that is said first.</summary>
    [Theory]
    [InlineData("7 8", 2, true)]
    [InlineData("3 7 8", 4, true)]
    [InlineData("7 8", 2, false)]
    [InlineData("3 7 8", 4, false)]
    public async Task ReadAsync_BothBeginWithAnotherEvent_EndsWithAnError(string file, long from, bool isGone)
    {
        HubStandIn hub = HubWith(Held(4), Held(7, later: 5), Held(8));
        if (isGone)
        {
            hub.Partition().AgeOut(4);
        }
        Stage stage = new([file], hub, Answers((2, 8, 0), (isGone ? 7 : 4, 8, 0)));

        await stage.PlayAsync(At(5), async reader =>
        {
            if (isGone)
            {
                await ShouldGiveGapAsync(reader, Missing(from, next: null));
            }
            await ShouldGiveGapAsync(reader, s_mismatch);
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub).ShouldBe((Position(7), Position(7, later: 5)));
        });
    }

    /// <summary>
    /// The hub holds events in front of the files' first one as it is asked, and by its first event some have gone. An event before the start in the files doesn't rule that out. Only an answer
    /// that names a lower oldest number than the files' first one does.
    /// </summary>
    [Theory]
    [InlineData("7 8", 7, 7, 2)]
    // The hub gives the event behind the files' first one. That one still counts.
    [InlineData("7 8", 8, 7, 2)]
    [InlineData("7 8", 8, 8, 2)]
    [InlineData("3 7 8", 7, 7, 4)]
    [InlineData("3 7 8", 8, 8, 4)]
    [InlineData("7 8", 8, 6, null)]
    [InlineData("3 7 8", 8, 6, null)]
    public async Task ReadAsync_TheHubRemovesEventsBeforeItsFirstOneComes_SaysSoBeforeTheFiles(
        string file,
        long firstOfHub,
        long oldestThen,
        int? from
    )
    {
        HubStandIn hub = HubWith(Held(2), Held(5), Held(7), Held(8));
        hub.Partition().AgeOut(firstOfHub - 1);
        ScriptedQuestion question = Answers((2, 8, 0), (oldestThen, 8, 0));
        Stage stage = new([file], hub, question);

        await stage.PlayAsync(At(5), async reader =>
        {
            if (from is { } number)
            {
                await ShouldGiveGapAsync(reader, Missing(number, next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>The second answer knows of the files' first event, but not of the one that the hub has given. So it is too old, and the hub is asked again.</summary>
    [Fact]
    public async Task ReadAsync_TheSecondAnswerDoesNotReachTheHubsFirstEvent_AsksAgain()
    {
        ScriptedQuestion question = Answers((4, 7, 0), (4, 7, 0), (8, 8, 0));
        Stage stage = new(["7"], HubWith(Held(8)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await AskedAgainAfterAsync(stage, reader, question, 2)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(Missing(from: 4, next: 7));
        });

        question.Asked.ShouldBe(3);
    }

    /// <summary>The hub's first event is there, and the hub refuses the question what it has removed in front of it.</summary>
    [Theory]
    [InlineData("7 8")]
    [InlineData("3 7 8")]
    public async Task ReadAsync_NoSecondAnswer_EndsWithThat(string file)
    {
        ScriptedQuestion question = Answers((2, 8, 0));
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoToken));
        Stage stage = new([file], HubWith(Held(7), Held(8)), question);

        await stage.PlayAsync(At(5), async reader =>
        {
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.NoToken);
        });
    }

    /// <summary>The hub names events in front of the files' first one and gives nothing.</summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesEarlierEventsAndIsSilent_EndsWithAnError()
    {
        HubStandIn hub = HubWith(Held(4), Held(8));
        hub.Partition().AgeOut(8);
        Stage stage = new(["7 8"], hub, Answers((4, 8, 0)));

        await stage.PlayAsync(At(5), async reader =>
        {
            (await WaitInVainAsync(stage, reader, () => hub.OpenCalls == 1)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { IsHubSilent = true });
        });
    }

    /// <summary>The files end before the start. Their last event says from where on events can be missing. The read begins in the hub, and that is no switch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheFilesEndBeforeTheStart_BeginsInTheHubBehindTheirLastEvent(bool isGone)
    {
        HubStandIn hub = HubWith(Held(1), Held(7), Held(8));
        ScriptedQuestion question = Answers((1, 8, 0), (isGone ? 7 : 1, 8, 0));
        Stage stage = new(["3 4"], hub, question);

        await stage.PlayAsync(At(6), async reader =>
        {
            if (isGone)
            {
                await ShouldGiveGapAsync(reader, Missing(from: 5, next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7, 8);
        });
    }

    /// <summary>The files end with 4, before the start. The hub has a 4 of its own from after it, so it was made again.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGivesAnotherEventUnderTheNumberOfTheFilesLastOne_EndsWithAnError()
    {
        HubStandIn hub = HubWith(Held(2), Held(4, later: 16_000), Held(5, later: 16_000));
        Stage stage = new(["3 4"], hub);

        await stage.PlayAsync(At(6), async reader =>
        {
            await ShouldGiveGapAsync(reader, s_mismatch);
            Mismatch both = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Mismatch.ShouldNotBeNull();
            (both.Expected.Position, both.Found.Position).ShouldBe((Position(4), Position(4, later: 16_000)));
        });
    }

    /// <summary>
    /// The same, and the offset of the hub's 4 can't be used. An event that only the files have shown isn't compared then, so the error for that offset ends the read. If the hub has named the 4 of the files as its
    /// newest event, it is compared (decision 0182, point 3).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheHubsOtherEventHasNoOffset_IsComparedOnlyIfTheHubHadTheFirst(bool hasNamedIt)
    {
        HubStandIn hub = HubWith(Held(2), UnusableFirstEventTests.Lacking(Lack.Offset, 4, later: 16_000));
        ScriptedQuestion question = Answers(hasNamedIt ? (2, 4, 0) : (2, 5, 16_000));
        Stage stage = new(["3 4"], hub, question);

        await stage.PlayAsync(At(6), async reader =>
        {
            if (!hasNamedIt)
            {
                (await ShouldFailAsync(reader)).ShouldBe(
                    UnusableFirstEventTests.ErrorOf(Lack.Offset, 4, later: 16_000)
                );
                return;
            }
            await ShouldGiveGapAsync(reader, s_mismatch);
            Mismatch both = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Mismatch.ShouldNotBeNull();
            (both.Expected.Position, both.Found).ShouldBe((Position(4), new Reference(Position(4, later: 16_000), "")));
        });
    }

    /// <summary>No file holds an event, so the hub alone decides.</summary>
    [Theory]
    [InlineData]
    [InlineData("")]
    public async Task ReadAsync_NoFileHoldsAnEvent_BeginsInTheHub(params string[] files)
    {
        Stage stage = new(files, HubWith(Held(4), Held(5), Held(6)));

        await stage.PlayAsync(At(5), async reader => await ShouldGiveAsync(reader, ReadOrigin.Live, 5, 6));
    }
}
