using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The hub's first event of a read of files and hub has no time or no offset that can be used. Its number still says which source begins the read (ITEM-19), and the reader doesn't forget that the hub had it.
/// </summary>
public sealed class UnusableFirstEventTests
{
    /// <summary>What the hub's event lacks.</summary>
    public enum Lack
    {
        /// <summary>A time that can be used.</summary>
        Time,

        /// <summary>An offset that can be used.</summary>
        Offset,
    }

    internal static HeldEvent Lacking(Lack lack, long number, long later = 0, string? offset = null)
    {
        HeldEvent sound = Held(number, later, offset);
        byte[] annotations = AmqpBytes.Section(
            0x72,
            AmqpBytes.LongMap([
                AmqpBytes.Symbol("x-opt-sequence-number"),
                LiveMessages.Number(number),
                AmqpBytes.Symbol("x-opt-offset"),
                AmqpBytes.Text(lack is Lack.Offset ? "" : sound.Offset),
                AmqpBytes.Symbol("x-opt-enqueued-time"),
                lack is Lack.Time ? AmqpBytes.Text("x") : LiveMessages.Timestamp(sound.Time.ToUnixTimeMilliseconds()),
            ])
        );
        byte[] message = [.. annotations, .. AmqpBytes.Section(0x75, AmqpBytes.Binary(1, 2, 3))];
        return sound with { Message = message };
    }

    internal static PartitionFailure ErrorOf(Lack lack, long number, long later = 0) =>
        new()
        {
            Hub = LiveFailure.Of(
                lack is Lack.Time
                    ? new LiveError(LiveFault.EnqueuedTimeUnusable, number, EnqueuedTime: null)
                    : new LiveError(LiveFault.OffsetUnusable, number, Position(number, later).EnqueuedTime)
            ),
        };

    /// <summary>
    /// The files' first event is 7. The hub's one has the same number or a higher one, so the files begin the read. If the hub has removed something in front of 7 meanwhile, the gap item for that comes first.
    /// </summary>
    [Theory]
    [InlineData(Lack.Time, 8, false)]
    [InlineData(Lack.Time, 8, true)]
    [InlineData(Lack.Offset, 8, false)]
    [InlineData(Lack.Offset, 8, true)]
    [InlineData(Lack.Time, 7, false)]
    [InlineData(Lack.Time, 7, true)]
    [InlineData(Lack.Offset, 7, false)]
    [InlineData(Lack.Offset, 7, true)]
    public async Task ReadAsync_TheHubsFirstEventIsNotBeforeTheFilesOne_BeginsInTheFiles(
        Lack lack,
        long number,
        bool isDue
    )
    {
        HubStandIn hub = HubWith(Held(4), Lacking(lack, number), Held(9));
        Stage stage = new(["7 8 9"], hub, Answers((4, 9), (isDue ? number : 4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            if (isDue)
            {
                await ShouldGiveGapAsync(reader, Missing(next: 7));
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
            hub.OpenReceivers.ShouldBe(0);
        });

        hub.Openings.ShouldHaveSingleItem();
    }

    /// <summary>At the earliest event, the lower number begins the read in the same way.</summary>
    [Theory]
    [InlineData(Lack.Time, 8)]
    [InlineData(Lack.Offset, 8)]
    [InlineData(Lack.Time, 7)]
    [InlineData(Lack.Offset, 7)]
    public async Task ReadAsync_AtTheEarliestEvent_BeginsInTheFiles(Lack lack, long number)
    {
        Stage stage = new(["7 8 9"], HubWith(Lacking(lack, number), Held(9)));

        await stage.PlayAsync(new Start.Earliest(), static reader =>
            ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9)
        );

        stage.Hub.Openings.ShouldHaveSingleItem();
    }

    /// <summary>At a time, an event without an offset has its place by its time.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(7)]
    public async Task ReadAsync_AtATimeWithoutAnOffset_BeginsInTheFiles(long number)
    {
        HubStandIn hub = HubWith(Held(4), Lacking(Lack.Offset, number), Held(9));
        Stage stage = new(["7 8 9"], hub, Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtTime(Position(5).EnqueuedTime), static reader =>
            ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9)
        );

        hub.Openings.ShouldHaveSingleItem();
    }

    /// <summary>At a time, nobody can say on which side of it an event without a time lies. So its error ends the read, whatever its number is.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(7)]
    public async Task ReadAsync_AtATimeWithoutATime_EndsWithItsError(long number)
    {
        HubStandIn hub = HubWith(Held(4), Lacking(Lack.Time, number), Held(9));
        Stage stage = new(["7 8 9"], hub, Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtTime(Position(5).EnqueuedTime), async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(ErrorOf(Lack.Time, number))
        );
    }

    /// <summary>
    /// The hub's event comes before the files' one, so it is the read's first event, and its error ends the read. In the last row it is eleven seconds later than the files' one: with an offset, that would show
    /// another history. Without one, only an event under the same number does.
    /// </summary>
    [Theory]
    [InlineData(Lack.Time, 0)]
    [InlineData(Lack.Offset, 0)]
    [InlineData(Lack.Offset, 12_000)]
    public async Task ReadAsync_TheHubsFirstEventIsBeforeTheFilesOne_EndsWithItsError(Lack lack, long later)
    {
        Stage stage = new(["7 8 9"], HubWith(Held(4), Lacking(lack, 6, later), Held(9)), Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(ErrorOf(lack, 6, later))
        );
    }

    /// <summary>
    /// Both begin with 7, at different times, and the hub's one has no offset. Its number and its time are enough to show two histories (decision 0182), and the error leaves the offset out.
    /// </summary>
    [Theory]
    [InlineData("earliest", 1)]
    [InlineData("number", 1)]
    [InlineData("time", 1)]
    [InlineData("number", -1)]
    public async Task ReadAsync_BothHaveTheNumberAtDifferentTimesAndOneHasNoOffset_EndsWithBoth(string at, long later)
    {
        HeldEvent other = Lacking(Lack.Offset, 7, later);
        HubStandIn hub = at is "earliest" ? HubWith(other, Held(9)) : HubWith(Held(4), other, Held(9));
        Stage stage = new(["7 8 9"], hub, Answers((4, 9), (4, 9)));
        Start start = at switch
        {
            "earliest" => new Start.Earliest(),
            "number" => new Start.AtNumber(5),
            _ => new Start.AtTime(Position(5).EnqueuedTime),
        };

        await stage.PlayAsync(start, async reader =>
        {
            await ShouldGiveGapAsync(reader, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub, differ.OffsetInHub).ShouldBe(
                (Position(7), Position(7, later), null)
            );
        });
    }

    /// <summary>The same behind a gap item for the start. Then the two are said not to fit together.</summary>
    [Fact]
    public async Task ReadAsync_BothHaveTheNumberAtDifferentTimesBehindAGapItem_EndsWithBoth()
    {
        HubStandIn hub = HubWith(Held(4), Lacking(Lack.Offset, 7, later: 5), Held(9));
        Stage stage = new(["7 8 9"], hub, Answers((4, 9), (7, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: null));
            await ShouldGiveGapAsync(reader, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
            BeginningsDiffer differ = (await ShouldFailAsync(reader)).Beginnings.ShouldNotBeNull();
            (differ.FirstOfFiles.Position, differ.FirstOfHub, differ.OffsetInHub).ShouldBe(
                (Position(7), Position(7, later: 5), null)
            );
        });
    }

    /// <summary>
    /// The files' first event is 7, so 5 and 6 can have been removed. The hub is asked for that, and gives no answer. Nobody can say then whether they have gone, so that failure ends the read. The fault of
    /// the hub's own event changes nothing there.
    /// </summary>
    [Theory]
    [InlineData(Lack.Time, 8, false)]
    [InlineData(Lack.Time, 7, false)]
    [InlineData(Lack.Offset, 8, false)]
    [InlineData(Lack.Offset, 7, false)]
    // The program's own strategy fails at the question.
    [InlineData(Lack.Time, 8, true)]
    public async Task ReadAsync_TheHubDoesNotSayWhatItHasRemoved_EndsWithThat(Lack lack, long number, bool isThrown)
    {
        RequestEnd? token = isThrown
            ? new RequestEnd(
                RequestEndReason.StrategyThrew,
                TimeSpan.Zero,
                Tries: 1,
                LastFailure: null,
                new InvalidOperationException("the program's mistake")
            )
            : null;
        ScriptedQuestion question = Answers((4, 9));
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.NoToken) { Token = token });
        Stage stage = new(["7 8 9"], HubWith(Held(4), Lacking(lack, number), Held(9)), question);

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure { Hub = LiveFailure.Of(QuestionFailure.NoToken, token) }
            )
        );

        question.Asked.ShouldBe(2);
    }

    /// <summary>The same if the hub's answer is too old, and no better one comes in time. But that one has named 6, which is gone, so this is said first (decision 0200, point 5).</summary>
    [Theory]
    [InlineData(Lack.Time)]
    [InlineData(Lack.Offset)]
    public async Task ReadAsync_TheHubsSecondAnswerIsTooOldUntilTheTimeIsOver_EndsWithThat(Lack lack)
    {
        ScriptedQuestion question = Answers((4, 9), (4, 6));
        Stage stage = new(["7 8 9"], HubWith(Held(4), Lacking(lack, 8), Held(9)), question);

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (question.Answered == 2 && stage.Clock.WaitsFor(RepeatedQuestion.Between)) || waiting.IsCompleted
            );
            stage.Clock.Advance(RepeatedQuestion.Between);
            await SignInStage.UntilAsync(() => question.Asked == 3 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(StoredPartition.AnswerTime - RepeatedQuestion.Between);
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(Missing(next: 7));
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.GivenUp);
        });
    }

    /// <summary>The first event shows that the connection works, and the program's strategy throws as it hears of that. This ends the read, whatever is wrong with the event.</summary>
    [Theory]
    [InlineData(Lack.Time, true)]
    [InlineData(Lack.Offset, true)]
    [InlineData(Lack.Time, false)]
    public async Task ReadAsync_TheStrategyThrowsAtTheHubsFirstEvent_EndsWithThat(Lack lack, bool isAtANumber)
    {
        NotedStrategy strategy = new() { ThrowsIn = "Ended" };
        PartitionRead how = new()
        {
            Start = isAtANumber ? new Start.AtNumber(5) : new Start.Earliest(),
            HubQuestion = Answers((4, 9), (4, 9)),
            HubStrategy = strategy,
        };
        HubStandIn hub = isAtANumber ? HubWith(Held(4), Lacking(lack, 8), Held(9)) : HubWith(Lacking(lack, 8), Held(9));

        await StoredPartition.JoinAsync(EntriesOf("7 8 9"), how, hub, most: 100, new SetClock(), async (reader, _) =>
            (await ShouldFailAsync(reader.ShouldNotBeNull()))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake)
        );
    }

    /// <summary>
    /// The hub has shown 8 without a time, and a file goes from 7 to 9. That can't stay unsaid, so the hub's error for 8 ends the read. Decision 0178, once it is built, puts a gap item there.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_AFilePassesOverTheEventWithoutATime_SaysSo(bool isAtANumber)
    {
        Stage stage = new(["7 9"], HubWith(Held(4), Lacking(Lack.Time, 8), Held(9)), Answers((4, 9), (4, 9)));
        if (!isAtANumber)
        {
            stage = new(["7 9"], HubWith(Lacking(Lack.Time, 8), Held(9)));
        }

        await stage.PlayAsync(isAtANumber ? new Start.AtNumber(5) : new Start.Earliest(), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9);
        });
    }

    /// <summary>The same for a later file, once 7 has come out. The error says so.</summary>
    [Fact]
    public async Task ReadAsync_ALaterItemPassesOverTheEventWithoutATime_SaysSo()
    {
        Stage stage = new(["7 | 9"], HubWith(Held(4), Lacking(Lack.Time, 8), Held(9)), Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9);
        });
    }

    /// <summary>The files have an event with the number 8. That settles it, and the block behind it needs no 8.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHaveTheNumberOfTheEventWithoutATime_GoesOnBehindIt()
    {
        Stage stage = new(["7 8 | 9"], HubWith(Held(4), Lacking(Lack.Time, 8), Held(9)), Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9);
        });
    }

    /// <summary>Between two files, a step in the numbers gives a gap item. It covers 8, so all is said.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemCoversTheEventWithoutATime_GoesOn()
    {
        Stage stage = new(["7", "9"], HubWith(Held(4), Lacking(Lack.Time, 8), Held(9)), Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await ShouldGiveGapAsync(reader, new Gap(GapReason.KnownEventMissing, Position(7), Position(9)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9);
        });
    }

    /// <summary>The hub has shown 8 without an offset. It is remembered with its time, like an event without a fault.</summary>
    [Fact]
    public async Task ReadAsync_AFilePassesOverTheEventWithoutAnOffset_SaysSo()
    {
        Stage stage = new(["7 9"], HubWith(Held(4), Lacking(Lack.Offset, 8), Held(9)), Answers((4, 9), (4, 9)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await PartitionReaderTests.ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9);
        });
    }

    /// <summary>The first answer names more than the files' last event, so it counts, and nobody asks again. A later one can't take it back.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstAnswerNamesMoreThanTheFilesHave_AsksOnce()
    {
        ScriptedQuestion question = Answers((8, 9), (1, 8));
        Stage stage = new(["7 8"], HubWith(Held(8), Held(9)), question);

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            await ShouldGiveGapAsync(reader, Missing(next: 7));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });

        question.Asked.ShouldBe(1);
    }

    /// <summary>The files end with 4, which has no time that can be used. Its number still says how far the hub must have come. The hub names 3 as its newest event, so the two don't fit together.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesLastEventHasNoTimeAndTheHubEndsBeforeIt_EndsWithAnError()
    {
        Stage stage = new(["1", "3 4-t"], HubWith(Held(1), Held(3)));

        await stage.PlayAsync(new Start.AtNumber(5), async reader =>
        {
            (await WaitInVainAsync(stage, reader, static () => true)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure
                {
                    Behind = new HubIsBehind(
                        new EventFields(4, Time: null, FileSketch.OffsetOf("4")),
                        new Reference(Position(3), Held(3).Offset)
                    ),
                }
            );
        });
    }

    /// <summary>
    /// The look before the first event saw event 4 of the hub, without a time that can be used. When the read comes to it, the hub's copy says its number and time and can't be read otherwise. That is the event that
    /// was known, so it counts as met.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheEventWithoutATimeComesBackUnreadable_GoesOnBehindItsGapItem()
    {
        HubStandIn look = HubWith(Lacking(Lack.Time, 4), Held(5));
        HubStandIn then = HubWith(Held(3), PartitionReaderTests.Unreadable(4), Held(5));
        int openings = 0;
        await StoredPartition.JoinAsync(
            EntriesOf("3"),
            new PartitionRead(),
            new Turns(() => openings++ == 0 ? look : then),
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Files, 3);
                await ShouldSwitchAsync(reader, 3);
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.UnreadableEvent.ShouldBe(Position(4));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
                reader.Close();
            }
        );
    }

    /// <summary>Says for each opening which hub it goes to.</summary>
    private sealed class Turns(Func<HubStandIn> next) : IHubConnector
    {
        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            next().OpenAsync(request, stop);
    }
}
