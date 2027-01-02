using System.Reflection;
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
/// The program's own strategy throws, or memory runs out, and beside that comes an event that ends the read too. The first failure is the one that the program hears of, behind the good events that came
/// before the other one.
/// </summary>
public sealed class FirstFailureTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_silence = TimeSpan.FromMinutes(1);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);

    /// <summary>What the strategy threw as the token for a question was fetched. It ends the read (decision 0166, point 6).</summary>
    private static readonly RangeReply s_thrown = new(QuestionWay.Https, QuestionFailure.NoToken)
    {
        Token = new RequestEnd(
            RequestEndReason.StrategyThrew,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null,
            new InvalidOperationException("mine")
        ),
    };

    private static readonly RangeReply s_noMemory = new(QuestionWay.Https, QuestionFailure.NoMemory);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();
    private readonly ScriptedConnector _hub = new();
    private readonly RepliesInOrder _question = new();

    /// <summary>Each reply is there at once, unless the test holds it back, and something else can come together with the question.</summary>
    private sealed class RepliesInOrder : IHubQuestion
    {
        private readonly Queue<(Task<RangeReply> Reply, Action? Happens)> _replies = new();

        public int Asked { get; private set; }

        public void Add(RangeReply reply, Action? happens = null) => Add(Task.FromResult(reply), happens);

        public void Add(Task<RangeReply> reply, Action? happens = null) => _replies.Enqueue((reply, happens));

        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            Asked++;
            (Task<RangeReply> reply, Action? happens) = _replies.Dequeue();
            happens?.Invoke();
            return reply;
        }
    }

    private HubReader Reader(Start start, NotedStrategy? strategy = null) =>
        new(
            new HubAccess(_hub, strategy ?? _strategy, Limit: null, new StorageMemory(), _clock, _question)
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
            start,
            LiveMessages.MostEntries,
            s_answerTime
        );

    private static ReadOnlyMemory<byte> Message(long number, Action<byte[][]>? change = null)
    {
        byte[][] own = LiveMessages.HubsOwn(number);
        change?.Invoke(own);
        return (byte[])[.. Section(0x72, LongMap(own)), .. Section(0x75, Binary(1, 2, 3))];
    }

    private static void WithoutNumber(byte[][] own) => own[1] = Text("x");

    private static void WithoutOffset(byte[][] own) => own[3] = Text("");

    private static void WithoutTime(byte[][] own) => own[5] = Text("x");

    private static void AnHourLater(byte[][] own) => own[5] = LiveMessages.Timestamp(LiveMessages.Time + 3_600_000);

    private static EventPosition Position(long number) => new(number, s_time);

    private static RangeReply Names(long oldest, long newest) =>
        new(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time)));

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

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

    /// <summary>The next item is the error, with nothing in front of it, and behind it the read is over.</summary>
    private async Task<LiveFailure> ShouldFailAsync(HubReader reader, Task<PartitionItem> reading)
    {
        (await reading).ShouldBe(PartitionItem.Failed);
        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
        return failure;
    }

    private async Task ShouldEndWithAsync(HubReader reader, Task<PartitionItem> reading, RangeReply reply)
    {
        LiveFailure failure = await ShouldFailAsync(reader, reading);
        (failure.Question, failure.Tries, failure.Error).ShouldBe((reply.Failure, reply.Token, null));
    }

    /// <summary>The next item is the error for a number that doesn't rise, although something else has failed too (decision 0200).</summary>
    private async Task ShouldEndWithTheSignAsync(HubReader reader, Task<PartitionItem> reading)
    {
        LiveFailure failure = await ShouldFailAsync(reader, reading);
        (failure.Error?.Fault, failure.Question, failure.Tries).ShouldBe(
            (LiveFault.SequenceNumberNotRising, null, null)
        );
    }

    private async Task PassAsync(TimeSpan time)
    {
        await UntilAsync(() => _clock.WaitsFor(TimeSpan.FromTicks(_clock.GetTimestamp()) + time));
        _clock.Advance(time);
    }

    /// <summary>Nothing has come yet. In the first half of the silence, the connection counts as repaired.</summary>
    private async Task FallSilentAsync()
    {
        await PassAsync(LastingReceiver.RepairedAfter);
        await PassAsync(s_silence - LastingReceiver.RepairedAfter);
    }

    /// <summary>Reads event 4. Then nothing comes until the hub is asked.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> BehindFourAsync()
    {
        HubReader reader = Reader(new Start.Earliest());
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        return (reader, ReadAsync(reader));
    }

    /// <summary>The question after a silence fails, and an event comes that ends the read by itself, alone or behind a good one.</summary>
    [Theory]
    [InlineData("no number", false, false)]
    [InlineData("no number", true, false)]
    [InlineData("no offset", false, false)]
    [InlineData("no offset", true, false)]
    [InlineData("a number that doesn't rise", false, false)]
    [InlineData("a number that doesn't rise", true, false)]
    [InlineData("a number that doesn't rise", false, true)]
    [InlineData("no offset", false, true)]
    public async Task Read_AnEventEndsTheReadBesideTheQuestion_OnlyASignGoesFirst(
        string what,
        bool isBehindAGoodOne,
        bool hasNoMemory
    )
    {
        RangeReply reply = hasNoMemory ? s_noMemory : s_thrown;
        ReadOnlyMemory<byte> bad = what switch
        {
            "no number" => Message(6, WithoutNumber),
            "no offset" => Message(isBehindAGoodOne ? 6 : 5, WithoutOffset),
            _ => Message(4),
        };
        _question.Add(reply, () => _hub.Give(isBehindAGoodOne ? [Message(5), bad] : [bad]));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        if (isBehindAGoodOne)
        {
            await ShouldGiveAsync(reader, reading, 5);
            reading = ReadAsync(reader);
        }
        if (what is "a number that doesn't rise")
        {
            await ShouldEndWithTheSignAsync(reader, reading);
        }
        else
        {
            await ShouldEndWithAsync(reader, reading, reply);
        }

        (_hub.Openings, _question.Asked).ShouldBe((1, 1));
    }

    /// <summary>Event 5 can't be read, and its number comes once more. The gap item for 5 is due whatever follows. That the number doesn't rise goes before the question's failure.</summary>
    [Fact]
    public async Task Read_TheNumberOfAnUnreadableEventComesAgain_TheSignGoesFirst()
    {
        ReadOnlyMemory<byte> unreadable = (byte[])
            [.. Section(0x72, LongMap(LiveMessages.HubsOwn(5))), .. Message(5).Span];
        _question.Add(s_thrown, () => _hub.Give(unreadable, Message(5)));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.EventUnreadable, Position(4), NextFound: null, UnreadableEvent: Position(5))
        );
        await ShouldEndWithTheSignAsync(reader, ReadAsync(reader));
    }

    /// <summary>
    /// The strategy has thrown at the question, and at the same moment memory runs out as the receiver's token is renewed. That the strategy throws goes first (decision 0200, point 1). Behind an event, the read ends with that
    /// before it takes anything more from the receiver.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_MemoryRunsOutForATokenBesideTheQuestion_TheStrategyGoesFirst(bool isBehindAnEvent)
    {
        _question.Add(s_thrown, () =>
        {
            if (isBehindAnEvent)
            {
                _hub.Give(Message(5));
            }
            _hub.End(new HubEnding(HubEndingKind.TokenLacksMemory, HubStep.Receiving, Connection: 3));
        });
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        if (isBehindAnEvent)
        {
            await ShouldGiveAsync(reader, reading, 5);
            int calls = _hub.Calls;
            reading = ReadAsync(reader);
            await ShouldEndWithAsync(reader, reading, s_thrown);
            _hub.Calls.ShouldBe(calls);
            return;
        }
        await ShouldEndWithAsync(reader, reading, s_thrown);
    }

    /// <summary>After a break, memory runs out for the next receiver's token before event 4 has come again. The read ends with that, and the strategy hears that this try has failed (decisions 0132, point 7, and 0148, point 1).</summary>
    [Fact]
    public async Task Read_MemoryRunsOutForATokenBeforeThePlaceIsProven_EndsWithThat()
    {
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        _strategy.Heard.Clear();
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);

        _hub.End(new HubEnding(HubEndingKind.TokenLacksMemory, HubStep.Receiving, Connection: 3));

        await Should.ThrowAsync<OutOfMemoryException>(() => reading);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Failed"]);
        (_hub.Openings, _hub.Open, _clock.Waiting).ShouldBe((2, 0, 0));
    }

    /// <summary>A jump in the numbers stands behind the good event 5, and memory runs out for the question about it.</summary>
    [Fact]
    public async Task Read_TheQuestionAtAJumpFailsToo_TheFirstOneGoesFirst()
    {
        _question.Add(s_thrown, () => _hub.Give(Message(5), Message(9)));
        _question.Add(s_noMemory);
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        await ShouldGiveAsync(reader, reading, 5);
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);

        _question.Asked.ShouldBe(2);
    }

    /// <summary>The other way round: the first question has lacked memory, and the strategy throws at the one about the jump. That it throws goes first, whatever was before it (decision 0200, point 1).</summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtAJumpBehindALackOfMemory_TheStrategyGoesFirst()
    {
        _question.Add(s_noMemory, () => _hub.Give(Message(5), Message(9)));
        _question.Add(s_thrown);
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        await ShouldGiveAsync(reader, reading, 5);
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);

        _question.Asked.ShouldBe(2);
    }

    /// <summary>The same if memory runs out before the second question has begun. The strategy's failure goes before that too (decision 0200).</summary>
    [Fact]
    public async Task Read_MemoryRunsOutBehindTheQuestionThatFailed_TheQuestionGoesFirst()
    {
        _question.Add(s_thrown, () => _hub.Give(Message(5), Message(9)));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);
        await ShouldGiveAsync(reader, reading, 5);
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        (_clock.FailsAt, _clock.OnFails) = (_clock.Made + 1, static () => throw new OutOfMemoryException());
#pragma warning restore CA2201, MA0012

        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        (failure.Question, failure.Tries, failure.LastSequenceNumber).ShouldBe((s_thrown.Failure, s_thrown.Token, 5));
        _question.Asked.ShouldBe(1);
    }

    /// <summary>
    /// The question has failed, event 5 has come beside it, and the reader fails as 5 is to come out. The program hears of the question. It hasn't had 5, so the failure doesn't name that one as the last, and a program
    /// that goes on behind the last one doesn't pass over it.
    /// </summary>
    [Fact]
    public async Task Read_TheEventDoesNotComeOut_IsNotNamedAsTheLastOne()
    {
        _question.Add(s_thrown, () => _hub.Give(Message(5)));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        FailsBehindTheNextEvents(reader);
        await PassAsync(s_silence);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        (failure.Tries, failure.LastSequenceNumber, reader.Events.Count).ShouldBe((s_thrown.Token, 4, 0));
    }

    /// <summary>The reader's next step behind the events fails. No other way in is known: nothing there needs memory.</summary>
    internal static void FailsBehindTheNextEvents(object reader) =>
        reader
            .GetType()
            .GetField("_firstCheckpoint", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .SetValue(reader, null);

    /// <summary>The question is still under way as the event comes. Nobody waits for it, so the event's own error ends the read, whatever the strategy does later.</summary>
    [Fact]
    public async Task Read_AnEventEndsTheReadDuringTheQuestion_EndsWithItsError()
    {
        TaskCompletionSource<RangeReply> later = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _question.Add(later.Task, () => _hub.Give(Message(5, WithoutOffset)));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        await PassAsync(s_silence);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Error.ShouldBe(new LiveError(LiveFault.OffsetUnusable, 5, s_time));
        later.SetResult(s_thrown); // So late that nobody waits for it.
    }

    /// <summary>After a break, the first messages of the next receiver end the read. What they show for a gap item is known without the question, so it comes in front of the failure.</summary>
    [Theory]
    [InlineData("another event 4")]
    [InlineData("5 without a time")]
    [InlineData("no number")]
    public async Task Read_TheProofAfterABreakEndsTheReadBesideTheQuestion_TheQuestionGoesFirst(string what)
    {
        ReadOnlyMemory<byte> came = what switch
        {
            "another event 4" => Message(4, AnHourLater),
            "5 without a time" => Message(5, WithoutTime),
            _ => Message(5, WithoutNumber),
        };
        _question.Add(s_thrown, () => _hub.Give(came));
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await PassAsync(s_answerTime);

        if (what is not "no number")
        {
            GapReason reason = what is "another event 4" ? GapReason.PositionMismatch : GapReason.LivePositionMissing;
            await ShouldReportAsync(reader, reading, new Gap(reason, Position(4), NextFound: null));
            reading = ReadAsync(reader);
        }
        await ShouldEndWithAsync(reader, reading, s_thrown);

        _hub.Openings.ShouldBe(2);
    }

    /// <summary>
    /// At a start at a number, the first event ends the read, or the question about what was removed in front of it fails. That question isn't asked if the event ends the read anyway, so no item can say that
    /// something was removed. That the hub has another history is known without it.
    /// </summary>
    /// <param name="what">What the hub gives.</param>
    /// <param name="from">The number of the start. The hub's newest event was 5.</param>
    /// <param name="questions">So often the hub is asked.</param>
    [Theory]
    [InlineData("no number", 3, 2)]
    [InlineData("5 twice", 6, 2)]
    [InlineData("another event 5", 6, 2)]
    [InlineData("another event 5 without an offset", 6, 2)]
    [InlineData("4 without a time", 3, 2)]
    [InlineData("4 without an offset", 3, 2)]
    [InlineData("4", 3, 3)]
    public async Task Read_TheFirstEventEndsTheReadBesideTheQuestion_OnlyASignGoesFirst(
        string what,
        long from,
        int questions
    )
    {
        ReadOnlyMemory<byte>[] came = what switch
        {
            "no number" => [Message(3, WithoutNumber)],
            "5 twice" => [Message(5), Message(5)],
            "another event 5" => [Message(5, AnHourLater)],
            "another event 5 without an offset" => [Message(5, AnHourLater + (Action<byte[][]>)WithoutOffset)],
            "4 without a time" => [Message(4, WithoutTime)],
            "4 without an offset" => [Message(4, WithoutOffset)],
            _ => [Message(4)],
        };
        _question.Add(Names(1, 5));
        _question.Add(s_thrown, () => _hub.Give(came));
        // Only a good event needs this one, and then it fails for another reason.
        _question.Add(what is "4" ? new RangeReply(QuestionWay.Https, QuestionFailure.RightRefused) : Names(4, 9));
        HubReader reader = Reader(new Start.AtNumber(from));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();

        if (what.StartsWith("another event 5", StringComparison.Ordinal))
        {
            await ShouldReportAsync(
                reader,
                reading,
                new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
            );
            reading = ReadAsync(reader);
        }
        if (what is "5 twice")
        {
            await ShouldEndWithTheSignAsync(reader, reading);
        }
        else
        {
            await ShouldEndWithAsync(reader, reading, s_thrown);
        }

        (_hub.Openings, _question.Asked).ShouldBe((1, questions));
    }

    /// <summary>The hub's first answer has named 3, at which the read starts, and its first event is 4. So 3 is gone. That is said, and then the question's failure comes, whatever is wrong with 4 (decision 0200, point 5).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheFirstEventEndsTheReadAndANamedOneIsGone_SaysSoFirst(bool hasTime)
    {
        _question.Add(Names(1, 3));
        _question.Add(s_thrown, () => _hub.Give(Message(4, hasTime ? WithoutOffset : WithoutTime)));
        HubReader reader = Reader(new Start.AtNumber(3));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();

        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.StartUnavailable, LastKnown: null, hasTime ? Position(4) : null, Requested: 3)
        );
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);

        _question.Asked.ShouldBe(2);
    }

    /// <summary>If the first event is a good one, it comes out with its gap item, and the read ends only then.</summary>
    [Fact]
    public async Task Read_AGoodFirstEventComesBesideTheQuestion_GoesFirstWithItsItem()
    {
        _question.Add(Names(1, 5));
        _question.Add(s_thrown, () => _hub.Give(Message(4)));
        _question.Add(Names(4, 9));
        HubReader reader = Reader(new Start.AtNumber(3));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();

        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.StartUnavailable, LastKnown: null, Position(4), Requested: 3)
        );
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);
    }

    /// <summary>
    /// The connection breaks a second before the silence is over. So the next receiver isn't repaired yet as the question fails, and the strategy throws once more as the first event comes. The question
    /// was first.
    /// </summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtTheQuestionAndAtTheRepair_TheQuestionGoesFirst()
    {
        TimeSpan second = TimeSpan.FromSeconds(1);
        _question.Add(Names(1, 5));
        _question.Add(s_thrown, () => _hub.Give(Message(6)));
        HubReader reader = Reader(new Start.AtNumber(6));
        Task<PartitionItem> reading = ReadAsync(reader);
        await PassAsync(LastingReceiver.RepairedAfter);
        await UntilAsync(() => _clock.WaitsFor(s_silence));
        _clock.Advance(s_silence - LastingReceiver.RepairedAfter - second);
        _strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await PassAsync(second);

        await ShouldEndWithAsync(reader, reading, s_thrown);

        _strategy.Heard.Last().ShouldBe($"{TryResult.Answered}");
    }

    /// <summary>
    /// The same, and the question has failed for a lack of memory. The strategy's own failure goes before that. But if the strategy's exception holds a lack of memory too, both are one, and the question was first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheQuestionLacksMemoryAndTheStrategyThrows_ALackInsideCountsAsOne(bool holdsLack)
    {
        TimeSpan second = TimeSpan.FromSeconds(1);
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        NotedStrategy strategy = new()
        {
            Mistake = new InvalidOperationException("mine", holdsLack ? new OutOfMemoryException() : null),
        };
#pragma warning restore CA2201, MA0012
        _question.Add(Names(1, 5));
        _question.Add(s_noMemory, () => _hub.Give(Message(6)));
        HubReader reader = Reader(new Start.AtNumber(6), strategy);
        Task<PartitionItem> reading = ReadAsync(reader);
        await PassAsync(LastingReceiver.RepairedAfter);
        await UntilAsync(() => _clock.WaitsFor(s_silence));
        _clock.Advance(s_silence - LastingReceiver.RepairedAfter - second);
        strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await PassAsync(second);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        (failure.Question, failure.Tries?.Exception).ShouldBe(
            holdsLack ? (QuestionFailure.NoMemory, null) : ((QuestionFailure?)null, strategy.Mistake)
        );
    }

    /// <summary>What the strategy throws as it hears of a refused place carries the refusal too. It is the strategy's failure all the same: the refusal stands for itself beside it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rank_TheStrategyThrewAtARefusedPlace_IsTheStrategys(bool isTheRefusalItself)
    {
        HubEnding refused = new(HubEndingKind.PlaceRefused, HubStep.OpeningLink);

        LiveFailure failure = isTheRefusalItself
            ? LiveFailure.Of(refused)
            : LiveFailure.Of(refused, s_thrown.Token.GetValueOrDefault());

        failure.Rank.ShouldBe(isTheRefusalItself ? FailureRank.Sign : FailureRank.Strategy);
    }

    /// <summary>At a start at a number, the hub answers the opening with a refusal of the right to read, and the strategy throws as it hears of that. Such a refusal is no sign of another history.</summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtAFinalAnswerBehindAQuestion_EndsWithThat()
    {
        _strategy.ThrowsIn = "Ended";
        _question.Add(Names(1, 5));
        _hub.Refuses = new HubEnding(HubEndingKind.RightRefused, HubStep.OpeningLink);
        HubReader reader = Reader(new Start.AtNumber(3));

        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
    }

    /// <summary>The read goes on from a checkpoint at 4. The hub has another event there, or a later one, which is good. Each has its item, and the good one comes out behind it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheCheckEndsTheReadBesideTheQuestion_TheQuestionGoesFirst(bool isAnother)
    {
        _question.Add(s_thrown, () => _hub.Give(isAnother ? Message(4, AnHourLater) : Message(6)));
        HubReader reader = Reader(
            new Start.Resume(new Reference(Position(4), Offset), IsDue: false, MergeTime: s_time, PastUnreadable: false)
        );
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();

        await ShouldReportAsync(
            reader,
            reading,
            isAnother
                ? new Gap(GapReason.PositionMismatch, Position(4), NextFound: null)
                : new Gap(GapReason.LivePositionMissing, Position(4), Position(6))
        );
        if (!isAnother)
        {
            await ShouldGiveAsync(reader, ReadAsync(reader), 6);
        }
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);
    }

    /// <summary>
    /// After a break, the next receiver brings an event that ends the read, and the strategy throws as it hears that the receiver has worked. Then nothing is said of that event. That event 4 has gone is known by
    /// then, and comes first (decision 0200, point 5).
    /// </summary>
    [Theory]
    [InlineData("5 without a time")]
    [InlineData("no number")]
    public async Task Read_TheStrategyThrowsAtTheProofAfterABreak_EndsWithThatBehindWhatIsDue(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        _strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(
            what switch
            {
                "5 without a time" => Message(5, WithoutTime),
                _ => Message(5, WithoutNumber),
            }
        );

        if (what is "5 without a time")
        {
            await ShouldReportAsync(
                reader,
                reading,
                new Gap(GapReason.LivePositionMissing, Position(4), NextFound: null)
            );
            reading = ReadAsync(reader);
        }
        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (failure.Error, failure.Mismatch).ShouldBe((null, null));
        string answered = $"{TryResult.Answered}";
        _strategy.Heard.ShouldBe(["may I, 0 failed", answered, "may I, 0 failed", answered]);
    }

    /// <summary>
    /// The same, and the event shows that the partition may have another history. At another event 4, the gap item says so, and the strategy's failure comes behind it. At a number that falls, only the error says so,
    /// and the strategy's failure gives way (decision 0200).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheStrategyThrowsAtASignAfterABreak_TheSignComesFirst(bool isAnother)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        _strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(isAnother ? Message(4, AnHourLater) : Message(3));

        if (isAnother)
        {
            await ShouldReportAsync(reader, reading, new Gap(GapReason.PositionMismatch, Position(4), NextFound: null));
            reading = ReadAsync(reader);
        }
        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Mismatch.ShouldBeNull();
        LiveFault? falls = isAnother ? null : LiveFault.SequenceNumberNotRising;
        (failure.Error?.Fault, failure.Tries?.Exception).ShouldBe((falls, isAnother ? _strategy.Mistake : null));
    }

    /// <summary>
    /// The first event of a start by a question shows that the connection works, and ends the read. The strategy hears of the first, and throws. The program hears of that, as at any other start.
    /// </summary>
    [Theory]
    [InlineData("no number")]
    [InlineData("another event 5")]
    [InlineData("no time at a time")]
    public async Task Read_TheStrategyThrowsAtAFirstEventThatEndsTheRead_EndsWithThat(string what)
    {
        _strategy.ThrowsIn = "Ended";
        _question.Add(Names(1, 5));
        HubReader reader = Reader(what is "no time at a time" ? new Start.AtTime(s_time) : new Start.AtNumber(6));
        _hub.Give(
            what switch
            {
                "no number" => [Message(6, WithoutNumber)],
                "another event 5" => [Message(5, AnHourLater)],
                _ => [Message(5, WithoutTime)],
            }
        );

        if (what is "another event 5")
        {
            await ShouldReportAsync(
                reader,
                ReadAsync(reader),
                new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
            );
        }
        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (failure.Error, failure.Mismatch).ShouldBe((null, null));
        _strategy.Heard.ShouldBe(["may I, 0 failed", $"{TryResult.Answered}"]);
    }

    /// <summary>
    /// The read passes over event 5, and that is no sign of a repair. Then 5 comes again, which ends the read. Only now the strategy hears that the receiver has worked, and throws. The number that doesn't rise
    /// goes before that.
    /// </summary>
    [Fact]
    public async Task Read_TheStrategyThrowsBehindAnEventThatIsPassedOver_HearsOfTheNextOneOnly()
    {
        _strategy.ThrowsIn = "Ended";
        _question.Add(Names(1, 5));
        HubReader reader = Reader(new Start.AtNumber(6));
        _hub.Give(Message(5));
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 2);
        _strategy.Heard.ShouldBe(["may I, 0 failed"]);
        _hub.Give(Message(5));

        await ShouldEndWithTheSignAsync(reader, reading);

        _strategy.Heard.ShouldBe(["may I, 0 failed", $"{TryResult.Answered}"]);
    }
}
