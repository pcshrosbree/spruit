using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Questions;
using Spruit.EventHubs.Tests.Reading;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A live read that starts at the newest event or at a number has to ask the hub how far the partition goes. The shared cases (<see cref="LiveCaseTests"/>) show what
/// comes out. These tests show the rest: where the receiver opens, a question without an answer, a program that gives up, and a break before the first event.
/// </summary>
public sealed class StartByQuestionTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();

    private HubReader Reader(Start start) => Reader(start, _question);

    private HubReader Reader(Start start, IHubQuestion question, IHubConnector? hub = null, TimeSpan? limit = null) =>
        new(
            new HubAccess(hub ?? _hub, _strategy, limit, new StorageMemory(), _clock, question),
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            start,
            LiveMessages.MostEntries,
            s_answerTime
        );

    private static byte[] Annotations(long number, Action<byte[][]>? change = null)
    {
        byte[][] own = LiveMessages.HubsOwn(number);
        change?.Invoke(own);
        return Section(0x72, LongMap(own));
    }

    private static ReadOnlyMemory<byte> Message(long number, Action<byte[][]>? change = null) =>
        (byte[])[.. Annotations(number, change), .. Section(0x75, Binary(1, 2, 3))];

    /// <summary>One that cannot be read, and says which event it is: it has the annotations twice.</summary>
    private static ReadOnlyMemory<byte> Unreadable(long number) =>
        (byte[])[.. Annotations(number), .. Message(number).Span];

    private static void WithoutNumber(byte[][] own) => own[1] = Text("x");

    private static void WithoutOffset(byte[][] own) => own[3] = Text("");

    private static void WithoutTime(byte[][] own) => own[5] = Text("x");

    private static void AnHourLater(byte[][] own) => own[5] = LiveMessages.Timestamp(LiveMessages.Time + 3_600_000);

    private void HubSays(long oldest, long newest) =>
        _question.Answer(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time)))
        );

    private void HubSaysNever() => _question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(null)));

    private void HubFails(QuestionFailure why, RequestEnd? token = null) =>
        _question.Answer(new RangeReply(QuestionWay.Https, why) { Token = token });

    /// <summary>The time for the answer is over, and this came of the last try before that.</summary>
    private static LiveFailure TimeIsOver(QuestionFailure last) =>
        LiveFailure.Of(new RangeReply(QuestionWay.Https, QuestionFailure.GivenUp) { LastFailure = last });

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

    private static Task ShouldGiveAsync(HubReader reader, params long[] numbers) =>
        ShouldGiveAsync(reader, ReadAsync(reader), numbers);

    private static async Task ShouldGiveAsync(HubReader reader, Task<PartitionItem> reading, params long[] numbers)
    {
        (await reading).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static async Task ShouldReportAsync(HubReader reader, Task<PartitionItem> reading, Gap gap)
    {
        (await reading).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    /// <summary>The read ends with this, and leaves nothing open.</summary>
    private async Task ShouldFailAsync(HubReader reader, Task<PartitionItem> reading, LiveFailure failure)
    {
        (await reading).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(failure);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
    }

    /// <summary>Begins to read, and gives it up once this is so.</summary>
    private static async Task GiveUpAsync(HubReader reader, Func<bool> isThere)
    {
        using CancellationTokenSource stop = new();
        Task<PartitionItem> reading = reader.ReadAsync(stop.Token).AsTask();
        await UntilAsync(isThere);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(reading));
    }

    /// <summary>A read at the number 7 whose first event is 9. The hub has been asked whether 7 has gone, and has not answered yet.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> AskedAgainAsync()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 5);
        _hub.Give(Message(9));
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _question.Asked == 2);
        return (reader, reading);
    }

    /// <summary>A read at the number 7. The hub has not said yet how far the partition goes.</summary>
    private (HubReader Reader, Task<PartitionItem> Reading) AskedFirst()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        return (reader, ReadAsync(reader));
    }

    private static Gap Gone(long requested, long next) =>
        new(GapReason.StartUnavailable, LastKnown: null, new EventPosition(next, s_time), Requested: requested);

    /// <summary>Another try can help after these.</summary>
    private static readonly QuestionFailure[] s_passing =
    [
        QuestionFailure.NoConnection,
        QuestionFailure.BrokenOff,
        QuestionFailure.Busy,
        QuestionFailure.InternalError,
        QuestionFailure.InvalidAnswer,
    ];

    public static TheoryData<string> PassingFailures() => [.. s_passing.Select(static why => why.ToString())];

    public static TheoryData<string> LastingFailures() =>
        [
            .. Enum.GetValues<QuestionFailure>()
                .Except([.. s_passing, QuestionFailure.GivenUp])
                .Select(static why => why.ToString()),
        ];

    /// <summary>The next try is due then, if the one before has just begun.</summary>
    private TimeSpan NextTry => TimeSpan.FromTicks(_clock.GetTimestamp()) + RepeatedQuestion.Between;

    /// <summary>The reader waits before it asks again. That time passes now, and the question goes out.</summary>
    private async Task ShouldAskAgainAsync()
    {
        int asked = _question.Asked;
        TimeSpan due = NextTry;
        await UntilAsync(() => _clock.WaitsFor(due));
        _question.Asked.ShouldBe(asked);
        _clock.Advance(RepeatedQuestion.Between);
        await UntilAsync(() => _question.Asked == asked + 1);
    }

    /// <summary>The caller gives up the question that has to reach 9. The look for the place goes on with the same one, and takes no answer that ends with 8.</summary>
    [Fact]
    public async Task Check_AfterAQuestionThatWasGivenUp_StillNeedsTheNumber()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> asking = reader.AskAsync(own: 9, reach: 9, stop.Token).AsTask();
        await UntilAsync(() => _question.Asked == 1);
        await stop.CancelAsync();
        (await SoonAsync(asking)).Outcome.ShouldBe(PlaceOutcome.NoAnswer);

        Task<PlaceCheck> checking = reader.CheckAsync(Cancel).AsTask();
        _question.Asked.ShouldBe(1);
        int waiting = _clock.Waiting;
        HubSays(1, 8);
        await UntilAsync(() => _clock.Waiting > waiting);
        _clock.Advance(RepeatedQuestion.Between);
        await UntilAsync(() => _question.Asked == 2);
        HubSays(1, 9);
        (await SoonAsync(checking)).Outcome.ShouldBe(PlaceOutcome.Passed);
        reader.Range.ShouldNotBeNull().NewestNumber.ShouldBe(9);
        reader.HasNamedOneBefore(9).ShouldBeTrue(); // Event 8 is part of a read from 7 on.
        reader.Close();
    }

    /// <summary>
    /// The next reader of the same read gets the greatest numbers, also those that this one was given. What counts from the start on belongs to the start, and stays here.
    /// </summary>
    [Fact]
    public async Task Named_AfterAnAnswer_HasTheGreatestNumbersOnly()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        reader.Remember(new ShownNumbers(Newest: 11, Oldest: 2));
        HubSays(3, 9);

        (await SoonAsync(reader.AskAsync(own: 9, reach: 9, Cancel).AsTask())).Outcome.ShouldBe(PlaceOutcome.Passed);

        reader.HasNamedOneBefore(10).ShouldBeTrue();
        reader.Named.ShouldBe(new ShownNumbers(Newest: 11, Oldest: 3));
        reader.Close();
    }

    [Fact]
    public async Task Ask_AfterAFailure_SaysTheSameWithoutAsking()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubFails(QuestionFailure.NoToken);
        PlaceCheck first = await SoonAsync(reader.AskAsync(own: 9, reach: 9, Cancel).AsTask());
        first.Outcome.ShouldBe(PlaceOutcome.Failed);

        (await SoonAsync(reader.AskAsync(own: 9, reach: 9, Cancel).AsTask())).ShouldBe(first);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>A reader that has ended asks nobody, and neither does one whose start needs no question.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ask_WithNothingToAsk_AsksNobody(bool hasEnded)
    {
        HubReader reader = Reader(hasEnded ? new Start.AtNumber(7) : new Start.Earliest());
        if (hasEnded)
        {
            reader.Close();
        }

        (await SoonAsync(reader.AskAsync(own: 9, reach: 9, Cancel).AsTask())).ShouldBe(default);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    [Fact]
    public async Task Read_AtTheNewest_AsksAboutItsOwnPartitionOnce()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(6), Message(7));

        await ShouldGiveAsync(reader, 6, 7);

        _question.Asked.ShouldBe(1);
        _question.Last.ShouldBe(new RangeQuestion("example.servicebus.windows.net", "hub", "$Default", "0"));
    }

    /// <summary>
    /// The hub refuses a number that it has not given yet. Behind the newest event, the read opens at that one, which then shows that the numbers are still the same. Null
    /// is a start at the newest event.
    /// </summary>
    [Theory]
    [InlineData(null, "at 5")]
    [InlineData(0L, "at the beginning")]
    [InlineData(1L, "after 0")]
    [InlineData(3L, "after 2")]
    [InlineData(5L, "after 4")]
    [InlineData(6L, "at 5")]
    [InlineData(7L, "at 5")]
    [InlineData(long.MaxValue, "at 5")]
    public async Task Check_TheHubGoesFromOneToFive_OpensHere(long? number, string place)
    {
        HubReader reader = Reader(number is { } first ? new Start.AtNumber(first) : new Start.Newest());
        HubSays(1, 5);

        (await reader.CheckAsync(Cancel)).Outcome.ShouldBe(PlaceOutcome.Passed);

        HubPlace opened = _hub.Places.ShouldHaveSingleItem();
        opened.ShouldBe(
            place switch
            {
                "at the beginning" => HubPlace.Beginning,
                "at 5" => HubPlace.At(5),
                _ => HubPlace.After(number.GetValueOrDefault() - 1),
            }
        );
        reader.Close();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_APartitionThatNeverHadAnEvent_OpensAtItsBeginning(bool isNewest)
    {
        HubReader reader = Reader(isNewest ? new Start.Newest() : new Start.AtNumber(2));
        HubSaysNever();
        _hub.Give(Message(0), Message(1));
        _hub.Give(Message(2));

        if (isNewest)
        {
            await ShouldGiveAsync(reader, 0, 1);
        }
        await ShouldGiveAsync(reader, 2);

        _hub.Places.ShouldBe([HubPlace.Beginning]);
        _question.Asked.ShouldBe(1);
    }

    [Fact]
    public void Constructor_ANegativeNumber_IsRefused() =>
        Should.Throw<ArgumentOutOfRangeException>(() => Reader(new Start.AtNumber(-1))).ParamName.ShouldBe("start");

    /// <summary>The time for the answer begins with the first call, and not with the reader.</summary>
    [Fact]
    public async Task Read_NoAnswerToTheFirstQuestion_EndsAfterTheAnswerTime()
    {
        HubReader reader = Reader(new Start.Newest());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _question.Asked == 1);

        _clock.Advance(s_answerTime - s_tick);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(s_tick);

        await ShouldFailAsync(reader, reading, LiveFailure.Of(QuestionFailure.GivenUp, token: null));
        _hub.Openings.ShouldBe(0);
    }

    /// <summary>The time begins anew with the second question. The event that was in hand is not given out: nobody knows whether some are missing before it.</summary>
    [Fact]
    public async Task Read_NoAnswerToTheSecondQuestion_EndsWithoutTheEvent()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 5);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 1);
        _clock.Advance(TimeSpan.FromSeconds(4));
        _hub.Give(Message(9));
        await UntilAsync(() => _question.Asked == 2);

        _clock.Advance(s_answerTime - s_tick);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(s_tick);

        await ShouldFailAsync(reader, reading, LiveFailure.Of(QuestionFailure.GivenUp, token: null));
        reader.Events.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(LastingFailures))]
    public async Task Read_TheFirstQuestionFailsForGood_EndsWithTheReason(string failure)
    {
        QuestionFailure why = Enum.Parse<QuestionFailure>(failure);
        HubReader reader = Reader(new Start.AtNumber(7));
        HubFails(why);

        await ShouldFailAsync(reader, ReadAsync(reader), LiveFailure.Of(why, token: null));

        (_question.Asked, _hub.Openings).ShouldBe((1, 0));
    }

    [Theory]
    [MemberData(nameof(LastingFailures))]
    public async Task Read_TheSecondQuestionFailsForGood_EndsWithTheReason(string failure)
    {
        QuestionFailure why = Enum.Parse<QuestionFailure>(failure);
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        HubFails(why);

        await ShouldFailAsync(reader, reading, LiveFailure.Of(why, token: null));

        _question.Asked.ShouldBe(2);
        reader.Events.ShouldBeEmpty();
    }

    /// <summary>When a read of the hub alone ends at its first event.</summary>
    public enum Ending
    {
        TheStrategyThrowsAtTheEvent,
        TheStrategyThrowsAtTheQuestion,
        NoMemoryForTheQuestion,
        TheQuestionIsRefused,
        NoAnswerInTime,
    }

    /// <summary>
    /// The hub's first answer has named 8 as its newest event, and the read starts at 7, or at the time of both. Then the first event is 9. So 8 is gone, whatever ends the read there, and a restart wouldn't know of it any more
    /// (decision 0200, point 5).
    /// </summary>
    [Theory]
    [InlineData(false, Ending.TheStrategyThrowsAtTheEvent)]
    [InlineData(true, Ending.TheStrategyThrowsAtTheEvent)]
    [InlineData(false, Ending.TheStrategyThrowsAtTheQuestion)]
    [InlineData(true, Ending.TheStrategyThrowsAtTheQuestion)]
    [InlineData(false, Ending.NoMemoryForTheQuestion)]
    [InlineData(true, Ending.NoMemoryForTheQuestion)]
    [InlineData(false, Ending.TheQuestionIsRefused)]
    [InlineData(true, Ending.TheQuestionIsRefused)]
    [InlineData(false, Ending.NoAnswerInTime)]
    [InlineData(true, Ending.NoAnswerInTime)]
    public async Task Read_TheFirstAnswerHasNamedAnEventThatIsGone_SaysSoBeforeTheEnd(bool isAtATime, Ending how)
    {
        HubReader reader = Reader(isAtATime ? new Start.AtTime(s_time) : new Start.AtNumber(7));
        HubSays(1, 8);
        if (how is Ending.TheStrategyThrowsAtTheEvent)
        {
            _strategy.ThrowsIn = "Ended";
        }
        _hub.Give(Message(9));
        Task<PartitionItem> reading = ReadAsync(reader);
        LiveFailure? wanted = null;
        if (how is not Ending.TheStrategyThrowsAtTheEvent)
        {
            await UntilAsync(() => _question.Asked == 2 || reading.IsCompleted);
            RangeReply? reply = how switch
            {
                Ending.TheStrategyThrowsAtTheQuestion => SilenceTests.EndsTheRead("the strategy throws"),
                Ending.NoMemoryForTheQuestion => SilenceTests.EndsTheRead("no memory"),
                Ending.TheQuestionIsRefused => new RangeReply(QuestionWay.Https, QuestionFailure.NoToken),
                _ => null,
            };
            if (reply is null)
            {
                _clock.Advance(s_answerTime);
            }
            else
            {
                _question.Answer(reply);
            }
            wanted = reply is null ? LiveFailure.Of(QuestionFailure.GivenUp, token: null) : LiveFailure.Of(reply);
        }

        (await reading).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        (reader.Gap.Reason, reader.Gap.LastKnown, reader.Gap.NextFound).ShouldBe(
            (GapReason.StartUnavailable, null, new EventPosition(9, s_time))
        );
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
        if (wanted is null)
        {
            reader.Failure.ShouldNotBeNull().Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        }
        else
        {
            reader.Failure.ShouldBe(wanted);
        }
    }

    [Theory]
    [MemberData(nameof(PassingFailures))]
    public async Task Read_TheFirstQuestionFailsOnce_IsAskedAgain(string failure)
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubFails(Enum.Parse<QuestionFailure>(failure));
        Task<PartitionItem> reading = ReadAsync(reader);

        await ShouldAskAgainAsync();
        _hub.Openings.ShouldBe(0);
        HubSays(1, 7);
        _hub.Give(Message(7));

        await ShouldGiveAsync(reader, reading, 7);
        reader.Close();
    }

    [Theory]
    [InlineData("the newest event")]
    [InlineData("a time")]
    public async Task Read_TheFirstQuestionFailsOnceAtAnotherStart_IsAskedAgain(string at)
    {
        HubReader reader = Reader(at is "a time" ? new Start.AtTime(s_time) : new Start.Newest());
        HubFails(QuestionFailure.Busy);
        Task<PartitionItem> reading = ReadAsync(reader);

        await ShouldAskAgainAsync();
        _hub.Openings.ShouldBe(0);
        HubSaysNever();
        _hub.Give(Message(0));

        await ShouldGiveAsync(reader, reading, 0);
        reader.Close();
    }

    /// <summary>The hub is busy for eight seconds. The read has five for its connection, and those begin with the first opening (decision 0176, point 1).</summary>
    [Fact]
    public async Task Read_TheFirstQuestionTakesLongerThanTheLimit_StillOpensTheHub()
    {
        HubReader reader = Reader(new Start.AtNumber(7), _question, limit: TimeSpan.FromSeconds(5));
        Task<PartitionItem> reading = ReadAsync(reader);
        for (int tries = 0; tries < 8; tries++)
        {
            HubFails(QuestionFailure.Busy);
            await ShouldAskAgainAsync();
        }

        HubSays(1, 7);
        _hub.Give(Message(7));

        await ShouldGiveAsync(reader, reading, 7);
        reader.Close();
    }

    [Theory]
    [MemberData(nameof(PassingFailures))]
    public async Task Read_TheSecondQuestionFailsOnce_IsAskedAgain(string failure)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        HubFails(Enum.Parse<QuestionFailure>(failure));

        await ShouldAskAgainAsync();
        HubSays(1, 9);

        await ShouldGiveAsync(reader, reading, 9);
        reader.Close();
    }

    /// <summary>All tries of one question have one answer time together. The error says also what came of the last one (decision 0110, point 20).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AQuestionFailsAgainAndAgain_EndsAfterTheAnswerTime(bool isFirst)
    {
        (HubReader reader, Task<PartitionItem> reading) = isFirst ? AskedFirst() : await AskedAgainAsync();
        await UntilAsync(() => _question.Asked == (isFirst ? 1 : 2));
        for (TimeSpan left = s_answerTime; left > RepeatedQuestion.Between; left -= RepeatedQuestion.Between)
        {
            // The last one is another failure than those before it.
            HubFails(left > 2 * RepeatedQuestion.Between ? QuestionFailure.Busy : QuestionFailure.BrokenOff);
            await ShouldAskAgainAsync();
        }
        reading.IsCompleted.ShouldBeFalse();
        _clock.Advance(RepeatedQuestion.Between);

        await ShouldFailAsync(reader, reading, TimeIsOver(QuestionFailure.BrokenOff));
        reader.Failure.ShouldNotBeNull().LastQuestionFailure.ShouldBe(QuestionFailure.BrokenOff);
        reader.Events.ShouldBeEmpty();
    }

    /// <summary>
    /// The time ends while the reader waits before the next try. What came last was an answer from before the event in hand. The first try took longer than a second, so the next one
    /// follows at once.
    /// </summary>
    [Fact]
    public async Task Read_TheTimeIsOverAfterAnAnswerThatIsTooOld_SaysSo()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        TimeSpan late = TimeSpan.FromSeconds(1.5);
        _clock.Advance(late);
        HubFails(QuestionFailure.Busy);
        await UntilAsync(() => _clock.WaitsFor(late));
        _clock.Advance(TimeSpan.Zero); // This clock runs a timer only when it moves, also one that is due already.
        await UntilAsync(() => _question.Asked == 3);
        for (int tries = 0; tries < 8; tries++)
        {
            HubFails(QuestionFailure.Busy);
            await ShouldAskAgainAsync();
        }
        TimeSpan due = NextTry;
        HubSays(1, 6);
        await UntilAsync(() => _clock.WaitsFor(due));
        reading.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(0.5));

        await ShouldFailAsync(reader, reading, TimeIsOver(QuestionFailure.InvalidAnswer));
        reader.Failure.ShouldNotBeNull().LastQuestionFailure.ShouldBe(QuestionFailure.InvalidAnswer);
        reader.Events.ShouldBeEmpty();
    }

    /// <summary>
    /// An answer from before the event in hand can't say what was removed before it, so the hub is asked again. Null: the partition never had an event. What such an answer has named
    /// was there all the same: here that is event 8, and the receiver has gone past it (decision 0164, point 8).
    /// </summary>
    [Theory]
    [InlineData(null, 0, false)]
    [InlineData(6L, 1, false)]
    [InlineData(8L, 1, true)]
    [InlineData(8L, 8, true)]
    public async Task Read_ASecondAnswerThatDoesNotReachTheEvent_CountsAsNone(long? newest, long oldest, bool isGap)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        if (newest is { } last)
        {
            HubSays(oldest, last);
        }
        else
        {
            HubSaysNever();
        }

        await ShouldAskAgainAsync();
        HubSays(1, 9);

        if (isGap)
        {
            await ShouldReportAsync(reader, reading, Gone(requested: 7, next: 9));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 9);
        reader.Close();
    }

    /// <summary>The first answer named 12. One that names 10 is older than that, though it reaches the event in hand.</summary>
    [Fact]
    public async Task Read_ASecondAnswerThatNamesLessThanTheFirst_CountsAsNone()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 12);
        _hub.Give(Message(9));
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _question.Asked == 2);
        HubSays(1, 10);

        await ShouldAskAgainAsync();
        HubSays(7, 12);

        await ShouldReportAsync(reader, reading, Gone(requested: 7, next: 9));
        await ShouldGiveAsync(reader, 9);
        reader.Close();
    }

    /// <summary>The program's own exception must not pass for a missing token (decision 0093, point 21).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheStrategyThrowsForTheToken_KeepsItsException(bool isFirst)
    {
        RequestEnd token = new(
            RequestEndReason.StrategyThrew,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null,
            new InvalidOperationException("the program's mistake")
        );
        (HubReader reader, Task<PartitionItem> reading) = isFirst
            ? (Reader(new Start.Newest()), Task.FromResult(PartitionItem.End))
            : await AskedAgainAsync();
        HubFails(QuestionFailure.NoToken, token);

        await ShouldFailAsync(
            reader,
            isFirst ? ReadAsync(reader) : reading,
            LiveFailure.Of(QuestionFailure.NoToken, token)
        );
        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Question.ShouldBe(QuestionFailure.NoToken);
        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(token.Exception);
    }

    /// <summary>The question belongs to the read. A program that gives its waits up neither ends it nor gives it more time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AProgramThatGivesUpDuringTheFirstQuestion_AsksOnce(bool isAnswered)
    {
        HubReader reader = Reader(new Start.Newest());
        await GiveUpAsync(reader, () => _question.Asked == 1);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(5));
        await GiveUpAsync(reader, static () => true);

        if (isAnswered)
        {
            HubSays(1, 5);
            _hub.Give(Message(6));
            await ShouldGiveAsync(reader, 6);
        }
        else
        {
            Task<PartitionItem> reading = ReadAsync(reader);
            _clock.Advance(TimeSpan.FromSeconds(5));
            await ShouldFailAsync(reader, reading, LiveFailure.Of(QuestionFailure.GivenUp, token: null));
        }
        _question.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task Read_AProgramThatGivesUpDuringTheOpening_DoesNotAskAgain()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.IsSilent = true;
        await GiveUpAsync(reader, () => _hub.Openings == 1);

        _hub.Speak();
        _hub.Give(Message(6));

        await ShouldGiveAsync(reader, 6);
        (_question.Asked, _hub.Openings).ShouldBe((1, 1));
    }

    /// <summary>The event in hand stays there, and comes out once.</summary>
    [Fact]
    public async Task Read_AProgramThatGivesUpDuringTheSecondQuestion_LosesNothing()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 5);
        _hub.Give(Message(6), Message(9), Message(10));
        await GiveUpAsync(reader, () => _question.Asked == 2);
        await GiveUpAsync(reader, static () => true);
        HubSays(8, 10);

        await ShouldReportAsync(reader, ReadAsync(reader), Gone(7, next: 9));
        await ShouldGiveAsync(reader, 9, 10);

        _question.Asked.ShouldBe(2);
        _hub.Openings.ShouldBe(1);
    }

    /// <summary>The receiver ends while the hub is asked. The event is in hand by then, so the read goes on behind it.</summary>
    [Fact]
    public async Task Read_ABreakDuringTheSecondQuestion_NeitherLosesNorRepeatsTheEvent()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        _hub.End(s_broken);
        _hub.Give(Message(9), Message(10));
        HubSays(8, 10);

        await ShouldReportAsync(reader, reading, Gone(7, next: 9));
        await ShouldGiveAsync(reader, 9);
        await ShouldGiveAsync(reader, 10);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(9)]);
        _question.Asked.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Close_DuringAQuestion_EndsIt(bool isFirst)
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        if (!isFirst)
        {
            HubSays(1, 5);
            _hub.Give(Message(9));
        }
        await GiveUpAsync(reader, () => _question.Asked == (isFirst ? 1 : 2));

        reader.Close();
        reader.Close();

        _question.Stop.IsCancellationRequested.ShouldBeTrue();
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
    }

    /// <summary>It is no part of the read (ITEM-19). So whatever else is wrong with it counts for nothing, and its time does not count for the merge time.</summary>
    [Theory]
    [InlineData("unreadable")]
    [InlineData("an hour later")]
    [InlineData("without a time")]
    [InlineData("without an offset")]
    public async Task Read_AMessageBeforeTheNumber_IsPassedOver(string what)
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 5);
        _hub.Give(
            what switch
            {
                "unreadable" => Unreadable(6),
                "an hour later" => Message(6, AnHourLater),
                "without a time" => Message(6, WithoutTime),
                _ => Message(6, WithoutOffset),
            },
            Message(7)
        );

        await ShouldGiveAsync(reader, 7);

        reader.Events[0].MergeTime.ShouldBe(s_time);
        _question.Asked.ShouldBe(1);
    }

    [Fact]
    public async Task Read_AMessageBeforeTheNumberWithoutItsOwn_EndsTheRead()
    {
        HubReader reader = Reader(new Start.AtNumber(8));
        HubSays(1, 5);
        _hub.Give(Message(6), Message(7, WithoutNumber), Message(8));

        await ShouldFailAsync(
            reader,
            ReadAsync(reader),
            LiveFailure.Of(new LiveError(LiveFault.SequenceNumberUnusable, SequenceNumber: null, s_time))
        );
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(7, 6)]
    public async Task Read_NumbersBeforeTheStartThatDoNotRise_EndTheRead(long first, long second)
    {
        HubReader reader = Reader(new Start.AtNumber(9));
        HubSays(1, 5);
        _hub.Give(Message(first));
        _hub.Give(Message(second), Message(9));

        await ShouldFailAsync(
            reader,
            ReadAsync(reader),
            LiveFailure.Of(new LiveError(LiveFault.SequenceNumberNotRising, second, s_time))
        );
    }

    /// <summary>The newest event has been, so neither it nor one before it is part of the read.</summary>
    [Fact]
    public async Task Read_AtTheNewestAndTheHubGivesThatEvent_PassesOverIt()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(5), Message(6));

        await ShouldGiveAsync(reader, 6);
    }

    /// <summary>
    /// Events that come behind the newest one, and go again before the first one is there. The receiver may have been open all the time, or not yet, or it may have broken.
    /// Null: the partition had never had an event.
    /// </summary>
    [Theory]
    [InlineData(5L, "open")]
    [InlineData(5L, "not yet open")]
    [InlineData(5L, "broken")]
    [InlineData(null, "open")]
    [InlineData(null, "not yet open")]
    [InlineData(null, "broken")]
    public async Task Read_AtTheNewestAndEventsGoBeforeTheFirst_ReportsThem(long? newest, string receiver)
    {
        HubReader reader = Reader(new Start.Newest());
        if (newest is { } last)
        {
            HubSays(1, last);
        }
        else
        {
            HubSaysNever();
        }
        if (receiver is "not yet open")
        {
            _hub.Next.Enqueue(s_broken with { Step = HubStep.OpeningLink });
        }
        else if (receiver is "broken")
        {
            _hub.End(s_broken);
        }
        _hub.Give(Message(9), Message(10));
        HubSays(9, 10);

        await ShouldReportAsync(reader, ReadAsync(reader), Gone(newest + 1 ?? 0, next: 9));
        await ShouldGiveAsync(reader, 9, 10);

        _hub.Places.Distinct().ShouldBe([newest is { } known ? HubPlace.At(known) : HubPlace.Beginning]);
        _hub.Places.Count.ShouldBe(receiver is "open" ? 1 : 2);
    }

    /// <summary>The first answer shows already that the start has gone. A second one with a lower oldest number lags behind, and hides nothing.</summary>
    [Fact]
    public async Task Read_TheOldestNumberGoesBack_StillReportsTheGap()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(8, 9);
        _hub.Give(Message(9));
        HubSays(6, 9);

        await ShouldReportAsync(reader, ReadAsync(reader), Gone(7, next: 9));
        await ShouldGiveAsync(reader, 9);
        _question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The first answer names an event of the read, and the receiver goes past it. So it has gone, even if the oldest number of the second answer lags behind. An event before
    /// the start is no part of the read, and the first event itself has come.
    /// </summary>
    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public async Task Read_TheReceiverGoesPastTheNewestEvent_ReportsAGap(long newest, bool isGap)
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, newest);
        _hub.Give(Message(9));
        HubSays(1, 9);

        if (isGap)
        {
            await ShouldReportAsync(reader, ReadAsync(reader), Gone(7, next: 9));
        }
        await ShouldGiveAsync(reader, 9);
    }

    /// <summary>
    /// The hub was made again, or has lost events, and its numbers have come past the newest one since. Its next event would look like the first one of the read. So the event
    /// under the newest number has to have the same time. Its offset says nothing: over HTTPS, the hub can write another one. In the third row, the first receiver breaks before it.
    /// </summary>
    [Theory]
    [InlineData(null, "another time")]
    [InlineData(8L, "another time")]
    [InlineData(null, "another time after a break")]
    [InlineData(null, "another offset")]
    [InlineData(8L, "another offset")]
    public async Task Read_AnotherEventUnderTheNewestNumber_EndsTheRead(long? number, string what)
    {
        HubReader reader = Reader(number is { } first ? new Start.AtNumber(first) : new Start.Newest());
        HubSays(1, 5);
        if (what is "another time after a break")
        {
            _hub.End(s_broken);
        }
        bool isAnother = what is not "another offset";
        _hub.Give(
            Message(5, isAnother ? AnHourLater : static own => own[3] = Text("101")),
            Message(6),
            Message(7),
            Message(8)
        );

        if (isAnother)
        {
            await ShouldReportAsync(
                reader,
                ReadAsync(reader),
                new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
            );
            await ShouldFailAsync(
                reader,
                ReadAsync(reader),
                LiveFailure.Of(
                    new Mismatch(
                        new Reference(new EventPosition(5, s_time), Offset),
                        new Reference(new EventPosition(5, s_time + TimeSpan.FromHours(1)), Offset)
                    )
                )
            );
        }
        else
        {
            await ShouldGiveAsync(reader, number is null ? [6, 7, 8] : [8]);
        }
    }

    /// <summary>
    /// The newest event comes back with something wrong with it. Its time is what counts: another one shows another history, also without an offset (decision 0182). Without a time, nobody can tell whether it is
    /// the same event.
    /// </summary>
    [Theory]
    [InlineData("unreadable", null)]
    [InlineData("without an offset", null)]
    [InlineData("without a time", nameof(LiveFault.EnqueuedTimeUnusable))]
    [InlineData("without an offset, an hour later", nameof(Mismatch))]
    [InlineData("without an offset, an hour earlier", nameof(Mismatch))]
    public async Task Read_TheNewestEventIsFaulty_CountsByItsTime(string what, string? fault)
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        TimeSpan later = TimeSpan.FromHours(what.EndsWith("earlier", StringComparison.Ordinal) ? -1 : 1);
        _hub.Give(
            what switch
            {
                "unreadable" => Unreadable(5),
                "without an offset" => Message(5, WithoutOffset),
                "without a time" => Message(5, WithoutTime),
                _ => Message(5, own =>
                    (own[3], own[5]) = (
                        Text(""),
                        LiveMessages.Timestamp(LiveMessages.Time + (long)later.TotalMilliseconds)
                    )
                ),
            },
            Message(6)
        );

        if (fault is null)
        {
            await ShouldGiveAsync(reader, 6);
            return;
        }
        if (fault is nameof(Mismatch))
        {
            await ShouldReportAsync(
                reader,
                ReadAsync(reader),
                new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
            );
            Mismatch differ = new(
                new Reference(new EventPosition(5, s_time), Offset),
                new Reference(new EventPosition(5, s_time + later), "")
            );
            await ShouldFailAsync(reader, ReadAsync(reader), LiveFailure.Of(differ));
            return;
        }
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
        (reader.Failure?.Error?.Fault).ShouldBe(Enum.Parse<LiveFault>(fault));
    }

    /// <summary>After the newest event has come back, the rule still holds: the first event of the read is the one that counts.</summary>
    [Fact]
    public async Task Read_EventsGoBehindTheNewestThatCameBack_AreReported()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(5));
        _hub.End(s_broken);
        _hub.Give(Message(7));
        HubSays(7, 7);

        await ShouldReportAsync(reader, ReadAsync(reader), Gone(6, next: 7));
        await ShouldGiveAsync(reader, 7);
    }

    /// <summary>The newest event has gone, and nothing has come since. An open receiver says nothing then, and nobody waits for that event.</summary>
    [Fact]
    public async Task Read_AtTheNewestOnAQuietPartition_WaitsWithoutALimit()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.End(s_broken);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 2);
        _clock.Advance(TimeSpan.FromMinutes(1));
        // The receiver has been open for long enough now, and that is all that the reader takes from it.
        await UntilAsync(() => _strategy.Heard.Any(IsAnswered) && _hub.Calls == 3);
        _clock.Advance(TimeSpan.FromMinutes(10));
        reading.IsCompleted.ShouldBeFalse();
        _hub.Openings.ShouldBe(2);

        _hub.Give(Message(6));

        await ShouldGiveAsync(reader, reading, 6);
    }

    /// <summary>
    /// The hub gives the known event each time, and then the connection breaks. That is no repair: the tries go on counting, and end. The first event of the read is one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_WhatIsPassedOver_IsNoSignOfARepair(bool hasNew)
    {
        _strategy.Most = 3;
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        for (int n = 0; n < 3; n++)
        {
            _hub.Give(Message(5));
            _hub.End(s_broken);
        }
        if (hasNew)
        {
            _strategy.Most = 4;
            _hub.Give(Message(5), Message(6));
            await ShouldGiveAsync(reader, 6);
            _strategy.Heard.Count(IsAnswered).ShouldBe(1);
            return;
        }

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Ending.ShouldBe(s_broken);
        failure.Tries.ShouldNotBeNull().Tries.ShouldBe(3);
        _strategy.Heard.Count(IsAnswered).ShouldBe(0);
        _hub.Openings.ShouldBe(3);
    }

    private static bool IsAnswered(string heard) => heard is "Answered";

    /// <summary>The first event can't be read, and the connection breaks before a sound one has come. What was passed over must not come back then.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(7L)]
    public async Task Read_ABreakBehindAnUnreadableFirstEvent_GoesOnBehindIt(long? number)
    {
        HubReader reader = Reader(number is { } start ? new Start.AtNumber(start) : new Start.Newest());
        HubSays(1, 5);
        long first = number ?? 6;
        _hub.Give(Message(5), Unreadable(first));
        _hub.End(s_broken);
        _hub.Give(Unreadable(first), Message(first + 1));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        reader.Gap.ShouldBe(
            new Gap(
                GapReason.EventUnreadable,
                LastKnown: null,
                NextFound: null,
                UnreadableEvent: new EventPosition(first, s_time)
            )
        );
        await ShouldGiveAsync(reader, first + 1);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(first)]);
    }

    /// <summary>
    /// The start names no event, only a number, or none at all. Its first two events can't be read. So the hub is opened at the second one after the break, and a lower one would be a
    /// fault (decision 0171).
    /// </summary>
    [Theory]
    [InlineData(6L)]
    [InlineData(null)]
    public async Task Read_ABreakBehindTwoUnreadableEvents_OpensAtTheSecond(long? number)
    {
        HubReader reader = Reader(number is { } its ? new Start.AtNumber(its) : new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(5), Unreadable(6), Unreadable(7));
        _hub.End(s_broken);
        _hub.Give(Unreadable(7), Message(8));
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);

        await ShouldGiveAsync(reader, 8);

        _hub.Openings.ShouldBe(2);
        _hub.Asked.ShouldBe(HubPlace.At(7));
        reader.Close();
    }

    /// <summary>The program's strategy throws as it hears of the repair. That ends the read, as behind any other event.</summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtTheFirstEvent_EndsTheRead()
    {
        _strategy.ThrowsIn = "Ended";
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(6));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        reader.Failure.ShouldNotBeNull().Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
    }

    /// <summary>No number comes behind the highest one.</summary>
    [Fact]
    public async Task Read_AtTheNewestWithTheHighestNumber_EndsAtOnce()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, long.MaxValue);

        await ShouldFailAsync(reader, ReadAsync(reader), LiveFailure.Of(QuestionFailure.InvalidAnswer, token: null));

        _hub.Openings.ShouldBe(0);
    }

    /// <summary>The next number can be in a hole. Then nothing is missing.</summary>
    [Fact]
    public async Task Read_AtTheNewestAndTheNextNumberIsLeftOut_GivesTheEvent()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.Give(Message(7));
        HubSays(5, 7);

        await ShouldGiveAsync(reader, 7);
    }

    /// <summary>The program has had no event. If the newest one comes back, it is passed over, and if it has gone, nobody waits for it.</summary>
    [Fact]
    public async Task Read_AtTheNewestWithABreakBeforeTheFirstEvent_GoesOnBehindTheNewest()
    {
        HubReader reader = Reader(new Start.Newest());
        HubSays(1, 5);
        _hub.End(s_broken);
        _hub.Give(Message(5), Message(6));

        await ShouldGiveAsync(reader, 6);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        _question.Asked.ShouldBe(1);
    }

    /// <summary>What was passed over can come again behind the break, and is passed over again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ABreakBeforeTheFirstEvent_OpensAtTheSamePlace(bool hadEvents)
    {
        HubReader reader = Reader(new Start.AtNumber(9));
        if (hadEvents)
        {
            HubSays(1, 5);
        }
        else
        {
            HubSaysNever();
        }
        _hub.Give(Message(7), Message(8));
        _hub.End(s_broken);
        _hub.Give(Message(7), Message(9));

        await ShouldGiveAsync(reader, 9);

        HubPlace place = hadEvents ? HubPlace.At(5) : HubPlace.Beginning;
        _hub.Places.ShouldBe([place, place]);
        _question.Asked.ShouldBe(1);
    }

    /// <summary>Events that go during the break are missing too. The second answer comes behind it, so it knows of them.</summary>
    [Fact]
    public async Task Read_EventsThatGoDuringABreak_AreReported()
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(1, 5);
        _hub.End(s_broken);
        _hub.Give(Message(9));
        HubSays(9, 9);

        await ShouldReportAsync(reader, ReadAsync(reader), Gone(7, next: 9));
        await ShouldGiveAsync(reader, 9);
    }

    /// <summary>
    /// The oldest number says it. If it is the start's own number, the answer is a step behind: the receiver has just gone past that one, so it can't be there any more.
    /// </summary>
    [Theory]
    [InlineData(6, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    public async Task Read_AGreaterNumberFirst_ReportsAGapOnlyIfTheStartHasGone(long oldest, bool hasGone)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAgainAsync();
        HubSays(oldest, 9);

        if (hasGone)
        {
            await ShouldReportAsync(reader, reading, Gone(7, next: 9));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 9);
        _hub.Give(Message(10));
        await ShouldGiveAsync(reader, 10);

        _question.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The layer for faults stands between the reader and the question (decision 0118). It lets the second question through, holds it back, refuses it, cuts the answer off
    /// or loses it.
    /// </summary>
    [Theory]
    [InlineData(nameof(QuestionFault.None))]
    [InlineData(nameof(QuestionFault.Delay))]
    [InlineData(nameof(QuestionFault.Refuse))]
    [InlineData(nameof(QuestionFault.CutOff))]
    [InlineData(nameof(QuestionFault.LoseReply))]
    public async Task Read_AFaultInTheSecondQuestion_GivesTheEventOnlyWithAnAnswer(string name)
    {
        QuestionFault fault = Enum.Parse<QuestionFault>(name);
        HubStandIn hub = new();
        QuestionFaults layer = new(hub, QuestionWay.Https);
        hub.Partition().Arrive(Held(1), Held(5));
        HubReader reader = Reader(new Start.AtNumber(7), layer, hub);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => hub.OpenCalls == 1);

        layer.Set(fault);
        hub.Partition().Arrive(Held(9));

        if (fault is QuestionFault.Delay)
        {
            await UntilAsync(() => _clock.WaitsFor(s_answerTime));
            (reading.IsCompleted, hub.Questions).ShouldBe((false, 1));
            layer.Set(QuestionFault.None);
        }
        else if (fault is QuestionFault.LoseReply)
        {
            // The hub has answered, and the answer is lost.
            await UntilAsync(() => hub.Questions == 2);
            reading.IsCompleted.ShouldBeFalse();
            _clock.Advance(s_answerTime);
        }
        else if (fault is not QuestionFault.None)
        {
            await UntilAsync(() => _clock.WaitsFor(RepeatedQuestion.Between));
            reading.IsCompleted.ShouldBeFalse();
            layer.Set(QuestionFault.None);
            _clock.Advance(RepeatedQuestion.Between);
        }
        if (fault is not QuestionFault.LoseReply)
        {
            await ShouldGiveAsync(reader, reading, 9);
            reader.Close();
            return;
        }
        await ShouldFailAsync(reader, reading, LiveFailure.Of(QuestionFailure.GivenUp, token: null));
        hub.OpenReceivers.ShouldBe(0);
    }

    private static HeldEvent Held(long number) => new(number, Offset, Message(number), s_time);

    /// <summary>
    /// The start is at 5, and the files end with 3. The hub names 8, and then an old answer names 4, which lies in front of the start. That is no event of the read, so 8 stays the lowest one to come beside the 10
    /// of the last answer.
    /// </summary>
    [Fact]
    public async Task HandOverNames_AnOldAnswerNamesAnEventInFrontOfTheStart_TheLowestToComeStays()
    {
        HubSays(4, 8);
        HubSays(1, 4);
        HubSays(1, 10);
        HubReader reader = Reader(new Start.AtNumber(5));
        Task<PlaceCheck> asking = reader.AskAsync(own: 3, reach: 10, Cancel).AsTask();
        for (int answer = 1; answer <= 2; answer++)
        {
            await UntilAsync(() =>
                (
                    _question.Answered == answer
                    && _clock.WaitsFor(TimeSpan.FromTicks(_clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || asking.IsCompleted
            );
            asking.IsCompleted.ShouldBeFalse();
            _clock.Advance(RepeatedQuestion.Between);
        }
        (await SoonAsync(asking)).Outcome.ShouldBe(PlaceOutcome.Passed);

        reader.HandOverNames(last: null);
        foreach (long named in new long[] { 8, 10 })
        {
            reader.Remembered.IsDueBefore(new EventPosition(named, DateTimeOffset.MaxValue)).ShouldBeTrue();
            reader.Remembered.IsDueBefore(new EventPosition(named - 1, DateTimeOffset.MaxValue)).ShouldBeFalse();
            reader.Remembered.Heard(named);
        }
        reader.Close();
    }
}
