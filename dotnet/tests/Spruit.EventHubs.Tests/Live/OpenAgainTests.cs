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
/// A live read whose connection breaks (decision 0110). If the hub gives again what it had given before, the read goes on, and the program hears nothing of the break. These tests
/// show that, and most of the ways in which the read ends. What follows if the hub has removed events meanwhile, <see cref="LostPlaceTests"/> show.
/// </summary>
public sealed class OpenAgainTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_halfAMinute = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);
    private static readonly HubEnding s_busy = new(HubEndingKind.Busy, HubStep.OpeningLink, HubCondition.ServerBusy, 3);
    private static readonly HubEnding s_silent = new(HubEndingKind.GivenUp, HubStep.Receiving, Connection: 3);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();
    private readonly ScriptedConnector _hub = new();

    private HubReader Reader(Start? start = null, IHubQuestion? question = null, TimeSpan? answerTime = null) =>
        new(
            new HubAccess(_hub, _strategy, s_limit, new StorageMemory(), _clock, question ?? new NothingConfirmed()),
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
            answerTime: answerTime ?? s_halfAMinute
        );

    private static RangeReply Says(PartitionRange? range) => new(QuestionWay.Https, new RangeAnswer(range));

    private static byte[] Annotations(long number, TimeSpan later, string offset)
    {
        byte[][] own = LiveMessages.HubsOwn(number);
        own[3] = Text(offset);
        own[5] = LiveMessages.Timestamp((s_time + later).ToUnixTimeMilliseconds());
        return Section(0x72, LongMap(own));
    }

    private static ReadOnlyMemory<byte> Message(long number, TimeSpan later = default, string offset = Offset) =>
        (byte[])[.. Annotations(number, later, offset), .. Section(0x75, Binary(1, 2, 3))];

    /// <summary>One that cannot be read, and says which event it is: it has the annotations twice.</summary>
    private static ReadOnlyMemory<byte> Unreadable(long number, TimeSpan later = default, string offset = Offset) =>
        (byte[])[.. Annotations(number, later, offset), .. Message(number, later, offset).Span];

    private static Reference Event(long number, TimeSpan later = default, string offset = Offset) =>
        new(new EventPosition(number, s_time + later), offset);

    private static Start.Resume After(long number) =>
        new(Event(number), IsDue: false, MergeTime: s_time, PastUnreadable: false);

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

    private static async Task ShouldGiveAsync(HubReader reader, params long[] numbers) =>
        await ShouldGiveAsync(reader, ReadAsync(reader), numbers);

    private static async Task ShouldGiveAsync(HubReader reader, Task<PartitionItem> reading, params long[] numbers)
    {
        (await reading).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static async Task ShouldReportAsync(HubReader reader, long number)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        (reader.Gap.Reason, reader.Gap.UnreadableEvent?.SequenceNumber).ShouldBe((GapReason.EventUnreadable, number));
    }

    private Task ShouldFailAsync(HubReader reader, LiveFailure failure) =>
        ShouldFailAsync(reader, ReadAsync(reader), failure);

    /// <summary>The read ends with this, and leaves nothing open.</summary>
    private async Task ShouldFailAsync(HubReader reader, Task<PartitionItem> reading, LiveFailure failure)
    {
        (await reading).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(failure);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        ShouldHaveNothingLeft();
    }

    private void ShouldHaveNothingLeft()
    {
        _hub.Open.ShouldBe(0);
        _hub.MostOpen.ShouldBeLessThanOrEqualTo(1);
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>A read that has had the event 5 as its last one, and whose connection has broken behind it.</summary>
    private async Task<HubReader> BrokenBehindFiveAsync()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(5));
        await ShouldGiveAsync(reader, 4, 5);
        _hub.End(s_broken);
        return reader;
    }

    /// <summary>Once somebody waits until this moment, it comes.</summary>
    private async Task GoToAsync(TimeSpan moment)
    {
        await UntilAsync(() => _clock.WaitsFor(moment));
        _clock.Advance(moment - _clock.GetElapsedTime(0));
    }

    /// <summary>
    /// Until the reader has asked its receiver so often. By then it waits there, and the time for that runs. The opening before it had a time of its own, which can end at
    /// the same moment.
    /// </summary>
    private Task AskedAsync(int calls) => UntilAsync(() => _hub.Calls == calls);

    private Task HeardAsync(int calls) => UntilAsync(() => _strategy.Heard.Count >= calls);

    [Fact]
    public async Task Read_TheHubGivesTheLastEventAgain_GoesOnBehindIt()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(5), Message(6), Message(7));
        _hub.Give(Message(8));

        await ShouldGiveAsync(reader, 6, 7);
        await ShouldGiveAsync(reader, 8);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5)]);
        (_hub.Open, _hub.MostOpen).ShouldBe((1, 1));
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Answered", "may I, 0 failed", "Answered"]);
    }

    /// <summary>The last event can come alone, and the next one later.</summary>
    [Fact]
    public async Task Read_TheLastEventComesAlone_WaitsForTheNextOne()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(5));
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(4);
        reading.IsCompleted.ShouldBeFalse();

        _hub.Give(Message(6));

        await ShouldGiveAsync(reader, reading, 6);
    }

    [Fact]
    public async Task Read_MessagesThatHadCome_GoBeforeTheNextOpening()
    {
        HubReader reader = Reader();
        _hub.Give(Message(1));
        _hub.Give(Message(2), Message(3));
        _hub.End(s_broken);
        _hub.Give(Message(3), Message(4));

        await ShouldGiveAsync(reader, 1);
        await ShouldGiveAsync(reader, 2, 3);
        _hub.Openings.ShouldBe(1);
        await ShouldGiveAsync(reader, 4);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(3)]);
    }

    /// <summary>Only the offset differs. What follows from another number or another time, <see cref="LostPlaceTests"/> show.</summary>
    [Fact]
    public async Task Read_TheHubGivesTheLastEventWithAnotherOffset_EndsWithBoth()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(5, offset: "101"), Message(8));

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(new PlaceLost(Event(5), Event(5, offset: "101"))) with
            {
                LastSequenceNumber = 5,
            }
        );

        _hub.Openings.ShouldBe(2);
    }

    /// <summary>The program has had the event, so nothing is missing (decision 0113, points 3 and 8).</summary>
    [Fact]
    public async Task Read_TheLastEventCanNoLongerBeRead_GoesOnAndSaysNothing()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Unreadable(5), Message(6));

        await ShouldGiveAsync(reader, 6);
    }

    [Fact]
    public async Task Read_TheHubRefusesThePlaceOfTheLastEvent_EndsAndAsksForNoOther()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Next.Enqueue(
            new HubEnding(HubEndingKind.PlaceRefused, HubStep.OpeningLink, HubCondition.ArgumentError, 3)
        );

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(new PlaceLost(Event(5), Found: null)) with
            {
                LastSequenceNumber = 5,
            }
        );

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5)]);
    }

    /// <summary>A receiver without the last event is a failed try once its time is over, and not before.</summary>
    [Fact]
    public async Task Read_TheLastEventDoesNotComeInTime_ClosesAndTriesAgain()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(3);
        _clock.Advance(s_halfAMinute - s_tick);
        (_hub.Open, _hub.Openings).ShouldBe((1, 2));

        _clock.Advance(s_tick);
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(5), Message(6));

        await ShouldGiveAsync(reader, reading, 6);
        _hub.MostOpen.ShouldBe(1);
        _strategy.Heard.ShouldBe([
            "may I, 0 failed",
            "Answered",
            "may I, 0 failed",
            "Failed",
            "may I, 1 failed: NoAnswer",
            "Answered",
        ]);
    }

    /// <summary>One field is missing each time.</summary>
    [Theory]
    [InlineData(0, nameof(LiveFault.SequenceNumberUnusable))]
    [InlineData(2, nameof(LiveFault.OffsetUnusable))]
    [InlineData(4, nameof(LiveFault.EnqueuedTimeUnusable))]
    public async Task Read_AMessageThatNamesNoEvent_EndsWithItsError(int without, string fault)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        byte[][] own = LiveMessages.HubsOwn(5);
        byte[] annotations = Section(0x72, LongMap([.. own[..without], .. own[(without + 2)..]]));
        _hub.Give((byte[])[.. annotations, .. Section(0x75, Binary(1))], Message(6));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        reader.Failure.ShouldNotBeNull().Error.ShouldNotBeNull().Fault.ToString().ShouldBe(fault);
        _hub.Openings.ShouldBe(2);
        ShouldHaveNothingLeft();
    }

    /// <summary>The strategy hears of each failure by its name, and says how long each wait is.</summary>
    [Fact]
    public async Task Read_AnOpeningThatFails_IsTriedAgainAfterTheStrategysWait()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.Wait = TimeSpan.FromSeconds(4);
        _hub.Next.Enqueue(s_busy);
        _hub.Give(Message(5), Message(6));
        Task<PartitionItem> reading = ReadAsync(reader);

        await GoToAsync(TimeSpan.FromSeconds(4));
        await UntilAsync(() => _clock.WaitsFor(TimeSpan.FromSeconds(8)));
        _hub.Openings.ShouldBe(2);
        _clock.Advance(TimeSpan.FromSeconds(4));

        await ShouldGiveAsync(reader, reading, 6);
        _hub.Openings.ShouldBe(3);
        _strategy.Heard.ShouldBe([
            "may I, 0 failed",
            "Answered",
            "may I, 0 failed",
            "Failed",
            "may I, 1 failed: Busy",
            "Answered",
        ]);
    }

    /// <summary>
    /// Without a token or a name there is another try only if each has worked for this hub before (decision 0110, point 9). An opening that fails further on has shown it
    /// too.
    /// </summary>
    [Theory]
    [InlineData(null, nameof(HubEndingKind.NoToken), nameof(HubStep.SignIn), false)]
    [InlineData(null, nameof(HubEndingKind.NotFound), nameof(HubStep.Name), false)]
    [InlineData(nameof(HubStep.Name), nameof(HubEndingKind.NoToken), nameof(HubStep.SignIn), true)]
    [InlineData(nameof(HubStep.Name), nameof(HubEndingKind.NotFound), nameof(HubStep.Name), false)]
    [InlineData(nameof(HubStep.Tcp), nameof(HubEndingKind.NoToken), nameof(HubStep.SignIn), true)]
    [InlineData(nameof(HubStep.Tcp), nameof(HubEndingKind.NotFound), nameof(HubStep.Name), true)]
    [InlineData(nameof(HubStep.Receiving), nameof(HubEndingKind.NoToken), nameof(HubStep.SignIn), true)]
    [InlineData(nameof(HubStep.Receiving), nameof(HubEndingKind.NotFound), nameof(HubStep.Name), true)]
    public async Task Read_WithoutATokenOrAName_TriesAgainOnlyIfItHasWorked(
        string? gotTo,
        string kind,
        string step,
        bool goesOn
    )
    {
        HubReader reader = Reader();
        if (gotTo is nameof(HubStep.Receiving))
        {
            _hub.Next.Enqueue(null);
            _hub.End(s_broken);
        }
        else if (gotTo is not null)
        {
            // A name server that gives no answer. It is asked only once the token is there.
            _hub.Next.Enqueue(new HubEnding(HubEndingKind.GivenUp, Enum.Parse<HubStep>(gotTo)));
        }
        _hub.Next.Enqueue(new HubEnding(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubStep>(step)));
        _hub.Give(Message(1));

        (await ReadAsync(reader)).ShouldBe(goesOn ? PartitionItem.Events : PartitionItem.Failed);

        (reader.Failure?.Tries?.Reason).ShouldBe(goesOn ? null : RequestEndReason.Failed);
    }

    /// <summary>The first opening of a read is tried again like any other (decision 0110, point 2).</summary>
    [Fact]
    public async Task Read_TheFirstOpeningFails_IsTriedAgain()
    {
        _hub.Next.Enqueue(s_busy);
        _hub.Give(Message(1));

        await ShouldGiveAsync(Reader(), 1);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.Beginning]);
    }

    /// <summary>An open receiver without the last event does not stop the time for all tries.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheTimeForAllTriesIsOver_SaysHowLongAndHowOften(bool opens)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.IsSilent = !opens;
        Task<PartitionItem> reading = ReadAsync(reader);

        for (int n = 1; n <= 10; n++)
        {
            reading.IsCompleted.ShouldBeFalse();
            // The read takes what comes while it asks the hub, so each silent receiver before this one was called twice.
            await UntilAsync(() => opens ? _hub.Calls == (2 * n) + 1 : _hub.Openings == n + 1);
            await GoToAsync(s_halfAMinute * n);
        }

        await ShouldFailAsync(
            reader,
            reading,
            LiveFailure.Of(
                opens ? s_silent : ScriptedConnector.GivenUp,
                new RequestEnd(RequestEndReason.TimeIsUp, s_limit, Tries: 10, RetryFailure.NoAnswer)
            ) with
            {
                LastSequenceNumber = 5,
            }
        );
        _hub.Openings.ShouldBe(11);
    }

    [Fact]
    public async Task Read_TheStrategyGivesUp_EndsAtOnceWithTheLastFailure()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.Most = 2;
        _hub.Next.Enqueue(s_broken with { Step = HubStep.Tcp });
        _hub.Next.Enqueue(s_busy);

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(
                s_busy,
                new RequestEnd(RequestEndReason.GivenUp, TimeSpan.Zero, Tries: 2, RetryFailure.Busy)
            ) with
            {
                LastSequenceNumber = 5,
            }
        );
    }

    /// <summary>Only a person can mend these, so there is no other try: neither if an open receiver ends so, nor if the next one does not open.</summary>
    [Theory]
    [InlineData(nameof(HubEndingKind.AnotherReader))]
    [InlineData(nameof(HubEndingKind.RightRefused))]
    [InlineData(nameof(HubEndingKind.TokenRefused))]
    [InlineData(nameof(HubEndingKind.NotFound))]
    [InlineData(nameof(HubEndingKind.BadAnswer))]
    public async Task Read_AnEndingThatIsFinal_EndsAtOnce(string kind)
    {
        HubEnding atTheOpening = new(Enum.Parse<HubEndingKind>(kind), HubStep.OpeningLink, Connection: 3);
        HubEnding whileOpen = atTheOpening with { Step = HubStep.Receiving };
        HubReader open = Reader();
        _hub.Give(Message(1));
        _hub.End(whileOpen);
        await ShouldGiveAsync(open, 1);
        await ShouldFailAsync(open, LiveFailure.Of(whileOpen) with { LastSequenceNumber = 1 });
        _hub.Openings.ShouldBe(1);

        HubReader broken = await BrokenBehindFiveAsync();
        _hub.Next.Enqueue(atTheOpening);
        await ShouldFailAsync(broken, LiveFailure.Of(atTheOpening) with { LastSequenceNumber = 5 });
        _strategy.Heard.Last().ShouldBe("Answered");
        _hub.Openings.ShouldBe(3);
    }

    [Theory]
    [InlineData(nameof(HubEndingKind.Busy))]
    [InlineData(nameof(HubEndingKind.TooManyReaders))]
    [InlineData(nameof(HubEndingKind.ConnectionFailed))]
    [InlineData(nameof(HubEndingKind.ConnectionLacksMemory))]
    [InlineData(nameof(HubEndingKind.ClosedWithoutError))]
    [InlineData(nameof(HubEndingKind.TokenRanOut))]
    [InlineData(nameof(HubEndingKind.Other))]
    public async Task Read_AnyOtherEnding_OpensAgain(string kind)
    {
        HubEnding ending = new(Enum.Parse<HubEndingKind>(kind), HubStep.Receiving, Connection: 3);
        HubReader reader = Reader();
        _hub.Give(Message(5));
        _hub.End(ending);
        _hub.Next.Enqueue(null);
        _hub.Next.Enqueue(ending with { Step = HubStep.OpeningLink });
        _hub.Give(Message(5), Message(6));

        await ShouldGiveAsync(reader, 5);
        await ShouldGiveAsync(reader, 6);

        _hub.Openings.ShouldBe(3);
    }

    /// <summary>
    /// The connection counts as repaired with a new event, or when the receiver has been open for 30 seconds. Only then does the next break have the full time again.
    /// </summary>
    [Theory]
    [InlineData("event", 10)]
    [InlineData("time", 10)]
    [InlineData("a tick less", 11)]
    public async Task Read_ASecondBreak_HasTheFullTimeOnlyAfterARepair(string between, long tries)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        Task<PartitionItem> reading = ReadAsync(reader);
        // Each silent receiver is called twice: the read takes what comes while it asks the hub about the silence.
        await AskedAsync(3);
        await GoToAsync(s_halfAMinute);
        await AskedAsync(5);
        await GoToAsync(s_halfAMinute * 2);
        await AskedAsync(7);
        _hub.Give(Message(5));
        await AskedAsync(8);
        TimeSpan began = s_halfAMinute * 2;
        if (between is "event")
        {
            _hub.Give(Message(6));
            await ShouldGiveAsync(reader, reading, 6);
            reading = ReadAsync(reader);
        }
        else if (between is "time")
        {
            began += s_halfAMinute;
            await GoToAsync(began);
            await HeardAsync(8);
        }
        else
        {
            began += s_halfAMinute - s_tick;
            _clock.Advance(s_halfAMinute - s_tick);
        }

        _hub.IsSilent = true;
        _hub.End(s_broken);
        TimeSpan left = between is "a tick less" ? s_limit - (s_halfAMinute * 2) : s_limit;
        for (TimeSpan gone = s_halfAMinute; gone <= left; gone += s_halfAMinute)
        {
            await GoToAsync(began + gone);
        }

        (await reading).ShouldBe(PartitionItem.Failed);
        RequestEnd end = reader.Failure.ShouldNotBeNull().Tries.ShouldNotBeNull();
        (end.Reason, end.Elapsed, end.Tries).ShouldBe((RequestEndReason.TimeIsUp, s_limit, tries));
        ShouldHaveNothingLeft();
    }

    /// <summary>
    /// A connection that breaks each time before it is repaired does not go on for ever. It makes no difference whether the last event has come back by then.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ABreakBeforeEachRepair_EndsWhenTheTimeIsOver(bool comesBack)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        Task<PartitionItem> reading = ReadAsync(reader);
        TimeSpan each = TimeSpan.FromSeconds(29);

        for (int n = 0; n < 10; n++)
        {
            await AskedAsync(3 + (comesBack ? 2 * n : n));
            _clock.Advance(each);
            if (comesBack)
            {
                _hub.Give(Message(5));
            }
            _hub.End(s_broken);
        }
        await AskedAsync(comesBack ? 23 : 13);
        await GoToAsync(s_limit);

        await ShouldFailAsync(
            reader,
            reading,
            LiveFailure.Of(
                s_silent,
                new RequestEnd(RequestEndReason.TimeIsUp, s_limit, Tries: 11, RetryFailure.BrokenOff)
            ) with
            {
                LastSequenceNumber = 5,
            }
        );
    }

    /// <summary>The hub had not given the event of the start, so the start is made again, with its own rules.</summary>
    [Fact]
    public async Task Read_ABreakBeforeTheEventOfTheStart_MakesTheStartAgain()
    {
        HubReader reader = Reader(After(5));
        _hub.End(s_broken);
        _hub.Give(Message(5, offset: "101"), Message(6));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        reader.Gap.Reason.ShouldBe(GapReason.PositionUnproven);
        await ShouldGiveAsync(reader, 6);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
    }

    /// <summary>The hub's first event is the one behind which the read begins. The program has had it, so it is no repair, and a break behind it has no new time.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_TheEventThatTheProgramHas_IsNoRepair(bool hasNewOne)
    {
        HubReader reader = Reader(After(5));
        _hub.Next.Enqueue(s_busy);
        _hub.Give(hasNewOne ? [Message(5), Message(6)] : [Message(5)]);

        (await SoonAsync(reader.CheckAsync(Cancel).AsTask())).Outcome.ShouldBe(PlaceOutcome.Passed);

        _strategy.Heard.Last().ShouldBe(hasNewOne ? "Answered" : "may I, 1 failed: Busy");
        if (!hasNewOne)
        {
            _hub.End(s_broken);
            _hub.Give(Message(5), Message(6));
        }
        await ShouldGiveAsync(reader, 6);
        _strategy
            .Heard.TakeLast(3)
            .ShouldBe(["Failed", hasNewOne ? "may I, 1 failed: Busy" : "may I, 2 failed: BrokenOff", "Answered"]);
        _strategy.Numbers.Distinct().Count().ShouldBe(1);
    }

    /// <summary>The check at a switch: each receiver opens and breaks before the hub has given anything.</summary>
    [Fact]
    public async Task Check_EachReceiverBreaksAtOnce_SaysHowOftenItWasTried()
    {
        HubReader reader = Reader(After(5));
        _strategy.Most = 3;
        for (int n = 0; n < 3; n++)
        {
            _hub.End(s_broken);
        }

        PlaceCheck check = await SoonAsync(reader.CheckAsync(Cancel).AsTask());

        RequestEnd end = new(RequestEndReason.GivenUp, TimeSpan.Zero, Tries: 3, RetryFailure.BrokenOff);
        check.ShouldBe(new PlaceCheck(PlaceOutcome.Failed, Failure: LiveFailure.Of(s_broken, end)));
        await ShouldFailAsync(reader, LiveFailure.Of(s_broken, end));
    }

    /// <summary>
    /// The hub had given the event of the start. From then on its own copy has to come back, also if the start had it with another offset, as after files of another
    /// region.
    /// </summary>
    [Theory]
    [InlineData(Offset, Offset)]
    [InlineData("101", "101")]
    [InlineData("101", Offset)]
    public async Task Read_ABreakBehindTheEventOfTheStart_ComparesWithTheHubsOwnCopy(string first, string second)
    {
        HubReader reader = Reader(After(5));
        _hub.Give(Message(5, offset: first));
        (await SoonAsync(reader.CheckAsync(Cancel).AsTask())).Failure.ShouldBeNull();
        if (first is not Offset)
        {
            (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
            reader.Gap.Reason.ShouldBe(GapReason.PositionUnproven);
        }
        _hub.End(s_broken);
        _hub.Give(Message(5, offset: second), Message(6));

        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            await ShouldGiveAsync(reader, 6);
        }
        else
        {
            await ShouldFailAsync(
                reader,
                LiveFailure.Of(new PlaceLost(Event(5, offset: first), Event(5, offset: second)))
            );
        }
        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
    }

    /// <summary>The program is still owed the event of the start.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ABreakWithAnEventThatIsOwed_GivesItOnce(bool hadCome)
    {
        HubReader reader = Reader(new Start.AtOffset(Offset));
        if (hadCome)
        {
            _hub.Give(Message(5));
        }
        _hub.End(s_broken);
        _hub.Give(Message(5), Message(6));

        if (hadCome)
        {
            await ShouldGiveAsync(reader, 5);
            await ShouldGiveAsync(reader, 6);
        }
        else
        {
            await ShouldGiveAsync(reader, 5, 6);
        }
        _hub.Places.ShouldBe([HubPlace.At(Offset), hadCome ? HubPlace.At(5) : HubPlace.At(Offset)]);
    }

    /// <summary>A quiet partition is no failure, however long it is quiet. A break before its first event makes the start again.</summary>
    [Fact]
    public async Task Read_AQuietPartition_WaitsForHoursAndBeginsAgainAfterABreak()
    {
        HubReader reader = Reader();
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(1);
        await GoToAsync(s_halfAMinute);
        await AskedAsync(2);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Answered"]);
        _clock.Waiting.ShouldBe(1, "the silence has an end");
        _clock.Advance(TimeSpan.FromHours(9));
        await AskedAsync(4); // One more while the hub was asked, and the next wait. The hub names no event, so nothing has to be looked for.
        _hub.Openings.ShouldBe(1);

        _hub.End(s_broken);
        _hub.Give(Message(1));

        await ShouldGiveAsync(reader, reading, 1);
        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.Beginning]);
    }

    [Fact]
    public async Task Read_UnreadableEventsThatWereReported_AreNotReportedAgain()
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Unreadable(6), Unreadable(7));
        _hub.End(s_broken);
        _hub.Give(Message(5), Unreadable(6), Unreadable(7), Unreadable(8), Message(9));

        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, 6);
        await ShouldReportAsync(reader, 7);
        await ShouldReportAsync(reader, 8);
        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5)]);
    }

    /// <summary>An event that came later takes the place of both. The unreadable one before it need not come back.</summary>
    [Fact]
    public async Task Read_AnEventBehindTheUnreadableOne_IsAllThatHasToComeBack()
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Unreadable(6), Message(7));
        _hub.End(s_broken);
        _hub.Give(Message(7), Message(8));

        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, 6);
        await ShouldGiveAsync(reader, 7);
        await ShouldGiveAsync(reader, 8);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(7)]);
    }

    /// <summary>The two have one time together, and both have to come from the same receiver.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_OnlyTheLastEventIsBackInTime_BeginsTheProofAnew(bool breaks)
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Unreadable(6));
        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, 6);
        _hub.End(s_broken);
        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(3);
        _clock.Advance(TimeSpan.FromSeconds(20));
        _hub.Give(Message(5));
        await AskedAsync(4);
        if (breaks)
        {
            _hub.End(s_broken);
        }
        else
        {
            await GoToAsync(s_halfAMinute);
        }
        await AskedAsync(breaks ? 5 : 6); // While the hub is asked about the silence, the read takes what comes.
        _hub.Openings.ShouldBe(3);

        _hub.Give(Message(5));
        _hub.Give(Unreadable(6), Message(7));

        await ShouldGiveAsync(reader, reading, 7);
    }

    /// <summary>The read began at an event that could not be read, and a later one was reported behind it. If the first one has gone, the later one shows the place.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheEventOfTheStartWasUnreadable_GoesOnBehindTheLaterOne(bool comesBack)
    {
        HubReader reader = Reader(new Start.AtOffset(Offset), new NothingGone());
        _hub.Give(Unreadable(5), Unreadable(7));
        await ShouldReportAsync(reader, 5);
        await ShouldReportAsync(reader, 7);
        _hub.End(s_broken);
        if (comesBack)
        {
            _hub.Give(Unreadable(5));
        }
        _hub.Give(Unreadable(7), Message(8));

        await ShouldGiveAsync(reader, 8);
        _hub.Places.ShouldBe([HubPlace.At(Offset), HubPlace.At(5)]);
    }

    /// <summary>The same if nothing else was reported: it is asked for once.</summary>
    [Fact]
    public async Task Read_OnlyTheEventOfTheStartWasReported_GoesOnBehindIt()
    {
        HubReader reader = Reader(new Start.AtOffset(Offset));
        _hub.Give(Unreadable(5));
        await ShouldReportAsync(reader, 5);
        _hub.End(s_broken);
        _hub.Give(Unreadable(5), Message(6));

        await ShouldGiveAsync(reader, 6);
    }

    /// <summary>The last event is back, and the newest unreadable one is not. The read neither goes on nor counts as repaired.</summary>
    [Fact]
    public async Task Read_TheNewestUnreadableEventDoesNotComeBack_IsAFailedTry()
    {
        ScriptedQuestion question = new();
        question.Answer(Says(new PartitionRange(0, 7, Offset, s_time))); // At the jump.
        question.Answer(Says(range: null)); // After the break: it confirms no place.
        HubReader reader = Reader(question: question);
        _strategy.Most = 1;
        _hub.Give(Message(5), Unreadable(7));
        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, 7);
        _hub.End(s_broken);
        _hub.Give(Message(5), Unreadable(6));
        Task<PartitionItem> reading = ReadAsync(reader);

        await AskedAsync(4);
        await GoToAsync(s_halfAMinute);

        await ShouldFailAsync(
            reader,
            reading,
            LiveFailure.Of(
                s_silent,
                new RequestEnd(RequestEndReason.GivenUp, s_halfAMinute, Tries: 1, RetryFailure.NoAnswer)
            ) with
            {
                LastSequenceNumber = 5,
            }
        );
        _strategy.Heard.ShouldBe([
            "may I, 0 failed",
            "Answered",
            "may I, 0 failed",
            "Failed",
            "may I, 1 failed: NoAnswer",
        ]);
    }

    /// <summary>The read has given no event yet, only unreadable ones. So the hub is opened at the newest of them, and that one has to come back (decision 0171).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_OnlyUnreadableEventsBeforeTheBreak_HasToSeeTheNewestAgain(bool comesBack)
    {
        HubReader reader = Reader();
        _hub.Give(Unreadable(5), Unreadable(6));
        _hub.End(s_broken);
        _hub.Give(comesBack ? Unreadable(6) : Message(6), Message(7));
        await ShouldReportAsync(reader, 5);
        await ShouldReportAsync(reader, 6);

        if (comesBack)
        {
            await ShouldGiveAsync(reader, 7);
        }
        else
        {
            await ShouldFailAsync(reader, LiveFailure.Of(new PlaceLost(Event(6), Event(6))));
        }
        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(6)]);
    }

    /// <summary>The search for the offset has found event 5, which can't be read, and neither can event 6. The found one is the place then, and not event 6 (decision 0171).</summary>
    [Fact]
    public async Task Read_TheEventOfTheOffsetWasUnreadable_IsStillThePlace()
    {
        HubReader reader = Reader(new Start.AtOffset(Offset));
        _hub.Give(Unreadable(5), Unreadable(6));
        _hub.End(s_broken);
        _hub.Give(Unreadable(5), Unreadable(6), Message(7));
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);

        await ShouldGiveAsync(reader, 7);

        _hub.Openings.ShouldBe(2);
        _hub.Asked.ShouldBe(HubPlace.At(5));
    }

    /// <summary>Something else comes where the newest unreadable event had been: another field each time, or an event that can be read before it.</summary>
    [Theory]
    [InlineData(8, 0, Offset, false)]
    [InlineData(7, 0, "101", false)]
    [InlineData(6, 0, Offset, true)]
    public async Task Read_AnotherEventInThePlaceOfTheUnreadableOne_EndsWithBoth(
        long number,
        int laterMilliseconds,
        string offset,
        bool isReadable
    )
    {
        TimeSpan later = TimeSpan.FromMilliseconds(laterMilliseconds);
        HubReader reader = Reader(question: new NothingGone());
        _hub.Give(Message(5), Unreadable(7));
        _hub.End(s_broken);
        _hub.Give(
            Message(5),
            isReadable ? Message(number, later, offset) : Unreadable(number, later, offset),
            Message(9)
        );
        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, 7);

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(new PlaceLost(Event(7), Event(number, later, offset))) with
            {
                LastSequenceNumber = 5,
            }
        );
    }

    /// <summary>The program gives a wait up at each step, and asks again. No try is lost, and none is begun twice.</summary>
    [Fact]
    public async Task Read_AProgramThatGivesUpAtEachStep_GoesOnWhereItWas()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.Wait = TimeSpan.FromSeconds(4);
        _hub.IsSilent = true;

        await GiveUpAsync(reader, () => _clock.WaitsFor(TimeSpan.FromSeconds(4)));
        _hub.Openings.ShouldBe(1);
        _clock.Advance(TimeSpan.FromSeconds(4));
        await GiveUpAsync(reader, () => _hub.Openings == 2);
        _hub.Stop.IsCancellationRequested.ShouldBeFalse();
        _hub.Speak();
        await GiveUpAsync(reader, () => _hub.Calls == 3);
        _hub.Give(Message(5), Message(6));

        await ShouldGiveAsync(reader, 6);
        _hub.Openings.ShouldBe(2);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Answered", "may I, 0 failed", "Answered"]);
    }

    /// <summary>Each try fails at once, and none has to wait. The caller has given up, so there is no other one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ACallerThatHasGivenUp_WaitsForNoOtherTry(bool opens)
    {
        HubReader reader = Reader();
        _hub.Refuses = opens ? null : s_busy;
        if (opens)
        {
            _hub.End(s_broken);
            _hub.End(s_broken);
        }

        for (int n = 1; n <= 2; n++)
        {
            await Should.ThrowAsync<OperationCanceledException>(() =>
                SoonAsync(reader.ReadAsync(new CancellationToken(canceled: true)).AsTask())
            );
            _hub.Openings.ShouldBe(n);
        }

        _hub.Refuses = null;
        _hub.Give(Message(1));
        await ShouldGiveAsync(reader, 1);
        _hub.Openings.ShouldBe(3);
    }

    /// <summary>The time for the last event runs from the opening on, however often the program gives up and asks again.</summary>
    [Fact]
    public async Task Read_AProgramThatGivesUpDuringTheProof_HasNoMoreTimeForIt()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        await GiveUpAsync(reader, () => _clock.WaitsFor(s_halfAMinute));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Task<PartitionItem> reading = ReadAsync(reader);

        await UntilAsync(() => _clock.WaitsFor(s_halfAMinute));
        _clock.Advance(TimeSpan.FromSeconds(10));

        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(5), Message(6));
        await ShouldGiveAsync(reader, reading, 6);
    }

    /// <summary>The same for the time after which a quiet connection counts as repaired.</summary>
    [Fact]
    public async Task Read_AProgramThatGivesUpBeforeTheRepair_WaitsNoLongerForIt()
    {
        HubReader reader = Reader();
        await GiveUpAsync(reader, () => _clock.WaitsFor(s_halfAMinute));
        _clock.Advance(TimeSpan.FromSeconds(20));
        Task<PartitionItem> reading = ReadAsync(reader);

        await GoToAsync(s_halfAMinute);

        await HeardAsync(2);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Answered"]);
        _hub.Give(Message(1));
        await ShouldGiveAsync(reader, reading, 1);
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

    /// <summary>The program closes the reader while it waits for a try, for the opening, or for the last event.</summary>
    [Theory]
    [InlineData("wait")]
    [InlineData("opening")]
    [InlineData("last event")]
    public async Task Close_AtEachStep_LeavesNothingOpen(string step)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.Wait = step is "wait" ? TimeSpan.FromSeconds(4) : TimeSpan.Zero;
        _hub.IsSilent = step is "opening";
        await GiveUpAsync(reader, () => step is "wait" ? _clock.WaitsFor(TimeSpan.FromSeconds(4)) : _hub.Openings == 2);

        reader.Close();

        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        _hub.Openings.ShouldBe(step is "wait" ? 1 : 2);
        _hub.Stop.IsCancellationRequested.ShouldBe(step is "opening");
        _strategy.Heard.Last().ShouldBe("Abandoned");
        ShouldHaveNothingLeft();
    }

    /// <summary>The connector gives a receiver although nobody waits for it any more.</summary>
    [Fact]
    public async Task Close_AReceiverThatComesTooLate_IsClosed()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        (_hub.IsSilent, _hub.HearsNoStop) = (true, true);
        await GiveUpAsync(reader, () => _hub.Openings == 2);
        reader.Close();

        _hub.Speak();

        await UntilAsync(() => _hub.Closed == 2);
        ShouldHaveNothingLeft();
    }

    /// <summary>The look for an offset has a time of its own. If the hub could not be reached until then, the error says that, and not that the offset is missing.</summary>
    [Theory]
    [InlineData("silent")]
    [InlineData("busy")]
    [InlineData("no answer to the opening")]
    [InlineData("no try yet")]
    public async Task Check_TheTimeOfASearchIsOver_SaysWhetherTheHubWasThere(string hub)
    {
        HubReader reader = Reader(new Start.AtOffset(Offset), answerTime: TimeSpan.FromSeconds(10));
        _strategy.Wait = TimeSpan.FromSeconds(hub is "no try yet" ? 60 : 4);
        _hub.Refuses = hub is "busy" ? s_busy : null;
        _hub.IsSilent = hub is "no answer to the opening";
        Task<PlaceCheck> checking = SoonAsync(reader.CheckAsync(Cancel).AsTask());
        if (hub is not "no try yet")
        {
            await GoToAsync(TimeSpan.FromSeconds(4));
        }
        if (hub is "busy")
        {
            await GoToAsync(TimeSpan.FromSeconds(8));
        }
        await UntilAsync(() =>
            hub switch
            {
                "silent" => _hub.Calls == 1,
                "busy" => _clock.WaitsFor(TimeSpan.FromSeconds(12)),
                "no answer to the opening" => _hub.Openings == 1,
                _ => _clock.WaitsFor(TimeSpan.FromSeconds(60)),
            }
        );
        await GoToAsync(TimeSpan.FromSeconds(10));

        LiveFailure expected = hub switch
        {
            "silent" => LiveFailure.OffsetNotFound(otherNumber: null),
            "busy" => LiveFailure.Of(s_busy),
            _ => LiveFailure.Of(new HubEnding(HubEndingKind.GivenUp, HubStep.Name)),
        };
        (await checking).ShouldBe(new PlaceCheck(PlaceOutcome.Failed, Failure: expected));
        reader.Close();
        ShouldHaveNothingLeft();
    }

    /// <summary>The hub's answer ends the read, and what the strategy throws as it hears of that goes first.</summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtAFinalAnswer_EndsWithThat()
    {
        _strategy.ThrowsIn = "Ended";
        _hub.Refuses = new HubEnding(HubEndingKind.RightRefused, HubStep.OpeningLink);
        HubReader reader = Reader();

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Ending.ShouldBe(_hub.Refuses);
        failure.Tries.ShouldNotBeNull().Exception.ShouldBe(_strategy.Mistake);
    }

    /// <summary>What the strategy throws as it hears that the connection works ends the read. Nothing stays open.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheStrategyThrowsAtTheRepair_EndsWithThat(bool inTheCheck)
    {
        HubReader reader = Reader(inTheCheck ? new Start.AtOffset(Offset) : new Start.Earliest());
        _strategy.ThrowsIn = "Ended";
        _hub.Give(Message(1));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        RequestEnd end = reader.Failure.ShouldNotBeNull().Tries.ShouldNotBeNull();
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, _strategy.Mistake));
        ShouldHaveNothingLeft();
    }
}
