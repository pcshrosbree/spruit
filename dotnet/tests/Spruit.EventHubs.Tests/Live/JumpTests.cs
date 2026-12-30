using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A jump in the numbers of a live read: the reader asks the hub whether it has removed events there (decision 0163). The shared cases (<see cref="LiveCaseTests"/>) show the
/// stream if the hub answers at once. These tests show when the reader asks, which answer counts, and what comes without one.
/// </summary>
public sealed class JumpTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan s_second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_halfAMinute = TimeSpan.FromSeconds(30);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);

    private readonly SetClock _clock = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();

    private HubReader Reader(Start? start = null) =>
        new(
            new HubAccess(_hub, new NotedStrategy(), Limit: null, new StorageMemory(), _clock, _question),
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            start ?? new Start.Earliest(),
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

    private static void WithoutTime(byte[][] own) => own[5] = Text("x");

    private static EventPosition Position(long number) => new(number, s_time);

    private static Start.Resume After(long number, string offset = Offset) =>
        new(new Reference(Position(number), offset), IsDue: false, MergeTime: s_time, PastUnreadable: false);

    private static Gap Lost(long last, long next) => new(GapReason.LivePositionMissing, Position(last), Position(next));

    private static Gap Unproven(long last, long next) =>
        new(GapReason.LiveContinuityUnproven, Position(last), Position(next));

    private static Gap InPlaceOf(long number, long last) =>
        new(GapReason.EventUnreadable, Position(last), NextFound: null, UnreadableEvent: Position(number));

    private void HubSays(long oldest, long newest) =>
        _question.Answer(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time)))
        );

    private void HubFails(QuestionFailure why, RequestEnd? token = null) =>
        _question.Answer(new RangeReply(QuestionWay.Https, why) { Token = token });

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

    private static Task ShouldGiveAsync(HubReader reader, params long[] numbers) =>
        ShouldGiveAsync(reader, ReadAsync(reader), numbers);

    private static async Task ShouldGiveAsync(HubReader reader, Task<PartitionItem> reading, params long[] numbers)
    {
        (await reading).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static Task ShouldReportAsync(HubReader reader, Gap gap) =>
        ShouldReportAsync(reader, ReadAsync(reader), gap);

    private static async Task ShouldReportAsync(HubReader reader, Task<PartitionItem> reading, Gap gap)
    {
        (await reading).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    /// <summary>The read ends with this, gives no event, and leaves nothing open.</summary>
    private async Task ShouldFailAsync(HubReader reader, Task<PartitionItem> reading, LiveFailure failure)
    {
        (await reading).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(failure);
        reader.Events.ShouldBeEmpty();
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

    private Task AskedAsync(int times) => UntilAsync(() => _question.Asked == times);

    /// <summary>The question has failed or its answer doesn't count, and the reader waits for the time of the next one.</summary>
    private Task WaitsToAskAsync(TimeSpan next) => UntilAsync(() => _clock.WaitsFor(next));

    /// <summary>The program has had event 4, the next one in hand is 9, and the hub has been asked and has not answered yet.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> AskedAtNineAsync(
        params ReadOnlyMemory<byte>[] behind
    )
    {
        HubReader reader = Reader();
        _hub.Give([Message(4), Message(9), .. behind]);
        await ShouldGiveAsync(reader, 4);
        _question.Asked.ShouldBe(0, "what stands before the jump comes out first");
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(1);
        return (reader, reading);
    }

    [Fact]
    public async Task Read_NumbersWithoutAJump_AsksNothing()
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Message(6));
        _hub.Give(Unreadable(7), Message(8));

        await ShouldGiveAsync(reader, 5, 6);
        await ShouldReportAsync(reader, InPlaceOf(7, last: 6));
        await ShouldGiveAsync(reader, 8);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>With the oldest number at that of the event before the jump, the hub still holds it, and has removed nothing behind it.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(9, true)]
    public async Task Read_AJump_ReportsItIfTheHubHasRemovedTheEventBeforeIt(long oldest, bool isLost)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Message(10));
        HubSays(oldest, newest: 10);

        if (isLost)
        {
            await ShouldReportAsync(reader, reading, Lost(4, next: 9));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 9, 10);

        _question.Asked.ShouldBe(1);
        _question.Last.ShouldBe(new RangeQuestion("example.servicebus.windows.net", "hub", "$Default", "0"));
        reader.Close();
    }

    /// <summary>One question for both. The hub's oldest event is 3: behind 1 events have gone, and behind 3 there is only a hole.</summary>
    [Fact]
    public async Task Read_TwoJumpsInOneDelivery_OneAnswerDecidesBoth()
    {
        HubReader reader = Reader();
        _hub.Give(Message(1), Message(3), Message(6));
        await ShouldGiveAsync(reader, 1);
        HubSays(oldest: 3, newest: 6);

        await ShouldReportAsync(reader, Lost(1, next: 3));
        await ShouldGiveAsync(reader, 3);
        await ShouldGiveAsync(reader, 6);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The first answer names 9, behind which 10 is in hand already. So it is older than that one, and what it says of the oldest event can have changed since.
    /// </summary>
    [Theory]
    [InlineData(8L)]
    [InlineData(9L)]
    [InlineData(null)]
    public async Task Read_AnAnswerThatDoesNotReachTheLastEventInHand_CountsAsNone(long? newest)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Message(10));
        PartitionRange? range = newest is { } last ? new(0, last, Offset, s_time) : null;
        _question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(range)));
        await WaitsToAskAsync(s_second);
        reading.IsCompleted.ShouldBeFalse();
        _clock.Advance(s_second);
        await AskedAsync(2);
        HubSays(oldest: 5, newest: 10);

        await ShouldReportAsync(reader, reading, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9, 10);
        reader.Close();
    }

    /// <summary>
    /// Behind 9 stands a message that ends the read. If its number can't be used, the last number that can is 9. Otherwise the answer has to reach it too, since the hub had it
    /// by then.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheLastMessageInHandIsFaulty_TheLastNumberThatCanBeUsedCounts(bool hasNumber)
    {
        ReadOnlyMemory<byte> faulty = hasNumber ? Message(10, WithoutTime) : Message(10, WithoutNumber);
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(faulty);
        HubSays(oldest: 0, newest: 9);
        if (hasNumber)
        {
            await WaitsToAskAsync(s_second);
            _clock.Advance(s_second);
            HubSays(oldest: 0, newest: 10);
        }

        await ShouldGiveAsync(reader, reading, 9);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        _question.Asked.ShouldBe(hasNumber ? 2 : 1);
    }

    /// <summary>The numbers fall behind 12, which ends the read there. An answer that reaches only the last number can be older than 12, which still comes out.</summary>
    [Fact]
    public async Task Read_TheNumbersFall_TheAnswerHasToReachTheGreatestOne()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Message(12), Message(9));
        HubSays(oldest: 0, newest: 9);
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 4, newest: 12);

        await ShouldGiveAsync(reader, reading, 9);
        await ShouldGiveAsync(reader, 12);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
    }

    /// <summary>The first answer would reach the second jump. But it is older than the delivery with it, so events can have gone since.</summary>
    [Fact]
    public async Task Read_AJumpInTheNextDelivery_IsAskedAboutAnew()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 0, newest: 100);
        await ShouldGiveAsync(reader, reading, 9);
        _hub.Give(Message(20));
        HubSays(oldest: 10, newest: 100);

        await ShouldReportAsync(reader, Lost(9, next: 20));
        await ShouldGiveAsync(reader, 20);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>
    /// The hub's oldest number can be older than its newest one. But the first answer has named event 10, or has said that all before 11 had gone. So the second one, which knows
    /// nothing of that, can't make a hole of the jump from 9 to 12. If the first one had named nothing in between, nobody could tell.
    /// </summary>
    [Theory]
    [InlineData(4, 10, true)]
    [InlineData(4, 11, true)]
    [InlineData(4, 9, false)]
    [InlineData(4, 12, false)]
    public async Task Read_AnEarlierAnswerNamedAnEventInTheJump_ReportsItWhateverTheNextOneSays(
        long oldest,
        long newest,
        bool isLost
    )
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest, newest);
        await ShouldGiveAsync(reader, reading, 9);
        _hub.Give(Message(12));
        HubSays(oldest: 4, newest: 12);

        if (isLost)
        {
            await ShouldReportAsync(reader, Lost(9, next: 12));
        }
        await ShouldGiveAsync(reader, 12);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>
    /// An answer that doesn't reach the events in hand can't clear the jump. But what it has named was there: event 7 in the first row, and in the second one that all before 6 had
    /// gone. The next answer lags too, but only in its oldest number.
    /// </summary>
    [Theory]
    [InlineData(4L, 7L, true)]
    [InlineData(6L, 6L, true)]
    [InlineData(4L, 4L, false)]
    [InlineData(null, null, false)]
    public async Task Read_AnAnswerThatDidNotCountNamedALostEvent_ReportsIt(long? oldest, long? newest, bool isLost)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        PartitionRange? range =
            oldest is { } from && newest is { } to ? new PartitionRange(from, to, Offset, s_time) : null;
        _question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(range)));
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 4, newest: 9);

        if (isLost)
        {
            await ShouldReportAsync(reader, reading, Lost(4, next: 9));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 9);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>
    /// Rust has a test with the same numbers, so that both give the same items. No shared case can show this, since the hub of those always answers rightly. In the second row the
    /// next answer never comes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TenIsNamedAndTwelveComesBehindNine_ReportsIt(bool isAnswered)
    {
        HubReader reader = Reader();
        _hub.Give(Message(9), Message(12));
        await ShouldGiveAsync(reader, 9);
        HubSays(oldest: 4, newest: 10);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        await AskedAsync(2);
        if (isAnswered)
        {
            HubSays(oldest: 4, newest: 12);
        }
        else
        {
            _clock.Advance(s_answerTime - s_second);
        }

        await ShouldReportAsync(reader, reading, isAnswered ? Lost(9, next: 12) : Unproven(9, next: 12));
        await ShouldGiveAsync(reader, 12);

        reader.Close();
    }

    /// <summary>What an earlier answer has shown helps only beside one that counts. Without that, nothing is proven.</summary>
    [Fact]
    public async Task Read_AnAnswerNamedALostEventAndNoneCounts_IsUnproven()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 4, newest: 7);
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        HubFails(QuestionFailure.RightRefused);

        await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        await ShouldGiveAsync(reader, 9);

        reader.Close();
    }

    /// <summary>
    /// The first two answers don't reach 12. The first says that everything before 6 had gone, and the second one, which lags more, doesn't take that back. Their newest event is
    /// the one behind the first jump, so that number shows nothing here.
    /// </summary>
    [Fact]
    public async Task Read_AnAnswerThatDidNotCountNamedAGreaterOldestNumber_ReportsTheJumpOverIt()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Message(12));
        HubSays(oldest: 6, newest: 9);
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 4, newest: 9);
        await WaitsToAskAsync(2 * s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 4, newest: 12);

        await ShouldReportAsync(reader, reading, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        await ShouldGiveAsync(reader, 12);

        reader.Close();
    }

    /// <summary>The greatest number of all answers counts, and not that of the last one, which can lag more than the one before it.</summary>
    [Fact]
    public async Task Read_TwoAnswersThatDidNotCount_TheOneThatShowsMoreCounts()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 1, newest: 7);
        await WaitsToAskAsync(s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 1, newest: 3);
        await WaitsToAskAsync(2 * s_second);
        _clock.Advance(s_second);
        HubSays(oldest: 4, newest: 9);

        await ShouldReportAsync(reader, reading, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);

        reader.Close();
    }

    /// <summary>
    /// The first answer has named event 100. One that ends at 20 is older than that, so it can't clear the jump to 20, though it reaches it. What it says of the oldest event
    /// still counts beside a better one, which doesn't show the loss itself here.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AnAnswerThatNamesLessThanAnEarlierOne_CountsAsNone(bool comesABetterOne)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 0, newest: 100);
        await ShouldGiveAsync(reader, reading, 9);
        _hub.Give(Message(20));
        HubSays(oldest: 10, newest: 20);
        reading = ReadAsync(reader);
        await WaitsToAskAsync(s_second);
        if (comesABetterOne)
        {
            HubSays(oldest: 0, newest: 100);
        }
        _clock.Advance(s_second);
        await AskedAsync(3);
        if (!comesABetterOne)
        {
            _clock.Advance(s_answerTime - s_second);
        }

        await ShouldReportAsync(reader, reading, comesABetterOne ? Lost(9, next: 20) : Unproven(9, next: 20));
        await ShouldGiveAsync(reader, 20);

        reader.Close();
    }

    /// <summary>Nothing new has come to the hub since the first answer, so the second one names the same event. It isn't older for that, and one question is enough.</summary>
    [Fact]
    public async Task Read_AnAnswerThatNamesTheSameNewestEventAgain_Counts()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 0, newest: 100);
        await ShouldGiveAsync(reader, reading, 9);
        _hub.Give(Message(20));
        HubSays(oldest: 0, newest: 100);

        await ShouldGiveAsync(reader, 20);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>The first answer says that the hub holds nothing before 12 any more. The next one, from before that, would make a hole of the jump behind 9.</summary>
    [Fact]
    public async Task Read_ALaterAnswerWithALowerOldestNumber_DoesNotCount()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubSays(oldest: 12, newest: 13);
        await ShouldReportAsync(reader, reading, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        _hub.Give(Message(13));
        HubSays(oldest: 4, newest: 13);

        await ShouldReportAsync(reader, Lost(9, next: 13));
        await ShouldGiveAsync(reader, 13);

        reader.Close();
    }

    /// <summary>The answers at the start say nothing of a later jump that could clear it. But they have named event 8 or 10, and that one doesn't come.</summary>
    [Theory]
    [InlineData(8, 8L)]
    [InlineData(1, null)]
    [InlineData(10, null)]
    [InlineData(1, 10L)]
    public async Task Read_AJumpBehindAStartAtANumber_IsAskedAboutAnew(long newest, long? second)
    {
        HubReader reader = Reader(new Start.AtNumber(7));
        HubSays(oldest: 1, newest);
        long first = second is null ? 7 : 9;
        _hub.Give(Message(first));
        if (second is { } named)
        {
            // The first event is not the start's own number, so the hub is asked at the start too.
            HubSays(oldest: 1, Math.Max(named, 9));
            if (newest is 8)
            {
                await ShouldReportAsync(
                    reader,
                    new Gap(GapReason.StartUnavailable, LastKnown: null, Position(9), Requested: 7)
                );
            }
        }
        await ShouldGiveAsync(reader, first);
        int asked = _question.Asked;
        _hub.Give(Message(12));
        HubSays(oldest: 1, newest: 12);

        if (newest is 10 || second is 10)
        {
            await ShouldReportAsync(reader, Lost(first, next: 12));
        }
        await ShouldGiveAsync(reader, 12);

        _question.Asked.ShouldBe(asked + 1);
        reader.Close();
    }

    /// <summary>The item in place of event 5 speaks of that one alone. What the hub still holds is held against its number, though the program has had only 4.</summary>
    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public async Task Read_AJumpRightBehindAnUnreadableEvent_IsAskedAbout(long oldest, bool isLost)
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Unreadable(5), Message(9));
        await ShouldGiveAsync(reader, 4);
        await ShouldReportAsync(reader, InPlaceOf(5, last: 4));
        _question.Asked.ShouldBe(0);
        HubSays(oldest, newest: 9);

        if (isLost)
        {
            await ShouldReportAsync(reader, Lost(4, next: 9));
        }
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    [Fact]
    public async Task Read_AnUnreadableEventBehindAJump_GetsItsOwnItemBehindTheOtherOne()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Unreadable(9), Message(10));
        await ShouldGiveAsync(reader, 4);
        HubSays(oldest: 9, newest: 10);

        await ShouldReportAsync(reader, Lost(4, next: 9));
        await ShouldReportAsync(reader, InPlaceOf(9, last: 4));
        await ShouldGiveAsync(reader, 10);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The read ends with its error, which is a sign already.</summary>
    [Fact]
    public async Task Read_AFaultyMessageBehindAJump_EndsWithoutAQuestion()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(9, WithoutTime));
        await ShouldGiveAsync(reader, 4);

        LiveError error = new(LiveFault.EnqueuedTimeUnusable, 9, EnqueuedTime: null);
        await ShouldFailAsync(reader, ReadAsync(reader), LiveFailure.Of(error) with { LastSequenceNumber = 4 });

        _question.Asked.ShouldBe(0);
    }

    /// <summary>
    /// Behind a known event, the first jump can stand before the read's first event. The program had that event itself, or it was never delivered, or the program named its offset.
    /// The item names it each time.
    /// </summary>
    [Theory]
    [InlineData("had")]
    [InlineData("not delivered")]
    [InlineData("offset")]
    public async Task Read_AJumpRightBehindTheEventOfTheStart_IsAskedAbout(string what)
    {
        HubReader reader = Reader(
            what switch
            {
                "had" => After(4),
                "not delivered" => After(4) with { MergeTime = null },
                _ => new Start.AfterOffset(Offset),
            }
        );
        _hub.Give(Message(4), Message(9));
        HubSays(oldest: 5, newest: 9);

        await ShouldReportAsync(reader, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The item names the event of the offset, though the program has not had it in this read. An event that the program still has to get, and that can't be read, is no known one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_NoAnswerRightBehindTheEventOfTheStart_NamesItOnlyIfItIsKnown(bool isKnown)
    {
        HubReader reader = Reader(
            isKnown ? new Start.AfterOffset(Offset) : After(4) with { IsDue = true, MergeTime = null }
        );
        _hub.Give(isKnown ? Message(4) : Unreadable(4), Message(9));
        HubFails(QuestionFailure.RightRefused);

        if (!isKnown)
        {
            Gap inPlace = new(
                GapReason.EventUnreadable,
                LastKnown: null,
                NextFound: null,
                UnreadableEvent: Position(4)
            );
            await ShouldReportAsync(reader, inPlace);
        }
        await ShouldReportAsync(
            reader,
            new Gap(GapReason.LiveContinuityUnproven, isKnown ? Position(4) : null, Position(9))
        );
        await ShouldGiveAsync(reader, 9);

        reader.Close();
    }

    /// <summary>That item says that events can be missing up to the first event. It says nothing of the next jump.</summary>
    [Fact]
    public async Task Read_TheHubBeginsBehindTheCheckpoint_ItsItemCoversTheFirstJumpAlone()
    {
        HubReader reader = Reader(After(4));
        _hub.Give(Message(9), Message(12));

        await ShouldReportAsync(reader, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        _question.Asked.ShouldBe(0);
        HubSays(oldest: 10, newest: 12);
        await ShouldReportAsync(reader, Lost(9, next: 12));
        await ShouldGiveAsync(reader, 12);

        reader.Close();
    }

    /// <summary>The first item says only that the event of the checkpoint is probably the same one. So a second one can come right behind it.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    public async Task Read_OnlyTheCheckpointsOffsetDiffers_AJumpBehindItIsAskedAbout(long oldest, bool isLost)
    {
        HubReader reader = Reader(After(4, offset: "another"));
        _hub.Give(Message(4), Message(9));

        await ShouldReportAsync(reader, new Gap(GapReason.PositionUnproven, Position(4), NextFound: null));
        HubSays(oldest, newest: 9);
        if (isLost)
        {
            await ShouldReportAsync(reader, Lost(4, next: 9));
        }
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    public static TheoryData<string, bool> Failures() =>
        new(
            Enum.GetValues<QuestionFailure>()
                .Where(static why => why is not (QuestionFailure.GivenUp or QuestionFailure.NoMemory))
                .Select(static why =>
                    (
                        $"{why}",
                        why
                            is QuestionFailure.NoConnection
                                or QuestionFailure.BrokenOff
                                or QuestionFailure.Busy
                                or QuestionFailure.InternalError
                                or QuestionFailure.InvalidAnswer
                    )
                )
        );

    /// <summary>If another try can help, it follows a second after the beginning of the one before. Otherwise the item comes at once, and no time goes by.</summary>
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Read_TheQuestionFails_AsksAgainIfThatCanHelp(string failure, bool canHelp)
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        _clock.Advance(TimeSpan.FromSeconds(0.4));
        HubFails(Enum.Parse<QuestionFailure>(failure));

        if (canHelp)
        {
            await WaitsToAskAsync(s_second);
            _clock.Advance(TimeSpan.FromSeconds(0.6) - s_tick);
            _question.Asked.ShouldBe(1);
            _clock.Advance(s_tick);
            await AskedAsync(2);
            HubSays(oldest: 4, newest: 9);
        }
        else
        {
            await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
            reading = ReadAsync(reader);
        }
        await ShouldGiveAsync(reader, reading, 9);

        _question.Asked.ShouldBe(canHelp ? 2 : 1);
        reader.Close();
    }

    /// <summary>All tries together have the answer time. After it, each jump of the delivery gets the item, and the read goes on.</summary>
    [Fact]
    public async Task Read_NoAnswerInTime_ReportsEachJumpAndGoesOn()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Message(12));
        for (int tries = 1; tries < 3; tries++)
        {
            HubFails(QuestionFailure.Busy);
            await WaitsToAskAsync(tries * s_second);
            _clock.Advance(s_second);
            await AskedAsync(tries + 1);
        }

        _clock.Advance(s_answerTime - (2 * s_second) - s_tick);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(s_tick);

        await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        // Also if the program takes its time: another answer could not serve this delivery any better.
        _clock.Advance(2 * s_halfAMinute);
        await ShouldReportAsync(reader, Unproven(9, next: 12));
        await ShouldGiveAsync(reader, 12);
        _question.Asked.ShouldBe(3);
        _hub.Give(Message(13));
        await ShouldGiveAsync(reader, 13);
        reader.Close();
    }

    /// <summary>The time can also be over between two questions.</summary>
    [Fact]
    public async Task Read_TheTimeIsOverBetweenTwoQuestions_AsksNoMore()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        TimeSpan late = s_answerTime - TimeSpan.FromSeconds(0.5);
        HubFails(QuestionFailure.Busy);
        await WaitsToAskAsync(s_second);
        _clock.Advance(late);
        await AskedAsync(2);
        HubFails(QuestionFailure.Busy);
        await WaitsToAskAsync(late + s_second);

        _clock.Advance(TimeSpan.FromSeconds(0.5));

        await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>For half a minute the item comes without a question. Such a jump does not make the half minute longer: else a hub with many holes would never be asked again.</summary>
    [Fact]
    public async Task Read_AJumpSoonAfterAQuestionInVain_GetsTheItemWithoutAnother()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubFails(QuestionFailure.RightRefused);
        await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        await ShouldGiveAsync(reader, 9);

        _clock.Advance(s_halfAMinute - s_tick);
        _hub.Give(Message(12));
        await ShouldReportAsync(reader, Unproven(9, next: 12));
        await ShouldGiveAsync(reader, 12);
        _question.Asked.ShouldBe(1);

        _clock.Advance(s_tick);
        _hub.Give(Message(15));
        HubSays(oldest: 12, newest: 15);
        await ShouldGiveAsync(reader, 15);
        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>The program's own exception must not pass for a missing token (decision 0093, point 21), and a lack of memory says nothing of the hub.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheStrategyThrowsOrMemoryIsLacking_EndsTheRead(bool throws)
    {
        RequestEnd token = new(
            RequestEndReason.StrategyThrew,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null,
            new InvalidOperationException("the program's mistake")
        );
        QuestionFailure why = throws ? QuestionFailure.NoToken : QuestionFailure.NoMemory;
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubFails(why, throws ? token : null);

        await ShouldFailAsync(
            reader,
            reading,
            LiveFailure.Of(why, throws ? token : null) with
            {
                LastSequenceNumber = 4,
            }
        );

        _question.Asked.ShouldBe(1);
    }

    /// <summary>The token has not come for another reason. That is the hub's side of it, and the read goes on.</summary>
    [Fact]
    public async Task Read_NoTokenAfterAllTries_ReportsAndGoesOn()
    {
        RequestEnd token = new(RequestEndReason.GivenUp, TimeSpan.Zero, Tries: 1, LastFailure: null, Exception: null);
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync();
        HubFails(QuestionFailure.NoToken, token);

        await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        reader.Close();
    }

    /// <summary>The question belongs to the read. A program that gives its waits up neither ends it nor gives it more time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AProgramThatGivesUpDuringTheQuestion_LosesNothing(bool isAnswered)
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(9));
        await ShouldGiveAsync(reader, 4);
        await GiveUpAsync(reader, () => _question.Asked == 1);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(s_answerTime / 2);
        await GiveUpAsync(reader, static () => true);

        if (isAnswered)
        {
            HubSays(oldest: 9, newest: 9);
            await ShouldReportAsync(reader, Lost(4, next: 9));
        }
        else
        {
            Task<PartitionItem> reading = ReadAsync(reader);
            _clock.Advance(s_answerTime / 2);
            await ShouldReportAsync(reader, reading, Unproven(4, next: 9));
        }
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The next question goes out on its time, also while nobody waits. An answer that has come in time counts, however late the program looks.</summary>
    [Fact]
    public async Task Read_AProgramThatComesBackLongAfterTheAnswer_GetsTheEventWithoutAnItem()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(9));
        await ShouldGiveAsync(reader, 4);
        HubFails(QuestionFailure.Busy);
        await GiveUpAsync(reader, () => _clock.WaitsFor(s_second));
        HubSays(oldest: 4, newest: 9);
        _clock.Advance(s_second);
        await UntilAsync(() => _question.Answered == 2);
        _clock.Advance(2 * s_answerTime);

        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>What is in hand stays there. After it, the read goes on behind it at the next receiver.</summary>
    [Fact]
    public async Task Read_ABreakDuringTheQuestion_NeitherLosesNorRepeatsTheEvent()
    {
        (HubReader reader, Task<PartitionItem> reading) = await AskedAtNineAsync(Unreadable(10));
        _hub.End(s_broken);
        _hub.Give(Message(9), Unreadable(10), Message(11));
        HubSays(oldest: 9, newest: 11);

        await ShouldReportAsync(reader, reading, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        await ShouldReportAsync(reader, InPlaceOf(10, last: 9));
        await ShouldGiveAsync(reader, 11);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(9)]);
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The hub gives event 4 again, so it held that one when the reader came back. What it removes after that is a jump like any other.</summary>
    [Fact]
    public async Task Read_AJumpRightBehindABreak_IsAskedAbout()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, 4);
        _hub.End(s_broken);
        _hub.Give(Message(4), Message(9));
        HubSays(oldest: 5, newest: 9);

        await ShouldReportAsync(reader, Lost(4, next: 9));
        await ShouldGiveAsync(reader, 9);
        reader.Close();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Close_DuringTheQuestionOrBetweenTwo_EndsIt(bool isBetween)
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(9));
        await ShouldGiveAsync(reader, 4);
        if (isBetween)
        {
            HubFails(QuestionFailure.Busy);
        }
        await GiveUpAsync(reader, () => _question.Asked == 1 && (!isBetween || _clock.WaitsFor(s_second)));

        reader.Close();

        _question.Stop.IsCancellationRequested.ShouldBeTrue();
        await UntilAsync(() => _clock.Waiting == 0);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        _question.Asked.ShouldBe(1);
    }
}
