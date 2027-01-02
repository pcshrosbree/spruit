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

    private HubReader Reader(Start start) =>
        new(
            new HubAccess(_hub, _strategy, Limit: null, new StorageMemory(), _clock, _question)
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
    [InlineData("no offset", false, true)]
    public async Task Read_AnEventEndsTheReadBesideTheQuestion_TheQuestionGoesFirst(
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
        await ShouldEndWithAsync(reader, reading, reply);

        (_hub.Openings, _question.Asked).ShouldBe((1, 1));
    }

    /// <summary>Event 5 can't be read, and its number comes once more. The gap item for 5 is due whatever follows.</summary>
    [Fact]
    public async Task Read_TheNumberOfAnUnreadableEventComesAgain_TheQuestionGoesFirst()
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
        await ShouldEndWithAsync(reader, ReadAsync(reader), s_thrown);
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
    public async Task Read_TheFirstEventEndsTheReadBesideTheQuestion_TheQuestionGoesFirst(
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
        await ShouldEndWithAsync(reader, reading, s_thrown);

        (_hub.Openings, _question.Asked).ShouldBe((1, questions));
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
    /// After a break, the next receiver brings an event that ends the read, and the strategy throws as it hears that the receiver has worked. Then nothing is said of that event, also not that event 4 has gone.
    /// </summary>
    [Theory]
    [InlineData("another event 4")]
    [InlineData("5 without a time")]
    [InlineData("no number")]
    public async Task Read_TheStrategyThrowsAtTheProofAfterABreak_EndsWithThatAlone(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BehindFourAsync();
        _strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(
            what switch
            {
                "another event 4" => Message(4, AnHourLater),
                "5 without a time" => Message(5, WithoutTime),
                _ => Message(5, WithoutNumber),
            }
        );

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (failure.Error, failure.Mismatch).ShouldBe((null, null));
        string answered = $"{TryResult.Answered}";
        _strategy.Heard.ShouldBe(["may I, 0 failed", answered, "may I, 0 failed", answered]);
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

        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (failure.Error, failure.Mismatch).ShouldBe((null, null));
        _strategy.Heard.ShouldBe(["may I, 0 failed", $"{TryResult.Answered}"]);
    }

    /// <summary>The read passes over event 5, and that is no sign of a repair. Then 5 comes again, which ends the read. Only now the strategy hears that the receiver has worked, and throws.</summary>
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

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        failure.Error.ShouldBeNull();
        _strategy.Heard.ShouldBe(["may I, 0 failed", $"{TryResult.Answered}"]);
    }
}
