using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A live read that hears nothing (decision 0166). The shared cases (<see cref="LiveCaseTests"/>) show the stream if the hub gives all that it has. These tests also have links that
/// stall, hubs that are made again, and answers that fail. What an answer means, <see cref="SilenceStepsTests"/> show.
/// </summary>
public sealed class SilenceTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_silence = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);
    private static readonly HubEnding s_busy = new(HubEndingKind.Busy, HubStep.OpeningLink, HubCondition.ServerBusy, 3);
    private static readonly HubEnding s_refused = new(HubEndingKind.PlaceRefused, HubStep.OpeningLink, Connection: 3);

    private readonly SetClock _clock = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();
    private double _share;

    /// <param name="start">Where the read begins.</param>
    /// <param name="tries">So often the hub is opened for one request.</param>
    /// <param name="limit">So long all tries together may take. Null for no limit.</param>
    /// <param name="question">Asks the hub. Null for the scripted one.</param>
    private HubReader Reader(
        Start? start = null,
        int tries = 1,
        TimeSpan? limit = null,
        IHubQuestion? question = null
    ) =>
        new(
            new HubAccess(_hub, new CountedTries(tries), limit, new StorageMemory(), _clock, question ?? _question)
            {
                Silence = new SilenceTime(s_silence, () => _share),
            },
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

    private static EventPosition Position(long number, int milliseconds = 0) =>
        new(number, s_time.AddMilliseconds(milliseconds));

    private static Reference Event(long number, int milliseconds = 0) => new(Position(number, milliseconds), Offset);

    private static Start.Resume After(long number) =>
        new(Event(number), IsDue: false, MergeTime: s_time, PastUnreadable: false);

    private static Gap Gone(long? last) =>
        new(GapReason.LivePositionMissing, last is { } number ? Position(number) : null, NextFound: null);

    private static Gap StartGone(long from) =>
        new(GapReason.StartUnavailable, LastKnown: null, NextFound: null, Requested: from);

    private void HubNames(long newest, long oldest = 0, int milliseconds = 0) =>
        _question.Answer(
            new RangeReply(
                QuestionWay.Https,
                new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time.AddMilliseconds(milliseconds)))
            )
        );

    private void HubNamesNone() => _question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(Range: null)));

    private void HubFails(QuestionFailure why, RequestEnd? token = null) =>
        _question.Answer(new RangeReply(QuestionWay.Https, why) { Token = token });

    private static Task<PartitionItem> ReadAsync(HubReader reader) =>
        reader.ReadAsync(TestContext.Current.CancellationToken).AsTask();

    private static async Task ShouldGiveAsync(HubReader reader, Task<PartitionItem> reading, params long[] numbers)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static async Task ShouldReportAsync(HubReader reader, Task<PartitionItem> reading, Gap gap)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    private async Task<LiveFailure> ShouldFailAsync(HubReader reader, Task<PartitionItem> reading)
    {
        (await SoonAsync(reading)).ShouldBe(PartitionItem.Failed);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
        return reader.Failure.ShouldNotBeNull();
    }

    /// <summary>The next timer that has to run does so after this time.</summary>
    private Task WaitsForAsync(TimeSpan left) =>
        UntilAsync(() => _clock.WaitsFor(TimeSpan.FromTicks(_clock.GetTimestamp()) + left));

    private Task AskedAsync(int times) => UntilAsync(() => _question.Asked == times);

    /// <summary>
    /// The reader waits, and nothing comes for a minute. In its first half, the connection counts as repaired, so the time goes by in two steps.
    /// </summary>
    private async Task FallSilentAsync(bool isRepaired = false)
    {
        int asked = _question.Asked;
        if (!isRepaired)
        {
            await WaitsForAsync(LastingReceiver.RepairedAfter);
            _clock.Advance(LastingReceiver.RepairedAfter);
        }
        TimeSpan left = isRepaired ? s_silence : s_silence - LastingReceiver.RepairedAfter;
        await WaitsForAsync(left);
        _clock.Advance(left - s_tick);
        _question.Asked.ShouldBe(asked, "a tick is left");
        _clock.Advance(s_tick);
        await AskedAsync(asked + 1);
    }

    /// <summary>A new receiver is open, and nothing comes from it either.</summary>
    private async Task LookInVainAsync(int openings)
    {
        await UntilAsync(() => _hub.Openings == openings);
        await WaitsForAsync(s_answerTime);
        _clock.Advance(s_answerTime);
    }

    /// <summary>The program has had event 4, and waits for the next one. Nothing comes for a minute, and the hub has been asked.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> SilentBehindFourAsync(int tries = 1)
    {
        HubReader reader = Reader(tries: tries);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _clock.Waiting > 0);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        return (reader, reading);
    }

    [Fact]
    public async Task Read_OnAQuietPartition_AsksAfterEachSilenceAndSaysNothing()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        HubNames(newest: 4);
        await FallSilentAsync(isRepaired: true);
        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        (_hub.Openings, _question.Asked).ShouldBe((1, 2));
        _question.Last.ShouldBe(new RangeQuestion("example.servicebus.windows.net", "hub", "$Default", "0"));
        reader.Close();
    }

    /// <summary>Each event begins a whole silence, however much of the last one had gone by.</summary>
    [Fact]
    public async Task Read_AnEventJustBeforeTheSilenceIsOver_BeginsAWholeOne()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence - s_tick);
        _hub.Give(Message(5));
        await ShouldGiveAsync(reader, reading, 5);

        reading = ReadAsync(reader);
        await FallSilentAsync(isRepaired: true);

        HubNames(newest: 5);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(6));
        await ShouldGiveAsync(reader, reading, 6);
        reader.Close();
    }

    /// <summary>The hub had given event 5 to nobody, and the new receiver shows event 4 as it was. So nothing is missing.</summary>
    [Fact]
    public async Task Read_AStalledLink_IsMendedWithoutASign()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 5);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(4), Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(4)]);
        _hub.Avoided.ShouldBe([null, _hub.Connection], "the connection can be dead");
        (_hub.Open, _hub.MostOpen).ShouldBe((1, 1));
        reader.Close();
    }

    /// <summary>Event 5 comes to the receiver while the hub is asked, and the answer comes right behind it. The event goes first, and nothing has to be opened anew.</summary>
    [Fact]
    public async Task Read_AnEventAndTheAnswerComeTogether_TheEventGoesFirst()
    {
        HubReader reader = Reader(question: new EventThenAnswer(_hub));
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);

        await ShouldGiveAsync(reader, reading, 5);

        _hub.Openings.ShouldBe(1);
        reader.Close();
    }

    /// <summary>A hub that gives event 5 to the receiver as it is asked, and then names that one.</summary>
    private sealed class EventThenAnswer(ScriptedConnector hub) : IHubQuestion
    {
        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            hub.Give(Message(5));
            return Task.FromResult(
                new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(0, 5, Offset, s_time)))
            );
        }
    }

    /// <summary>The limit for all tries ends the look before its time. So nobody can say that the event has gone.</summary>
    [Fact]
    public async Task Read_TheLimitCutsTheLookShort_EndsWithoutAnItem()
    {
        TimeSpan limit = s_answerTime / 2;
        HubReader reader = Reader(tries: 9, limit: limit);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        HubNames(newest: 9);
        // The event, the wait behind it, the one while the hub was asked, and now the one at the new receiver. The opening had the same limit, and that is over by then.
        await UntilAsync(() => _hub.Calls == 4);
        await WaitsForAsync(limit);
        _clock.Advance(limit);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.TimeIsUp);
        HubEnding ending = failure.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.Receiving));
    }

    /// <summary>
    /// The item covers all up to the next event. Until then, the hub can name the same event again or a later one, and the link can break. None of that brings another item, and no
    /// silent receiver is a failed try: there is only one.
    /// </summary>
    [Fact]
    public async Task Read_EverythingHasGone_ReportsItOnceUpToTheNextEvent()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        reading = ReadAsync(reader);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(2);
        HubNames(newest: 50);
        await FallSilentAsync(isRepaired: true);
        HubNames(newest: 60);
        await LookInVainAsync(openings: 3);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await UntilAsync(() => _clock.Waiting == 1);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 4);
        _hub.Give(Message(70));

        await ShouldGiveAsync(reader, reading, 70);

        _hub.Places[1..].ShouldAllBe(static place => place == HubPlace.At(4));
        _question.Asked.ShouldBe(3);
        reader.Close();
    }

    /// <summary>The next event can't be read, and ends what the item covers all the same. A jump behind it is asked about.</summary>
    [Theory]
    [InlineData(52, true)]
    [InlineData(51, false)]
    public async Task Read_AnUnreadableEventAfterTheItem_EndsWhatItCovers(long oldest, bool isLost)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        _hub.Give(Unreadable(51), Message(60));

        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.EventUnreadable, Position(4), NextFound: null, UnreadableEvent: Position(51))
        );
        HubNames(newest: 60, oldest);
        if (isLost)
        {
            await ShouldReportAsync(
                reader,
                ReadAsync(reader),
                new Gap(GapReason.LivePositionMissing, Position(4), Position(60))
            );
        }
        await ShouldGiveAsync(reader, ReadAsync(reader), 60);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>The unreadable event 51 has ended what the item covers. Then everything goes once more, and that is another loss.</summary>
    [Fact]
    public async Task Read_EverythingGoesAgainBehindAnUnreadableEvent_IsReportedAgain()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        _hub.Give(Unreadable(51));
        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.EventUnreadable, Position(4), NextFound: null, UnreadableEvent: Position(51))
        );

        reading = ReadAsync(reader);
        await FallSilentAsync(isRepaired: true);
        HubNames(newest: 60);
        await LookInVainAsync(openings: 3);

        await ShouldReportAsync(reader, reading, Gone(4));
        reader.Close();
    }

    /// <summary>Events that the hub still had come late, behind the item. The event before the silence is passed over, and what comes behind it is new.</summary>
    [Fact]
    public async Task Read_TheHubGivesTheEventAfterTheItem_GoesOnBehindIt()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 6);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        _hub.Give(Message(4), Message(5), Message(6));

        await ShouldGiveAsync(reader, ReadAsync(reader), 5, 6);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The checkpoint names event 4, which the program has not had. That the hub names it too shows nothing: the hub can have removed it. If only the link had stalled, it comes now.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheEventOfTheCheckpointStillHasToCome_IsLookedFor(bool isThere)
    {
        HubReader reader = Reader(After(4) with { IsDue = true, MergeTime = null });
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 4);
        if (isThere)
        {
            await UntilAsync(() => _hub.Openings == 2);
            _hub.Give(Message(4), Message(5));
            await ShouldGiveAsync(reader, reading, 4, 5);
        }
        else
        {
            await LookInVainAsync(openings: 2);
            await ShouldReportAsync(reader, reading, Gone(last: null));
            _hub.Give(Message(5));
            await ShouldGiveAsync(reader, ReadAsync(reader), 5);
        }

        _hub.Places.ShouldBe([HubPlace.At(4), HubPlace.At(4)]);
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// The program has had event 4, and the hub has removed it. The hub's word that nothing had come behind it is enough: event 5 comes without an item, and a jump is asked about.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    public async Task Read_TheHubConfirmsTheCheckpoint_TheNextEventNeedsNoProof(long next)
    {
        HubReader reader = Reader(After(4));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(next));
        if (next > 5)
        {
            HubNames(newest: next, oldest: 6);
            await ShouldReportAsync(
                reader,
                reading,
                new Gap(GapReason.LivePositionMissing, Position(4), Position(next))
            );
            reading = ReadAsync(reader);
        }

        await ShouldGiveAsync(reader, reading, next);

        _question.Asked.ShouldBe(next > 5 ? 2 : 1);
        reader.Close();
    }

    /// <summary>The hub's word holds for the receiver that was open. Behind a break, events can have come and gone, so the next event needs its item.</summary>
    [Fact]
    public async Task Read_ABreakAfterTheHubsWord_TheNextReceiverHasNoneYet()
    {
        HubReader reader = Reader(After(4));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(5));

        await ShouldReportAsync(reader, reading, new Gap(GapReason.LivePositionMissing, Position(4), Position(5)));
        await ShouldGiveAsync(reader, ReadAsync(reader), 5);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The program can go on with the event at once. Nobody waits for the answer any more, and the question is given up.</summary>
    [Fact]
    public async Task Read_AnEventComesDuringTheQuestion_GoesFirst()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        CancellationToken stop = _question.Stop;
        _hub.Give(Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        (stop.IsCancellationRequested, _hub.Openings).ShouldBe((true, 1));
        reader.Close();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Read_NoUsefulAnswer_SaysNothingAndAsksAfterTheNextSilence(int questions)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        if (questions > 1)
        {
            // Another try can help here, so it comes a second later, and not only after the next silence.
            HubFails(QuestionFailure.Busy);
            await WaitsForAsync(RepeatedQuestion.Between);
            _clock.Advance(RepeatedQuestion.Between);
            await AskedAsync(questions);
        }
        HubFails(QuestionFailure.RightRefused);
        await FallSilentAsync(isRepaired: true);
        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        (_hub.Openings, _question.Asked).ShouldBe((1, questions + 1));
        reader.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheStrategyThrowsForTheToken_EndsTheRead(bool isAfterABreak)
    {
        HubReader reader;
        Task<PartitionItem> reading;
        if (isAfterABreak)
        {
            (reader, reading) = await BrokenBehindFourAsync(tries: 2);
        }
        else
        {
            (reader, reading) = await SilentBehindFourAsync();
        }
        InvalidOperationException thrown = new("mine");
        RequestEnd token = new(RequestEndReason.StrategyThrew, TimeSpan.Zero, Tries: 1, LastFailure: null, thrown);
        HubFails(QuestionFailure.NoToken, token);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        (failure.Question, failure.Tries, failure.LastSequenceNumber).ShouldBe((QuestionFailure.NoToken, token, 4));
    }

    /// <summary>The hub names less than the reader has got, or another event under the same number. A receiver there has to show which history it is. If nothing comes, the try has failed.</summary>
    [Theory]
    [InlineData(3L, 0)]
    [InlineData(4L, 1)]
    [InlineData(null, 0)]
    public async Task Read_AnAnswerThatDoesNotFit_IsAFailedTryIfNothingComes(long? newest, int milliseconds)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        if (newest is { } number)
        {
            HubNames(number, milliseconds: milliseconds);
        }
        else
        {
            HubNamesNone();
        }
        await LookInVainAsync(openings: 2);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.Receiving, Connection: 3));
        _question.Asked.ShouldBe(1);
    }

    /// <summary>The look finds event 6 first. The hub no longer has event 4, and the item for that comes once: the next silence finds the hub's newest event in hand.</summary>
    [Fact]
    public async Task Read_TheLookFindsALaterEvent_ReportsTheLossOnce()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        HubNames(newest: 6);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(6));

        await ShouldReportAsync(reader, reading, Gone(last: 4) with { NextFound = Position(6) });
        await ShouldGiveAsync(reader, ReadAsync(reader), 6);
        reading = ReadAsync(reader);
        await FallSilentAsync(isRepaired: true);
        HubNames(newest: 6);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(7));

        await ShouldGiveAsync(reader, reading, 7);

        (_hub.Openings, _question.Asked).ShouldBe((2, 2));
        reader.Close();
    }

    /// <summary>The look finds something else than event 4, and not a later one. The read ends, as after a break.</summary>
    [Theory]
    [InlineData("another event")]
    [InlineData("a refusal")]
    public async Task Read_TheLookFindsAnotherPlace_EndsTheRead(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync();
        Reference? found = what switch
        {
            "another event" => Event(4) with { Offset = "101" },
            _ => null,
        };
        if (found is null)
        {
            _hub.Next.Enqueue(s_refused);
        }
        HubNames(newest: 9);
        if (found is { } one)
        {
            await UntilAsync(() => _hub.Openings == 2);
            _hub.Give(Message(one.Position.SequenceNumber, own => own[3] = Text(one.Offset)));
        }

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.PlaceLost.ShouldBe(new PlaceLost(Event(4), found));
    }

    /// <summary>The program has had event 4, and the link has broken. The new receiver has brought nothing for the answer time, and the hub has been asked.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> BrokenBehindFourAsync(int tries)
    {
        HubReader reader = Reader(tries: tries);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        _hub.End(s_broken);
        await LookInVainAsync(openings: 2);
        await AskedAsync(1);
        return (reader, reading);
    }

    /// <summary>The hub has removed event 4 by age, and still names it. So the read goes on, with the one try that it has.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    public async Task Read_ABreakOnAQuietPartition_IsNoFailedTry(long next)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenBehindFourAsync(tries: 1);
        HubNames(newest: 4);
        await WaitsForAsync(LastingReceiver.RepairedAfter - s_answerTime);
        _hub.Give(Message(next));
        if (next > 5)
        {
            // It is a jump like any other.
            HubNames(newest: next, oldest: 6);
            await ShouldReportAsync(
                reader,
                reading,
                new Gap(GapReason.LivePositionMissing, Position(4), Position(next))
            );
            reading = ReadAsync(reader);
        }

        await ShouldGiveAsync(reader, reading, next);

        (_hub.Openings, _question.Asked).ShouldBe((2, next > 5 ? 2 : 1));
        reader.Close();
    }

    [Fact]
    public async Task Read_EverythingHasGoneAtABreak_ReportsIt()
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenBehindFourAsync(tries: 1);
        HubNames(newest: 50);

        await ShouldReportAsync(reader, reading, Gone(4));
        _hub.Give(Message(51));
        await ShouldGiveAsync(reader, ReadAsync(reader), 51);

        (_hub.Openings, _question.Asked).ShouldBe((2, 1));
        reader.Close();
    }

    /// <summary>Without an answer that confirms the place, a silent receiver after a break is a failed try. The next one has the event.</summary>
    [Theory]
    [InlineData("no answer")]
    [InlineData("a lower number")]
    [InlineData("another time")]
    public async Task Read_NothingConfirmsThePlaceAfterABreak_IsAFailedTry(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenBehindFourAsync(tries: 2);
        if (what is "no answer")
        {
            HubFails(QuestionFailure.RightRefused);
        }
        else
        {
            HubNames(what is "a lower number" ? 3 : 4, milliseconds: what is "another time" ? 1 : 0);
        }
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(4), Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        _hub.Avoided.ShouldBe([null, null, _hub.Connection]);
        reader.Close();
    }

    /// <summary>The reader looks for the start at the newest event, 5, and nothing comes for a minute. The hub has been asked once more.</summary>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> SilentAtTheStartAsync(
        Start start,
        int tries = 1
    )
    {
        HubNames(newest: 5);
        HubReader reader = Reader(start, tries);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        return (reader, reading);
    }

    /// <summary>All events of the start have gone, and nothing has come since. The first event then needs neither a second question nor an item.</summary>
    [Theory]
    [InlineData(null, 6)]
    [InlineData(6L, 6)]
    [InlineData(8L, 8)]
    [InlineData(3L, 3)]
    public async Task Read_EverythingHasGoneBeforeTheFirstEvent_ReportsTheStart(long? number, long from)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(
            number is { } first ? new Start.AtNumber(first) : new Start.Newest()
        );
        HubNames(newest: 9);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, StartGone(from));
        _hub.Give(Message(12));

        await ShouldGiveAsync(reader, ReadAsync(reader), 12);

        _question.Asked.ShouldBe(2);
        _hub.Places.Distinct().Count().ShouldBe(1);
        reader.Close();
    }

    /// <summary>The new receiver does bring an event. The answer in the silence has named 9, and that one has gone too, whatever the oldest number says.</summary>
    [Fact]
    public async Task Read_AnEventComesAtTheLookBeforeTheFirst_EveryAnswerCounts()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.Newest());
        HubNames(newest: 9);
        await UntilAsync(() => _hub.Openings == 2);
        HubNames(newest: 12, oldest: 0);
        _hub.Give(Message(12));

        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.StartUnavailable, LastKnown: null, Position(12), Requested: 6)
        );
        await ShouldGiveAsync(reader, ReadAsync(reader), 12);

        reader.Close();
    }

    /// <summary>Nothing from the start on has come yet. The read waits, and a break doesn't change that.</summary>
    [Theory]
    [InlineData(5L)]
    [InlineData(7L)]
    public async Task Read_TheHubHasNotComeToTheStart_Waits(long newest)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(8));
        HubNames(newest);
        await WaitsForAsync(s_silence);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(8));

        await ShouldGiveAsync(reader, reading, 8);

        _question.Asked.ShouldBe(2);
        reader.Close();
    }

    /// <summary>The partition has never had an event, or none from the start on yet.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(3L)]
    public async Task Read_APartitionWithoutAnEventAtTheStart_Waits(long? newest)
    {
        HubNamesNone();
        HubReader reader = Reader(new Start.AtNumber(8));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        if (newest is { } number)
        {
            HubNames(number);
        }
        else
        {
            HubNamesNone();
        }
        await WaitsForAsync(s_silence);
        _hub.Give(Message(8));

        await ShouldGiveAsync(reader, reading, 8);

        (_hub.Openings, _question.Asked).ShouldBe((1, 2));
        reader.Close();
    }

    [Fact]
    public async Task Read_AnotherEventUnderTheNewestNumber_EndsTheRead()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.Newest());
        HubNames(newest: 5, milliseconds: 1);

        await ShouldReportAsync(reader, reading, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.Mismatch.ShouldBe(new Mismatch(Event(5), Event(5, milliseconds: 1)));
        _hub.Openings.ShouldBe(1);
    }

    /// <summary>
    /// The start is at 3, and event 5 was the newest one. Now the hub names 2. The answer is old, or the hub has another history: a receiver at 5 shows it. If the history is the
    /// same, the read begins at 3 again, and 3 and 4 are not skipped.
    /// </summary>
    [Theory]
    [InlineData(5, true)]
    [InlineData(7, true)]
    [InlineData(6, false)]
    public async Task Read_TheHubNamesLessThanAtTheStart_LooksThereAndBeginsAgain(long found, bool hasTime)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(found, hasTime ? null : static own => own[5] = Text("x")), Message(found + 1));
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(3), Message(4));

        await ShouldGiveAsync(reader, reading, 3, 4);

        _hub.Places.ShouldBe([HubPlace.After(2), HubPlace.At(5), HubPlace.After(2)]);
        reader.Close();
    }

    /// <summary>The hub has given its numbers anew. It has another event under the number 5, or hasn't come to it yet and refuses the place, or never had an event.</summary>
    [Theory]
    [InlineData("another event")]
    [InlineData("a refusal")]
    [InlineData("a refusal and no event")]
    public async Task Read_TheHubNamesLessAndHasAnotherHistory_EndsTheRead(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3));
        if (what is not "another event")
        {
            _hub.Next.Enqueue(s_refused);
        }
        if (what is "a refusal and no event")
        {
            HubNamesNone();
        }
        else
        {
            HubNames(newest: 2);
        }
        if (what is "another event")
        {
            await UntilAsync(() => _hub.Openings == 2);
            _hub.Give(Message(5, static own => own[5] = LiveMessages.Timestamp(LiveMessages.Time + 1)));
        }

        await ShouldReportAsync(reader, reading, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        (failure.Mismatch, failure.PlaceLost).ShouldBe(
            what switch
            {
                "another event" => (new Mismatch(Event(5), Event(5, milliseconds: 1)), null),
                "a refusal" => (new Mismatch(Event(5), Event(2)), null),
                _ => (null, new PlaceLost(Event(5), Found: null)),
            }
        );
    }

    /// <summary>
    /// The first try to look at event 5 comes to nothing. The next one looks there again. At the start itself, the new history could give its own events 3 and 4 without a sign.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheLookAtTheNewestEventFails_IsMadeAgain(bool opens)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3), tries: 2);
        _hub.Next.Enqueue(opens ? null : s_busy);
        _hub.Next.Enqueue(s_refused);
        HubNames(newest: 2);
        if (opens)
        {
            await LookInVainAsync(openings: 2);
        }

        await ShouldReportAsync(reader, reading, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.Mismatch.ShouldBe(new Mismatch(Event(5), Event(2)));
        _hub.Places.ShouldBe([HubPlace.After(2), HubPlace.At(5), HubPlace.At(5)]);
    }

    /// <summary>The event at 5 has no time that can be used, so nobody can tell whether it is the one that the hub named at the start.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndNobodyCanTellTheEvent_EndsTheRead()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(5, static own => own[5] = Text("x")));

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        LiveError error = failure.Error.ShouldNotBeNull();
        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.EnqueuedTimeUnusable, 5));
        _hub.Openings.ShouldBe(2);
    }

    [Fact]
    public async Task Read_TheHubNamesLessAndNothingComes_IsAFailedTry()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3));
        HubNames(newest: 2);
        await LookInVainAsync(openings: 2);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
    }

    /// <summary>The program names no event with this start. So the reader only mends a link that may have stalled, and says nothing of what has gone.</summary>
    [Fact]
    public async Task Read_NothingComesAtTheEarliestEvent_OpensAnewAndWaits()
    {
        HubReader reader = Reader();
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 3);
        await LookInVainAsync(openings: 2);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(2);
        HubNames(newest: 3);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(4));

        await ShouldGiveAsync(reader, reading, 4);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.Beginning]);
        reader.Close();
    }

    /// <summary>The first message can't be read. It is a place all the same, and the item names no last event, since the program has had none.</summary>
    [Fact]
    public async Task Read_OnlyAnUnreadableEventHasCome_IsAPlace()
    {
        HubReader reader = Reader();
        _hub.Give(Unreadable(4));
        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.EventUnreadable, LastKnown: null, NextFound: null, UnreadableEvent: Position(4))
        );
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        HubNames(newest: 5);
        await LookInVainAsync(openings: 2);

        await ShouldReportAsync(reader, reading, Gone(last: null));
        _hub.Give(Message(6));
        await ShouldGiveAsync(reader, ReadAsync(reader), 6);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(4)]);
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The same, and the hub refuses the place of that event. So the read ends, and the error names it.</summary>
    [Fact]
    public async Task Read_TheHubRefusesTheOnlyEventThatHasCome_NamesIt()
    {
        HubReader reader = Reader();
        _hub.Give(Unreadable(4));
        (await SoonAsync(ReadAsync(reader))).ShouldBe(PartitionItem.Gap);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        _hub.Refuses = s_refused;
        HubNames(newest: 5);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.PlaceLost.ShouldBe(new PlaceLost(Event(4), Found: null));
        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(4)]);
    }

    /// <summary>A silence is a sum of waits. A program that gives each of them up early still gets the question, and it goes on over the waits too.</summary>
    [Fact]
    public async Task Read_WaitsThatAreGivenUp_AddUp()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        for (int i = 0; i < 3; i++)
        {
            await GiveUpAsync(s_silence / 4, asked: 0);
            // Nobody waits now, so this doesn't count.
            _clock.Advance(s_silence);
        }
        await GiveUpAsync(s_silence / 4, asked: 1);
        _question.Stop.IsCancellationRequested.ShouldBeFalse();
        HubNames(newest: 9);
        Task<PartitionItem> reading = ReadAsync(reader);
        await LookInVainAsync(openings: 2);

        await ShouldReportAsync(reader, reading, Gone(4));

        _question.Asked.ShouldBe(1);
        reader.Close();

        async Task GiveUpAsync(TimeSpan after, int asked)
        {
            using CancellationTokenSource stop = new();
            Task<PartitionItem> wait = reader.ReadAsync(stop.Token).AsTask();
            await UntilAsync(() => _clock.Waiting == 1);
            _clock.Advance(after);
            await UntilAsync(() => _question.Asked == asked);
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(wait));
        }
    }

    /// <summary>Whoever only looks whether the hub has the place has a time of their own for it.</summary>
    [Fact]
    public async Task Check_BeforeTheRead_CountsNoSilence()
    {
        HubReader reader = Reader(After(4));
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> check = reader.CheckAsync(stop.Token).AsTask();
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await UntilAsync(() => _clock.Waiting == 0);
        _clock.Advance(s_silence);
        _hub.Give(Message(4));

        (await SoonAsync(check)).Outcome.ShouldBe(PlaceOutcome.Passed);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The program gives its wait up while the hub is asked after a break. Then the events come after all, and the next silence asks anew.</summary>
    [Fact]
    public async Task Read_AQuestionLeftOverFromALook_DoesNotServeTheNextSilence()
    {
        (HubReader reader, Func<Task> giveUp) = await AskedAfterABreakAsync();
        await giveUp();
        _hub.Give(Message(4), Message(5));
        await ShouldGiveAsync(reader, ReadAsync(reader), 5);

        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync(isRepaired: true);

        HubNames(newest: 5);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(6));
        await ShouldGiveAsync(reader, reading, 6);
        (_hub.Openings, _question.Asked).ShouldBe((2, 2));
        reader.Close();
    }

    /// <summary>The same, and the receiver of that look ends. The next one brings nothing either, and the hub is asked anew.</summary>
    [Fact]
    public async Task Read_AQuestionLeftOverFromALookThatEnds_DoesNotServeTheNextLook()
    {
        (HubReader reader, Func<Task> giveUp) = await AskedAfterABreakAsync(tries: 3);
        await giveUp();
        _hub.End(s_broken);

        Task<PartitionItem> reading = ReadAsync(reader);
        await LookInVainAsync(openings: 3);
        await AskedAsync(2);

        HubNames(newest: 4);
        await WaitsForAsync(LastingReceiver.RepairedAfter - s_answerTime);
        _hub.Give(Message(5));
        await ShouldGiveAsync(reader, reading, 5);
        reader.Close();
    }

    /// <summary>The program has had event 4, the link has broken, and the new receiver has brought nothing. The hub has been asked, and the program can give its wait up.</summary>
    private async Task<(HubReader Reader, Func<Task> GiveUp)> AskedAfterABreakAsync(int tries = 1)
    {
        HubReader reader = Reader(tries: tries);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        _hub.End(s_broken);
        CancellationTokenSource stop = new();
        Task<PartitionItem> wait = reader.ReadAsync(stop.Token).AsTask();
        await LookInVainAsync(openings: 2);
        await AskedAsync(1);
        return (reader, GiveUpAsync);

        async Task GiveUpAsync()
        {
            using (stop)
            {
                await stop.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(wait));
            }
        }
    }

    /// <summary>
    /// It comes out as it is, and the timer of the wait goes with it. The reader has to see to that also if memory is lacking as the wait begins. No test can bring that about.
    /// </summary>
    [Fact]
    public async Task Read_NoMemoryAtTheEndOfAWait_LeavesNoTimer()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        int calls = _hub.Calls;
        using CancellationTokenSource stop = new();
        Task<PartitionItem> reading = reader.ReadAsync(stop.Token).AsTask();
        await UntilAsync(() => _hub.Calls > calls);
        _clock.Waiting.ShouldBe(1);
        OutOfMemoryException lack = Lack();
        _hub.EndOfWaitFails = lack;

        await stop.CancelAsync();

        (await Should.ThrowAsync<OutOfMemoryException>(() => SoonAsync(reading))).ShouldBeSameAs(lack);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
    }

#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
    private static OutOfMemoryException Lack() => new("made up");
#pragma warning restore CA2201, MA0012

    /// <summary>What was waited before the read doesn't count in it either. Otherwise, partitions that go live together would ask the hub together.</summary>
    [Fact]
    public async Task Read_BehindACheckThatHeardNothing_HasItsWholeSilence()
    {
        HubReader reader = Reader(After(4));
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> check = reader.CheckAsync(stop.Token).AsTask();
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await UntilAsync(() => _clock.Waiting == 0);
        await stop.CancelAsync();
        (await SoonAsync(check)).Outcome.ShouldBe(PlaceOutcome.NoAnswer);

        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync(isRepaired: true);

        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(4), Message(5));
        await ShouldGiveAsync(reader, reading, 5);
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The share is the setting's own, so two partitions that fall silent together don't ask together.</summary>
    [Fact]
    public async Task Read_ASilenceWithAShareOnTop_LastsLonger()
    {
        _share = 0.5;
        HubReader reader = Reader();
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        using CancellationTokenSource stop = new();
        Task<PartitionItem> reading = reader.ReadAsync(stop.Token).AsTask();
        await WaitsForAsync(s_silence * 1.25);
        _clock.Advance(s_silence * 1.25);
        await AskedAsync(1);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(reading));
        _question.Stop.IsCancellationRequested.ShouldBeFalse("the next call goes on to wait for it");

        reader.Close();

        (_question.Stop.IsCancellationRequested, _hub.Open, _clock.Waiting).ShouldBe((true, 0, 0));
    }
}
