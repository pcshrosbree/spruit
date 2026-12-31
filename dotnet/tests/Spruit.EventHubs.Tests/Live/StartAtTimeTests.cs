using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Questions;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A live read that starts at a time (decision 0165). The shared cases (<see cref="LiveCaseTests"/>) show the plain ways. These tests show the rest: a break, a question without an answer, and a hub that
/// was made again. The time is second 10, and each event is told by its number and its second.
/// </summary>
public sealed class StartAtTimeTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_zero = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly DateTimeOffset s_time = s_zero.AddSeconds(10);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_silence = TimeSpan.FromMinutes(1);
    private static readonly HubPlace s_atTheTime = HubPlace.After(s_time.AddMilliseconds(-1));
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);
    private static readonly HubEnding s_refused = new(HubEndingKind.PlaceRefused, HubStep.OpeningLink, Connection: 3);
    private static readonly Gap s_mismatch = new(GapReason.PositionMismatch, LastKnown: null, NextFound: null);

    private readonly SetClock _clock = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();

    private HubReader Reader() =>
        new(
            new HubAccess(_hub, new CountedTries(2), Limit: null, new StorageMemory(), _clock, _question)
            {
                Silence = new SilenceTime(s_silence, static () => 0),
            },
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            new Start.AtTime(s_time),
            LiveMessages.MostEntries,
            s_answerTime
        );

    private static byte[] Annotations(long number, double second, Action<byte[][]>? change = null)
    {
        byte[][] own = LiveMessages.HubsOwn(number);
        own[5] = LiveMessages.Timestamp(LiveMessages.Time + (long)(second * 1_000));
        change?.Invoke(own);
        return Section(0x72, LongMap(own));
    }

    private static ReadOnlyMemory<byte> Message(long number, double second, Action<byte[][]>? change = null) =>
        (byte[])[.. Annotations(number, second, change), .. Section(0x75, Binary(1, 2, 3))];

    /// <summary>One that cannot be read, and says which event it is: it has the annotations twice.</summary>
    private static ReadOnlyMemory<byte> Unreadable(long number, double second) =>
        (byte[])[.. Annotations(number, second), .. Message(number, second).Span];

    private static void WithoutNumber(byte[][] own) => own[1] = Text("x");

    private static void WithoutTime(byte[][] own) => own[5] = Text("x");

    private static void WithoutOffset(byte[][] own) => own[3] = Text("");

    private static EventPosition At(long number, double second) => new(number, s_zero.AddSeconds(second));

    private static Reference Event(long number, double second) => new(At(number, second), Offset);

    private void HubNames(long oldest, long newest, double second) =>
        _question.Answer(
            new RangeReply(
                QuestionWay.Https,
                new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_zero.AddSeconds(second)))
            )
        );

    private void HubNamesNone() => _question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(null)));

    private static Gap Gone(long place, long next, double second) =>
        new(GapReason.StartUnavailable, LastKnown: null, At(next, second), Requested: place);

    private static Task<PartitionItem> ReadAsync(HubReader reader) => reader.ReadAsync(Cancel).AsTask();

    private static Task ShouldGiveAsync(HubReader reader, params long[] numbers) =>
        ShouldGiveAsync(reader, ReadAsync(reader), numbers);

    private static async Task ShouldGiveAsync(HubReader reader, Task<PartitionItem> reading, params long[] numbers)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static Task ShouldReportAsync(HubReader reader, Gap gap) =>
        ShouldReportAsync(reader, ReadAsync(reader), gap);

    private static async Task ShouldReportAsync(HubReader reader, Task<PartitionItem> reading, Gap gap)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    private static async Task<LiveFailure> ShouldFailAsync(HubReader reader, Task<PartitionItem> reading)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Failed);
        return reader.Failure.ShouldNotBeNull();
    }

    /// <summary>The hub has another history. The item names neither event, and the error both.</summary>
    private static async Task ShouldEndByMismatchAsync(
        HubReader reader,
        Task<PartitionItem> reading,
        Reference known,
        Reference found
    )
    {
        await ShouldReportAsync(reader, reading, s_mismatch);
        (await ShouldFailAsync(reader, ReadAsync(reader))).Mismatch.ShouldBe(new Mismatch(known, found));
    }

    private Task AskedAsync(int times) => UntilAsync(() => _question.Asked == times);

    private Task WaitsForAsync(TimeSpan left) =>
        UntilAsync(() => _clock.WaitsFor(TimeSpan.FromTicks(_clock.GetTimestamp()) + left));

    /// <summary>Nothing comes for a minute, and the hub has been asked.</summary>
    private async Task FallSilentAsync()
    {
        int asked = _question.Asked;
        while (_question.Asked == asked)
        {
            TimeSpan? next = null;
            // The question sets a timer too, just before it is asked. To move the clock for that one would end it.
            await UntilAsync(() =>
                _question.Asked > asked || ((next = _clock.Next) is { } time && time != s_answerTime)
            );
            if (_question.Asked == asked)
            {
                _clock.Advance(next.GetValueOrDefault());
            }
        }
    }

    /// <summary>A new receiver is open, and nothing comes from it either.</summary>
    private async Task LookInVainAsync(int openings)
    {
        await UntilAsync(() => _hub.Openings == openings);
        await WaitsForAsync(s_answerTime);
        _clock.Advance(s_answerTime);
    }

    /// <summary>The first event has the number of the place, so nothing can lie in front of it.</summary>
    [Fact]
    public async Task Read_TheTimeLiesAhead_GivesTheNextOneWithoutAQuestion()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(6, 9), Message(7, 10), Message(8, 9));

        await ShouldGiveAsync(reader, 7, 8);

        _question.Asked.ShouldBe(1);
        _hub.Places.ShouldBe([HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>The start is in the middle of what the hub holds. As long as it holds one in front of the first event, that one is from before the time.</summary>
    [Theory]
    [InlineData(44, false)]
    [InlineData(45, true)]
    [InlineData(46, true)]
    public async Task Read_TheHubGoesPastTheTime_AsksOnceMore(long oldest, bool isGone)
    {
        HubReader reader = Reader();
        HubNames(40, 50, second: 20);
        _hub.Give(Message(45, 10));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        reading.IsCompleted.ShouldBeFalse();
        HubNames(oldest, 50, second: 20);

        if (isGone)
        {
            await ShouldReportAsync(reader, reading, Gone(40, 45, 10));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 45);

        _hub.Places.ShouldBe([s_atTheTime]);
        reader.Close();
    }

    /// <summary>The hub had named event 42, from the time on, and begins with 45. So 42 has gone, whatever the oldest number says. An event from before the time shows nothing.</summary>
    [Theory]
    [InlineData(10, true)]
    [InlineData(9.999, false)]
    public async Task Read_AnEventOfTheReadHadBeenNamed_IsReported(double second, bool isGone)
    {
        HubReader reader = Reader();
        HubNames(40, 42, second);
        _hub.Give(Message(45, 12));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(40, 45, second: 12);

        if (isGone)
        {
            await ShouldReportAsync(reader, reading, Gone(40, 45, 12));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 45);
        reader.Close();
    }

    /// <summary>
    /// The hub had named event 42, from the time on. Now it has another one under that number, from before the time. The hub wasn't opened there, so nobody compares the two, and the place is 43. But 42 as it
    /// was named has gone, and the first event has the number of the place. So the item comes without a question.
    /// </summary>
    [Fact]
    public async Task Read_AnEventOfTheReadHadBeenNamedInFrontOfThePlace_IsReportedWithoutAQuestion()
    {
        HubReader reader = Reader();
        HubNames(40, 42, second: 11);
        _hub.Give(Message(42, 9), Message(43, 10));

        await ShouldReportAsync(reader, Gone(43, 43, 10));
        await ShouldGiveAsync(reader, 43);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The hub named event 45 at the start, and 90 in the silence. The new receiver gives 70, which lies between the two. The later name doesn't undo the earlier one: 45 was there, and never came.
    /// </summary>
    [Fact]
    public async Task Read_ALaterAnswerNamesAGreaterNumber_TheLeastOneCounts()
    {
        HubReader reader = Reader();
        HubNames(40, 45, second: 11);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(40, 90, second: 13);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(70, 12));
        await AskedAsync(3);
        HubNames(40, 90, second: 13);

        await ShouldReportAsync(reader, reading, Gone(40, 70, 12));
        await ShouldGiveAsync(reader, 70);
        reader.Close();
    }

    /// <summary>The answer doesn't know of event 55 yet. The next one does. The short one had named 53, which is from the time on and never came.</summary>
    [Fact]
    public async Task Read_AnAnswerThatIsTooShort_IsNoneButShowsWhatTheHubHad()
    {
        HubReader reader = Reader();
        HubNames(40, 50, second: 9);
        _hub.Give(Message(55, 12));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(40, 53, second: 11);
        await WaitsForAsync(RepeatedQuestion.Between);
        _clock.Advance(RepeatedQuestion.Between);
        await AskedAsync(3);
        HubNames(40, 55, second: 12);

        await ShouldReportAsync(reader, reading, Gone(51, 55, 12));
        await ShouldGiveAsync(reader, 55);
        reader.Close();
    }

    /// <summary>The hub had named event 90. An answer up to 80 reaches the first event, 70, but is older than that one. So it is none, and the next one decides.</summary>
    [Fact]
    public async Task Read_AnAnswerThatNamesLessThanAnEarlierOne_IsNone()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedTwiceAboutSeventyAsync(oldest: 40);

        await ShouldGiveAsync(reader, reading, 70);

        _question.Asked.ShouldBe(3);
        reader.Close();
    }

    /// <summary>The same, and that answer had named 70 as the oldest event. The next one names an older one again, since that number lags. The greatest one counts.</summary>
    [Fact]
    public async Task Read_AnAnswerThatIsNoneNamedTheOldestEvent_TheGreatestCounts()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedTwiceAboutSeventyAsync(oldest: 70);

        await ShouldReportAsync(reader, reading, Gone(40, 70, 10));
        await ShouldGiveAsync(reader, 70);
        reader.Close();
    }

    /// <summary>The start is in the middle of 40 to 90, and the first event is 70. The second answer goes up to 80 only, and the third one up to 90 again.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> AskedTwiceAboutSeventyAsync(long oldest)
    {
        HubReader reader = Reader();
        HubNames(40, 90, second: 20);
        _hub.Give(Message(70, 10));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(oldest, 80, second: 19);
        await WaitsForAsync(RepeatedQuestion.Between);
        _clock.Advance(RepeatedQuestion.Between);
        await AskedAsync(3);
        HubNames(40, 90, second: 20);
        return (reader, reading);
    }

    /// <summary>Without the first answer, nobody knows where the time lies. So nothing is opened.</summary>
    [Theory]
    [InlineData(nameof(QuestionFailure.GivenUp))]
    [InlineData(nameof(QuestionFailure.NoToken))]
    [InlineData(nameof(QuestionFailure.RightRefused))]
    public async Task Read_NoFirstAnswer_OpensNothing(string failure)
    {
        QuestionFailure why = Enum.Parse<QuestionFailure>(failure);
        HubReader reader = Reader();
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(1);
        if (why is QuestionFailure.GivenUp)
        {
            await WaitsForAsync(s_answerTime);
            _clock.Advance(s_answerTime);
        }
        else
        {
            _question.Answer(new RangeReply(QuestionWay.Https, why));
        }

        (await ShouldFailAsync(reader, reading)).ShouldBe(LiveFailure.Of(why, token: null));

        _hub.Openings.ShouldBe(0);
    }

    [Fact]
    public async Task Read_NoAnswerAboutTheFirstEvent_EndsWithoutIt()
    {
        HubReader reader = Reader();
        HubNames(40, 50, second: 20);
        _hub.Give(Message(45, 10));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        await WaitsForAsync(s_answerTime);
        _clock.Advance(s_answerTime);

        (await ShouldFailAsync(reader, reading)).ShouldBe(LiveFailure.Of(QuestionFailure.GivenUp, token: null));

        reader.Events.ShouldBeEmpty();
    }

    /// <summary>
    /// Event 7 is passed over, and moves the place to 8. The link breaks. The hub is opened at 5 again, and has 9 as its next one. Without the event before the break, the item would name 6.
    /// </summary>
    [Fact]
    public async Task Read_ABreakBehindAnEventBeforeTheTime_KeepsThePlace()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(7, 9));
        _hub.End(s_broken);
        _hub.Give(Message(9, 11));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(9, 9, second: 11);

        await ShouldReportAsync(reader, reading, Gone(8, 9, 11));
        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>What was passed over comes again after a break, and that is no fault.</summary>
    [Fact]
    public async Task Read_ABreakAndTheSameEventsAgain_GoesOn()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(6, 9));
        _hub.End(s_broken);
        _hub.Give(Message(5, 8), Message(6, 9), Message(7, 10));

        await ShouldGiveAsync(reader, 7);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>One message before the time has a fault, and it stays out all the same. But if its time can't be used, nobody can say on which side it lies.</summary>
    [Fact]
    public async Task Read_AFaultInAnEventBeforeTheTime_IsPassedOver()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Unreadable(6, 9), Message(7, 9, WithoutOffset), Message(8, 10));

        await ShouldGiveAsync(reader, 8);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    [Fact]
    public async Task Read_ATimeThatCannotBeUsedBeforeTheFirstEvent_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(6, 9, WithoutTime), Message(7, 10));

        LiveError error = (await ShouldFailAsync(reader, ReadAsync(reader))).Error.ShouldNotBeNull();

        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.EnqueuedTimeUnusable, 6));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(6)]
    public async Task Read_ANumberThatDoesNotRiseBeforeTheFirstEvent_EndsTheRead(long number)
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(7, 9), Message(number, 9));

        LiveError error = (await ShouldFailAsync(reader, ReadAsync(reader))).Error.ShouldNotBeNull();

        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.SequenceNumberNotRising, number));
    }

    [Fact]
    public async Task Read_ANumberThatCannotBeUsedBeforeTheFirstEvent_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(6, 9, WithoutNumber), Message(7, 10));

        LiveError error = (await ShouldFailAsync(reader, ReadAsync(reader))).Error.ShouldNotBeNull();

        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.SequenceNumberUnusable, null));
    }

    /// <summary>Event 7 was passed over. After the break, the hub has another event under that number, which is the first one from the time on.</summary>
    [Fact]
    public async Task Read_TheFirstEventHasTheNumberOfAPassedOne_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(7, 9));
        _hub.End(s_broken);
        _hub.Give(Message(7, 10));

        await ShouldEndByMismatchAsync(reader, ReadAsync(reader), Event(7, 9), Event(7, 10));
    }

    /// <summary>The first event can't be read. It counts like any other: the item for the start comes first, and then the one in its place.</summary>
    [Fact]
    public async Task Read_TheFirstEventCannotBeRead_IsTheFirstAllTheSame()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Unreadable(9, 11), Message(10, 12));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(9, 10, second: 12);

        await ShouldReportAsync(reader, reading, Gone(6, 9, 11));
        await ShouldReportAsync(
            reader,
            new Gap(GapReason.EventUnreadable, LastKnown: null, NextFound: null, UnreadableEvent: At(9, 11))
        );
        await ShouldGiveAsync(reader, 10);
        reader.Close();
    }

    [Fact]
    public async Task Read_APartitionThatNeverHadAnEvent_BeginsAtZero()
    {
        HubReader reader = Reader();
        HubNamesNone();
        _hub.Give(Message(2, 11));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(2, 2, second: 11);

        await ShouldReportAsync(reader, reading, Gone(0, 2, 11));
        await ShouldGiveAsync(reader, 2);

        _hub.Places.ShouldBe([HubPlace.Beginning]);
        reader.Close();
    }

    /// <summary>A new hub has another event under the number at which the read opened.</summary>
    [Fact]
    public async Task Read_AnotherEventUnderTheNewestNumber_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 9));

        await ShouldEndByMismatchAsync(reader, ReadAsync(reader), Event(5, 8), Event(5, 9));
    }

    /// <summary>
    /// The same behind a silence, in which the hub had named event 7, also from before the time. So the place has moved on. After a break, the hub is opened at 5 again and has another event there.
    /// </summary>
    [Fact]
    public async Task Read_AnotherEventUnderTheNewestNumberBehindAMovedPlace_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 7, second: 9);
        await WaitsForAsync(s_silence);
        _hub.End(s_broken);
        _hub.Give(Message(5, 10));

        await ShouldEndByMismatchAsync(reader, reading, Event(5, 8), Event(5, 10));
    }

    /// <summary>Another event under that number, and its offset can't be used. So nobody can tell which one it is, and the error of that field ends the read.</summary>
    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Read_AnotherEventThereWithoutAnOffset_EndsWithThatError(double second)
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, second, WithoutOffset));

        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        (failure.Mismatch, failure.Error.ShouldNotBeNull().Fault).ShouldBe((null, LiveFault.OffsetUnusable));
    }

    /// <summary>
    /// In a silence, the hub names 4 as its oldest event. After the break, it gives event 3, which it had removed by then. The clock alone would allow it.
    /// </summary>
    [Fact]
    public async Task Read_AnEventThatWasRemovedBeforeTheNextOpening_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(4, 6, second: 9);
        await WaitsForAsync(s_silence);
        _hub.End(s_broken);
        _hub.Give(Message(3, 10));

        await ShouldEndByMismatchAsync(reader, reading, Event(6, 9), Event(3, 10));
    }

    /// <summary>
    /// The hub was made again before its first event came. That has the number of the event before the time, or a lower one: much later than that, or one that the old hub had removed. A little later, its
    /// clock may have gone back.
    /// </summary>
    [Theory]
    [InlineData(5, 10, true)]
    [InlineData(4, 18, false)]
    [InlineData(4, 18.001, true)]
    [InlineData(3, 10, false)]
    [InlineData(2, 10, true)]
    public async Task Read_AFirstEventFromAnotherHistory_EndsTheRead(long number, double second, bool isAnother)
    {
        HubReader reader = Reader();
        HubNames(3, 5, second: 8);
        _hub.Give(Message(number, second));

        if (isAnother)
        {
            await ShouldEndByMismatchAsync(reader, ReadAsync(reader), Event(5, 8), Event(number, second));
        }
        else
        {
            await ShouldGiveAsync(reader, number);
        }
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The hub gave event 45, and removed it right after. The answer from after that names a greater oldest number. That is an item, and no other history: the event came before it.
    /// </summary>
    [Fact]
    public async Task Read_TheFirstEventIsRemovedRightAfterItCame_IsReportedAndGoesOn()
    {
        HubReader reader = Reader();
        HubNames(40, 50, second: 20);
        _hub.Give(Message(45, 10));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(2);
        HubNames(48, 50, second: 20);

        await ShouldReportAsync(reader, reading, Gone(40, 45, 10));
        await ShouldGiveAsync(reader, 45);
        reader.Close();
    }

    /// <summary>
    /// In a silence, the hub names an event before the time. That moves the place, and the receiver stays. An oldest number from after its opening shows nothing against the event that it then gives.
    /// </summary>
    [Fact]
    public async Task Read_TheHubNamesALaterEventBeforeTheTime_MovesThePlace()
    {
        HubReader reader = Reader();
        HubNames(1, 44, second: 1);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(80, 90, second: 9);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(70, 10));

        await ShouldGiveAsync(reader, reading, 70);

        (_question.Asked, _hub.Openings).ShouldBe((2, 1));
        reader.Close();
    }

    /// <summary>The same, and the next event is behind that one. Only the numbers from there on count.</summary>
    [Fact]
    public async Task Read_AnEventBehindTheMovedPlace_NamesThePlace()
    {
        HubReader reader = Reader();
        HubNames(1, 44, second: 1);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(44, 46, second: 9);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(48, 11));
        await AskedAsync(3);
        HubNames(48, 48, second: 11);

        await ShouldReportAsync(reader, reading, Gone(47, 48, 11));
        await ShouldGiveAsync(reader, 48);
        reader.Close();
    }

    /// <summary>The partition is quiet, or still has no event. The reader waits, also after a break.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_NothingNew_Waits(bool hasEvent)
    {
        HubReader reader = Reader();
        Answer();
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        Answer();
        await WaitsForAsync(s_silence);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(hasEvent ? 6 : 0, 10));

        await ShouldGiveAsync(reader, reading, hasEvent ? 6 : 0);

        _question.Asked.ShouldBe(2);
        reader.Close();

        void Answer()
        {
            if (hasEvent)
            {
                HubNames(1, 5, second: 8);
            }
            else
            {
                HubNamesNone();
            }
        }
    }

    /// <summary>The hub names an event of the read, and a new receiver doesn't bring it. The item comes once, and covers what comes next, whatever its number.</summary>
    [Theory]
    [InlineData(7)]
    [InlineData(12)]
    public async Task Read_EverythingHasGoneBeforeTheFirstEvent_ReportsItOnce(long next)
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 9, second: 11);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.StartUnavailable, LastKnown: null, NextFound: null, Requested: 6)
        );
        reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 9, second: 11);
        await WaitsForAsync(s_silence);
        reading.IsCompleted.ShouldBeFalse();
        _hub.Give(Message(next, 12));

        await ShouldGiveAsync(reader, reading, next);

        _question.Asked.ShouldBe(3);
        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>
    /// The hub was made again, and that shows in a silence: it names less than the reader knows of, or another event under that number. A receiver at the newest known one has to show it. That one is the
    /// event that was passed over last, although no answer has named it.
    /// </summary>
    [Theory]
    [InlineData(2L, 9)]
    [InlineData(7L, 9.5)]
    [InlineData(6L, 12)]
    [InlineData(null, 0)]
    public async Task Read_TheHubNamesLessThanIsKnown_LooksAtTheNewestKnown(long? newest, double second)
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        _hub.Give(Message(5, 8), Message(7, 9));
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 2);
        await FallSilentAsync();
        if (newest is { } number)
        {
            HubNames(0, number, second);
        }
        else
        {
            HubNamesNone();
        }
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(7, 9.5));

        await ShouldEndByMismatchAsync(reader, reading, Event(7, 9), Event(7, 9.5));

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(7)]);
    }

    /// <summary>The answer was only an old one. The event is still there as it was, so the read is opened at its start again.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndHasTheSameHistory_BeginsAgain()
    {
        HubReader reader = Reader();
        HubNames(1, 9, second: 12);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 3, second: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(9, 12));
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(1, 10));

        await ShouldGiveAsync(reader, reading, 1);

        _hub.Places.ShouldBe([s_atTheTime, HubPlace.At(9), s_atTheTime]);
        reader.Close();
    }

    /// <summary>
    /// The newest event is before the time, so the read is opened there from the first. The look is at that very place, and its receiver is kept, also if the hub has removed that event since.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheHubNamesLessAndTheReadBeginsAtTheLook_KeepsTheReceiver(bool hasNewest)
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 3, second: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(hasNewest ? [Message(5, 8), Message(6, 11)] : [Message(6, 11)]);
        await UntilAsync(() => reading.IsCompleted || _hub.Openings > 2);
        _hub.Openings.ShouldBe(2);

        await ShouldGiveAsync(reader, reading, 6);

        _question.Asked.ShouldBe(2);
        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>An answer has named a later event since the read was opened at 5. The look is at that one, so the hub is opened at 5 again afterwards.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessThanALaterAnswer_BeginsAgainAtTheStart()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 7, second: 9);
        await FallSilentAsync();
        HubNames(1, 3, second: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(7, 9), Message(8, 11));
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(5, 8), Message(7, 9), Message(8, 11));

        await ShouldGiveAsync(reader, reading, 8);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(7), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>
    /// The look at 7 brings 9 from before the time, and its receiver is let go. The read has not passed over 9, so the place stays behind 7, also after the hub's next answer: the gap item in front of 12 names 8
    /// as asked for, and not 10.
    /// </summary>
    [Fact]
    public async Task Read_TheLookHasBroughtALaterEventBeforeTheTime_KeepsThePlace()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 7, second: 9);
        await FallSilentAsync();
        HubNames(1, 3, second: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(9, 9.5));
        await UntilAsync(() => _hub.Openings == 3);
        await FallSilentAsync();
        HubNames(1, 3, second: 2);
        await UntilAsync(() => _hub.Openings == 4);
        _hub.Give(Message(9, 9.5));
        await UntilAsync(() => _hub.Openings == 5);
        _hub.Give(Message(12, 11));
        await AskedAsync(5);
        HubNames(12, 12, second: 11);

        await ShouldReportAsync(reader, reading, Gone(8, 12, 11));
        await ShouldGiveAsync(reader, 12);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(7), HubPlace.At(5), HubPlace.At(9), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>
    /// The look at 48 has brought 52, alone or behind others, and the receiver is let go. So the reader knows of 52 from then on: when the hub names 50, it looks there, and a hub that was made again can't
    /// give its own events as those of the start.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheLookHasBroughtALaterEvent_TheNextLookIsThere(bool isBehindOthers)
    {
        HubReader reader = Reader();
        HubNames(1, 48, second: 12);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 46, second: 11);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(
            isBehindOthers ? [Message(48, 12), Message(49, 13, WithoutTime), Message(52, 14)] : [Message(52, 14)]
        );
        await UntilAsync(() => _hub.Openings == 3);
        await FallSilentAsync();
        HubNames(0, 50, second: 20);
        await UntilAsync(() => _hub.Openings == 4);
        _hub.Give(Message(52, 21));

        await ShouldEndByMismatchAsync(reader, reading, Event(52, 14), Event(52, 21));

        _hub.Places.ShouldBe([s_atTheTime, HubPlace.At(48), s_atTheTime, HubPlace.At(52)]);
    }

    /// <summary>The later event has no time that can be used, so no other one can be compared with it. The next look is at the newest event that can be.</summary>
    [Fact]
    public async Task Read_TheLookHasBroughtALaterEventThatCannotBeUsed_IsNotLookedFor()
    {
        HubReader reader = Reader();
        HubNames(1, 48, second: 12);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(1, 46, second: 11);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(52, 14, WithoutTime));
        await UntilAsync(() => _hub.Openings == 3);
        await FallSilentAsync();
        HubNames(1, 47, second: 11);
        await UntilAsync(() => _hub.Openings == 4);
        _hub.Give(Message(48, 13));

        await ShouldEndByMismatchAsync(reader, reading, Event(48, 12), Event(48, 13));

        _hub.Places.ShouldBe([s_atTheTime, HubPlace.At(48), s_atTheTime, HubPlace.At(48)]);
    }

    /// <summary>The new hub hasn't come as far as the newest known event yet, so it refuses the place.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndRefusesThePlace_EndsTheRead()
    {
        HubReader reader = Reader();
        HubNames(1, 5, second: 8);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Openings == 1);
        _hub.Refuses = s_refused;
        await FallSilentAsync();
        HubNames(0, 2, second: 9);

        await ShouldEndByMismatchAsync(reader, reading, Event(5, 8), Event(2, 9));
    }

    /// <summary>The program gives up while the hub is asked about the first event. The next call goes on with the same question.</summary>
    [Fact]
    public async Task Read_GivenUpDuringTheQuestion_GoesOn()
    {
        HubReader reader = Reader();
        HubNames(40, 50, second: 20);
        _hub.Give(Message(45, 10));
        using CancellationTokenSource stop = new();
        Task<PartitionItem> given = reader.ReadAsync(stop.Token).AsTask();
        await AskedAsync(2);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(given));
        HubNames(45, 50, second: 20);

        await ShouldReportAsync(reader, Gone(40, 45, 10));
        await ShouldGiveAsync(reader, 45);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }
}
