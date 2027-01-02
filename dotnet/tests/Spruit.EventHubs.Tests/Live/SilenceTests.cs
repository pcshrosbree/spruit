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
    /// <param name="strategy">Decides on the tries instead of their number.</param>
    private HubReader Reader(
        Start? start = null,
        int tries = 1,
        TimeSpan? limit = null,
        IHubQuestion? question = null,
        IRetryStrategy? strategy = null
    ) =>
        new(
            new HubAccess(
                _hub,
                strategy ?? new CountedTries(tries),
                limit,
                new StorageMemory(),
                _clock,
                question ?? _question
            )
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

    /// <summary>The link breaks before a resume has an event, and the new receiver brings nothing within the answer time. So the hub has been asked.</summary>
    /// <param name="start">Where the read begins.</param>
    /// <param name="tries">The break is the first failed one, since nothing was repaired by then.</param>
    private async Task<(HubReader Reader, Task<PartitionItem> Reading)> BrokenAtTheResumeAsync(
        Start.Resume start,
        int tries = 2
    )
    {
        HubReader reader = Reader(start, tries);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Openings == 1);
        _hub.End(s_broken);
        await LookInVainAsync(openings: 2);
        await AskedAsync(1);
        return (reader, reading);
    }

    /// <summary>The hub has removed event 4, which the program has had, and still names it. That confirms the place anew, with the last try (decision 0166, point 7).</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    public async Task Read_ABreakBeforeTheFirstEventOfAResume_TheHubConfirmsThePlaceAnew(long next)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenAtTheResumeAsync(After(4));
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

        _hub.Places.ShouldBe([HubPlace.At(4), HubPlace.At(4)]);
        _question.Asked.ShouldBe(next > 5 ? 2 : 1);
        reader.Close();
    }

    /// <summary>The hub names a later event than the checkpoint's, or the one that is still to come. Neither has come within the answer time, so an item says so. The next event brings no second one.</summary>
    [Theory]
    [InlineData(false, 50)]
    [InlineData(true, 50)]
    [InlineData(true, 4)]
    public async Task Read_EverythingHasGoneAtABreakBeforeTheFirstEvent_ReportsItOnce(bool isDue, long newest)
    {
        Start.Resume start = isDue ? After(4) with { IsDue = true, MergeTime = null } : After(4);
        (HubReader reader, Task<PartitionItem> reading) = await BrokenAtTheResumeAsync(start);
        HubNames(newest);

        await ShouldReportAsync(reader, reading, Gone(isDue ? null : 4));
        _hub.Give(Message(newest + 1));
        await ShouldGiveAsync(reader, ReadAsync(reader), newest + 1);

        (_hub.Openings, _question.Asked).ShouldBe((2, 1));
        reader.Close();
    }

    /// <summary>Without an answer that confirms the place, the silent receiver is a failed try. The next one has the event.</summary>
    [Theory]
    [InlineData("no answer")]
    [InlineData("a lower number")]
    [InlineData("another time")]
    public async Task Read_NothingConfirmsTheResumeAfterABreak_IsAFailedTry(string what)
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenAtTheResumeAsync(After(4), tries: 3);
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

    /// <summary>The same with the last try. So the read ends, and opens nothing more.</summary>
    [Fact]
    public async Task Read_NothingConfirmsTheResumeAtTheLastTry_EndsTheRead()
    {
        (HubReader reader, Task<PartitionItem> reading) = await BrokenAtTheResumeAsync(After(4), tries: 2);
        HubFails(QuestionFailure.RightRefused);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        HubEnding ending = failure.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.Receiving));
        _hub.Openings.ShouldBe(2);
    }

    /// <summary>The limit for all tries runs on until the place is proven (decision 0174).</summary>
    [Fact]
    public async Task Read_NothingComesAfterABreakAtAResume_TheLimitRunsOn()
    {
        TimeSpan limit = s_answerTime / 2;
        HubReader reader = Reader(After(4), tries: 9, limit: limit);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 1);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Calls == 2); // The opening had the same limit, and that is over by then.
        await WaitsForAsync(limit);
        _clock.Advance(limit);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.TimeIsUp);
        _question.Asked.ShouldBe(0);
    }

    /// <summary>A second break just before the answer time is over. The next receiver has all of it.</summary>
    [Fact]
    public async Task Read_ABreakDuringTheLookAtAResume_BeginsItAnew()
    {
        HubReader reader = Reader(After(4), tries: 9);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Openings == 1);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await WaitsForAsync(s_answerTime);
        _clock.Advance(s_answerTime - s_tick);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 3);
        await WaitsForAsync(s_answerTime);
        _clock.Advance(s_answerTime - s_tick);
        _question.Asked.ShouldBe(0, "a tick is left");
        _clock.Advance(s_tick);
        await AskedAsync(1);
        HubNames(newest: 4);
        await WaitsForAsync(LastingReceiver.RepairedAfter - s_answerTime);
        _hub.Give(Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        reader.Close();
    }

    /// <summary>The item covers all up to the next event. So the receiver after a break may stay silent, with the last try, and nobody asks before the silence is over.</summary>
    [Fact]
    public async Task Read_ABreakBehindTheItemOfAResume_NeedsNoProof()
    {
        HubReader reader = Reader(After(4), tries: 2);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        reading = ReadAsync(reader);
        await WaitsForAsync(LastingReceiver.RepairedAfter - s_answerTime);
        int calls = _hub.Calls;
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Calls == calls + 1);
        await WaitsForAsync(LastingReceiver.RepairedAfter);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await UntilAsync(() => _clock.Waiting == 1);
        _hub.Give(Message(51));

        await ShouldGiveAsync(reader, reading, 51);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>An opening that fails is no break. The first receiver of the read may stay silent.</summary>
    [Fact]
    public async Task Read_TheFirstOpeningOfAResumeFails_IsNoBreak()
    {
        HubReader reader = Reader(After(4), tries: 2);
        _hub.Next.Enqueue(s_busy);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 1);
        await FallSilentAsync();
        HubNames(newest: 4);
        await WaitsForAsync(s_silence);
        _hub.Give(Message(5));

        await ShouldGiveAsync(reader, reading, 5);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>
    /// Whoever only looks whether the hub has the place gets no item, and the hub isn't asked for them. Once the read begins, the receiver has been silent for long enough.
    /// </summary>
    [Fact]
    public async Task Check_ABreakAtAResume_IsLookedIntoOnceTheReadBegins()
    {
        HubReader reader = Reader(After(4), tries: 2);
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> check = reader.CheckAsync(stop.Token).AsTask();
        await UntilAsync(() => _hub.Calls == 1);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Calls == 2);
        await WaitsForAsync(LastingReceiver.RepairedAfter); // And not for the answer time.
        _clock.Advance(s_silence);
        await UntilAsync(() => _clock.Waiting == 0);
        _question.Asked.ShouldBe(0);
        await stop.CancelAsync();
        (await SoonAsync(check)).Outcome.ShouldBe(PlaceOutcome.NoAnswer);

        Task<PartitionItem> reading = ReadAsync(reader);
        await AskedAsync(1);
        HubNames(newest: 50);

        await ShouldReportAsync(reader, reading, Gone(4));
        reader.Close();
    }

    /// <summary>The link breaks while somebody only looks, and the next receiver brings the event of the checkpoint. So the read has nothing to look for, and nobody asks before the silence is over.</summary>
    [Fact]
    public async Task Check_TheEventComesAfterABreakAtAResume_TheReadLooksForNothing()
    {
        HubReader reader = Reader(After(4), tries: 2);
        Task<PlaceCheck> check = reader.CheckAsync(TestContext.Current.CancellationToken).AsTask();
        await UntilAsync(() => _hub.Openings == 1);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(4));
        (await SoonAsync(check)).Outcome.ShouldBe(PlaceOutcome.Passed);

        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(LastingReceiver.RepairedAfter);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await WaitsForAsync(s_silence - LastingReceiver.RepairedAfter);
        _hub.Give(Message(5));
        await ShouldGiveAsync(reader, reading, 5);

        (_hub.Openings, _question.Asked).ShouldBe((2, 0));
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

    /// <summary>A question whose reply comes together with something else.</summary>
    private sealed class RepliesBeside(Action happens, RangeReply reply) : IHubQuestion
    {
        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            happens();
            return Task.FromResult(reply);
        }
    }

    /// <summary>A question whose first three replies are there as soon as the test gives them: whoever waits for it goes on within <see cref="Reply"/>. It doesn't hear that it was given up.</summary>
    /// <param name="next">The reply to the second and all others at once. Null if the test gives the second and the third too. The third is for all that follow it.</param>
    internal sealed class HeldQuestion(RangeReply? next = null) : IHubQuestion
    {
#pragma warning disable MA0173 // See above: what follows has to run at once.
        private readonly TaskCompletionSource<RangeReply>[] _replies = [new(), new(), new()];
#pragma warning restore MA0173

        public int Asked { get; private set; }

        public void Reply(RangeReply reply, int question = 1) => _replies[question - 1].SetResult(reply);

        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            Asked++;
            return Asked > 1 && next is not null
                ? Task.FromResult(next)
                : _replies[Math.Min(Asked, _replies.Length) - 1].Task;
        }
    }

    /// <summary>A failure of the question that ends the read, whatever else has come (decision 0166, point 6).</summary>
    internal static RangeReply EndsTheRead(string what) =>
        what is "no memory"
            ? new RangeReply(QuestionWay.Https, QuestionFailure.NoMemory)
            : new RangeReply(QuestionWay.Https, QuestionFailure.NoToken)
            {
                Token = new RequestEnd(
                    RequestEndReason.StrategyThrew,
                    TimeSpan.Zero,
                    Tries: 1,
                    LastFailure: null,
                    new InvalidOperationException("mine")
                ),
            };

    private async Task ShouldEndWithAsync(HubReader reader, Task<PartitionItem> reading, RangeReply reply)
    {
        LiveFailure failure = await ShouldFailAsync(reader, reading);
        (failure.Question, failure.Tries).ShouldBe((reply.Failure, reply.Token));
    }

    /// <summary>The question after a silence fails, and event 5 comes at the same time. It goes out first, and then the read ends.</summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public async Task Read_TheQuestionEndsTheReadBesideAnEvent_TheEventGoesFirst(string what)
    {
        RangeReply reply = EndsTheRead(what);
        HubReader reader = Reader(question: new RepliesBeside(() => _hub.Give(Message(5)), reply));
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);

        await ShouldGiveAsync(reader, reading, 5);
        await ShouldEndWithAsync(reader, ReadAsync(reader), reply);

        _hub.Openings.ShouldBe(1);
    }

    /// <summary>The same after a break. Event 4 alone is nothing new, so the read ends at once.</summary>
    [Theory]
    [InlineData("the strategy throws", true)]
    [InlineData("the strategy throws", false)]
    [InlineData("no memory", true)]
    public async Task Read_TheQuestionAfterABreakEndsTheReadBesideTheProof_WhatIsNewGoesFirst(string what, bool hasNew)
    {
        RangeReply reply = EndsTheRead(what);
        ReadOnlyMemory<byte>[] came = hasNew ? [Message(4), Message(5)] : [Message(4)];
        HubReader reader = Reader(question: new RepliesBeside(() => _hub.Give(came), reply));
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        _hub.End(s_broken);
        await LookInVainAsync(openings: 2);

        if (hasNew)
        {
            await ShouldGiveAsync(reader, reading, 5);
            reading = ReadAsync(reader);
        }
        await ShouldEndWithAsync(reader, reading, reply);

        _hub.Openings.ShouldBe(2);
    }

    /// <summary>
    /// The receiver ends at the same time, also in a way that ends the read by itself. The read ends with the failure of the question, but for a refused place, and nothing is opened anew. The strategy doesn't hear that a receiver
    /// has worked that broke before the repair.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Read_TheQuestionEndsTheReadBesideAnEnding_OnlyARefusalGoesFirst(bool isAfterABreak, bool isFinal)
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        NotedStrategy strategy = new() { Most = 9 };
        HubReader reader = Reader(
            question: new RepliesBeside(() => _hub.End(isFinal ? s_refused : s_broken), reply),
            strategy: strategy
        );
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        if (isAfterABreak)
        {
            _hub.End(s_broken);
            await LookInVainAsync(openings: 2);
        }
        else
        {
            await WaitsForAsync(s_silence);
            _clock.Advance(s_silence);
        }

        if (isFinal)
        {
            // The hub refuses the last event's place, and that goes before every other failure (decision 0200).
            (await reading).ShouldBe(PartitionItem.Failed);
            LiveFailure failure = reader.Failure.ShouldNotBeNull();
            (failure.PlaceLost?.Expected.Position.SequenceNumber, failure.Question, failure.Tries).ShouldBe(
                (4, null, null)
            );
        }
        else
        {
            await ShouldEndWithAsync(reader, reading, reply);
        }

        _hub.Openings.ShouldBe(isAfterABreak ? 2 : 1);
        if (!isFinal)
        {
            strategy.Heard.Count(static heard => heard is "Answered").ShouldBe(1, "event 4 came");
        }
    }

    /// <summary>The program gives its wait up while the hub is asked after a break. Then the question fails, and only then do the events come.</summary>
    [Fact]
    public async Task Read_AQuestionLeftOverFromALookEndsTheRead_IsHeardBehindTheEvents()
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HeldQuestion question = new();
        HubReader reader = Reader(question: question);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        _hub.End(s_broken);
        using (CancellationTokenSource stop = new())
        {
            Task<PartitionItem> wait = reader.ReadAsync(stop.Token).AsTask();
            await LookInVainAsync(openings: 2);
            await UntilAsync(() => question.Asked == 1);
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(wait));
        }
        // On a thread of the pool, so that all that waits for the reply goes on within it.
        await Task.Run(() => question.Reply(reply), TestContext.Current.CancellationToken);
        _hub.Give(Message(4), Message(5));

        await ShouldGiveAsync(reader, ReadAsync(reader), 5);
        await ShouldEndWithAsync(reader, ReadAsync(reader), reply);
    }

    /// <summary>The read has reported event 6 as unreadable, and only event 5 before it is back when the question fails. The read ends then, and doesn't wait for the rest.</summary>
    [Fact]
    public async Task Read_TheQuestionEndsTheReadBesideHalfOfTheProof_EndsAtOnce()
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HubReader reader = Reader(question: new RepliesBeside(() => _hub.Give(Message(5)), reply));
        _hub.Give(Message(5), Unreadable(6));
        await ShouldGiveAsync(reader, ReadAsync(reader), 5);
        (await SoonAsync(ReadAsync(reader))).ShouldBe(PartitionItem.Gap);
        Task<PartitionItem> reading = ReadAsync(reader);
        _hub.End(s_broken);
        await LookInVainAsync(openings: 2);

        await ShouldEndWithAsync(reader, reading, reply);

        _hub.Openings.ShouldBe(2);
    }

    /// <summary>Event 5 comes during the question, which is given up. It fails only then. The read hears of that all the same, behind what has come meanwhile.</summary>
    [Fact]
    public async Task Read_AQuestionThatWasGivenUpEndsTheReadLater_IsHeard()
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HeldQuestion question = new();
        HubReader reader = Reader(question: question);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);
        await UntilAsync(() => question.Asked == 1);
        _hub.Give(Message(5));
        await ShouldGiveAsync(reader, reading, 5);
        reading = ReadAsync(reader);
        await Task.Run(() => question.Reply(reply), TestContext.Current.CancellationToken);
        _hub.Give(Message(6));

        await ShouldGiveAsync(reader, reading, 6);
        await ShouldEndWithAsync(reader, ReadAsync(reader), reply);
    }

    /// <summary>
    /// The link ends during the question, which is given up. It fails while the hub is opened anew. Whatever comes of that opening, there is no other one, and the read ends with the failure of the question.
    /// The strategy hears of no success if the opening has failed for a while only. It is the same if the program gives its wait up during the opening and comes back.
    /// </summary>
    [Theory]
    [InlineData("busy", false)]
    [InlineData("busy", true)]
    [InlineData("refused", false)]
    [InlineData("refused", true)]
    [InlineData("opens", false)]
    [InlineData("opens", true)]
    public async Task Read_AQuestionThatWasGivenUpEndsTheReadDuringAnOpening_OpensNoMore(string opening, bool comesBack)
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HeldQuestion question = new();
        NotedStrategy strategy = new() { Most = 9 };
        HubReader reader = Reader(question: question, strategy: strategy);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        using CancellationTokenSource stop = new();
        Task<PartitionItem> reading = reader.ReadAsync(stop.Token).AsTask();
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);
        await UntilAsync(() => question.Asked == 1);
        _hub.IsSilent = true;
        _hub.Refuses = opening switch
        {
            "busy" => s_busy,
            "refused" => s_refused,
            _ => null,
        };
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        if (comesBack)
        {
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(reading));
        }
        await Task.Run(() => question.Reply(reply), TestContext.Current.CancellationToken);
        reading = comesBack ? ReadAsync(reader) : reading;
        _hub.Speak();

        (await SoonAsync(reading)).ShouldBe(PartitionItem.Failed);
        await UntilAsync(() => _hub.Open == 0 && _clock.Waiting == 0); // An opening can still be under way as the read ends.
        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        // If the program comes back, the question has failed before the refusal is taken, and nothing else is looked at.
        bool isRefusal = opening is "refused" && !comesBack;
        (failure.Question, failure.Tries, failure.PlaceLost is not null).ShouldBe(
            isRefusal ? (null, null, true) : (reply.Failure, reply.Token, false)
        );

        _hub.Openings.ShouldBe(2);
        if (opening is not "refused")
        {
            strategy.Heard.Count(static heard => heard is "Answered").ShouldBe(1, "event 4 came");
        }
    }

    /// <summary>The same at a start that names no event. The new receiver has nothing to show, and the read ends without a wait for the next thing that comes.</summary>
    [Fact]
    public async Task Read_AQuestionThatWasGivenUpEndsTheReadDuringAnOpeningWithoutAPlace_EndsAtOnce()
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HeldQuestion question = new();
        HubReader reader = Reader(tries: 9, question: question);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 1);
        await WaitsForAsync(LastingReceiver.RepairedAfter);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await WaitsForAsync(s_silence - LastingReceiver.RepairedAfter);
        _clock.Advance(s_silence - LastingReceiver.RepairedAfter);
        await UntilAsync(() => question.Asked == 1);
        _hub.IsSilent = true;
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await Task.Run(() => question.Reply(reply), TestContext.Current.CancellationToken);
        _hub.Speak();

        await ShouldEndWithAsync(reader, reading, reply);

        (_hub.Openings, question.Asked).ShouldBe((2, 1));
    }

    /// <summary>Two questions were given up. The first one fails, and right behind that the second one ends without anything new. The failure still counts.</summary>
    [Fact]
    public async Task Read_TwoQuestionsWereGivenUp_TheFailureOfTheFirstIsHeard()
    {
        RangeReply reply = EndsTheRead("the strategy throws");
        HeldQuestion question = new();
        HubReader reader = Reader(question: question);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        for (int asked = 1; asked <= 2; asked++)
        {
            Task<PartitionItem> silent = ReadAsync(reader);
            await WaitsForAsync(s_silence);
            _clock.Advance(s_silence);
            await UntilAsync(() => question.Asked == asked);
            _hub.Give(Message(4 + asked));
            await ShouldGiveAsync(reader, silent, 4 + asked);
        }
        Task<PartitionItem> reading = ReadAsync(reader);
        await Task.Run(
            () =>
            {
                question.Reply(reply);
                question.Reply(new RangeReply(QuestionWay.Https, QuestionFailure.GivenUp), question: 2);
            },
            TestContext.Current.CancellationToken
        );
        _hub.Give(Message(7));

        await ShouldGiveAsync(reader, reading, 7);
        await ShouldEndWithAsync(reader, ReadAsync(reader), reply);
    }

    /// <summary>
    /// The program gives its wait up while the hub is asked after a break. Then the hub names event 6, and only events 4 and 9 come. So 6 has gone, also if the hub's oldest event is still 4.
    /// </summary>
    [Fact]
    public async Task Read_AQuestionLeftOverFromALookHasNamedAnEvent_CountsForTheJump()
    {
        HeldQuestion question = new(Names(newest: 9, oldest: 4));
        HubReader reader = Reader(question: question);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        _hub.End(s_broken);
        using (CancellationTokenSource stop = new())
        {
            Task<PartitionItem> wait = reader.ReadAsync(stop.Token).AsTask();
            await LookInVainAsync(openings: 2);
            await UntilAsync(() => question.Asked == 1);
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SoonAsync(wait));
        }
        await Task.Run(() => question.Reply(Names(newest: 6, oldest: 4)), TestContext.Current.CancellationToken);
        _hub.Give(Message(4), Message(9));

        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.LivePositionMissing, Position(4), Position(9))
        );
        await ShouldGiveAsync(reader, ReadAsync(reader), 9);

        reader.Close();

        static RangeReply Names(long newest, long oldest) =>
            new(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time)));
    }

    /// <summary>
    /// The silence goes on over a break, and is over when the new receiver has been open for a second. That one has failed before the repair, so the strategy decides on the next opening (ITEM-25). If
    /// there is one, it still knows what it looks for.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Read_ASilenceIsOverBeforeTheRepair_IsAFailedTry(int tries)
    {
        TimeSpan second = TimeSpan.FromSeconds(1);
        HubNames(newest: 5);
        HubReader reader = Reader(new Start.Newest(), tries: tries);
        Task<PartitionItem> reading = ReadAsync(reader);
        await UntilAsync(() => _hub.Calls == 1);
        await WaitsForAsync(LastingReceiver.RepairedAfter);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await WaitsForAsync(s_silence - LastingReceiver.RepairedAfter);
        _clock.Advance(s_silence - LastingReceiver.RepairedAfter - second);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 2);
        await WaitsForAsync(second);
        _clock.Advance(second);
        await AskedAsync(2);
        HubNames(newest: 50);

        if (tries is 1)
        {
            LiveFailure failure = await ShouldFailAsync(reader, reading);
            HubEnding ending = failure.Ending.ShouldNotBeNull();
            (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.Receiving));
        }
        else
        {
            await LookInVainAsync(openings: 3);
            await ShouldReportAsync(reader, reading, StartGone(6));
            _hub.Avoided.ShouldBe([null, null, _hub.Connection]);
            reader.Close();
        }
        (_hub.Openings, _question.Asked).ShouldBe((tries + 1, 2));
    }

    /// <summary>
    /// After the repair, a silence is no failure. The look needs a new receiver, and the strategy grants none, not even as the first try. The read ends then, and names no receiver that has failed.
    /// </summary>
    [Fact]
    public async Task Read_NoTryIsGrantedAfterASilence_NamesNoFailedReceiver()
    {
        NotedStrategy strategy = new();
        HubReader reader = Reader(strategy: strategy);
        _hub.Give(Message(4));
        await ShouldGiveAsync(reader, ReadAsync(reader), 4);
        Task<PartitionItem> reading = ReadAsync(reader);
        await WaitsForAsync(s_silence);
        _clock.Advance(s_silence);
        await AskedAsync(1);
        strategy.Most = 0;
        HubNames(newest: 9);

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Ending.ShouldBeNull();
        failure.Tries.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.Refused);
        _hub.Openings.ShouldBe(1);
    }

    /// <summary>The same behind a gap item that covers all up to the next event. Then a silent receiver is no failed try, and the read goes on with the one that there is.</summary>
    [Fact]
    public async Task Read_ASilenceBehindTheItemIsOverBeforeTheRepair_IsNoFailedTry()
    {
        TimeSpan second = TimeSpan.FromSeconds(1);
        (HubReader reader, Task<PartitionItem> reading) = await SilentBehindFourAsync(tries: 1);
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        reading = ReadAsync(reader);
        TimeSpan toRepair = LastingReceiver.RepairedAfter - s_answerTime;
        await WaitsForAsync(toRepair);
        _clock.Advance(toRepair);
        await WaitsForAsync(s_silence - toRepair);
        _clock.Advance(s_silence - toRepair - second);
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 3);
        await WaitsForAsync(second);
        _clock.Advance(second);
        await AskedAsync(2);
        HubNames(newest: 60);
        await UntilAsync(() => _hub.Openings == 4);
        _hub.Give(Message(61));

        await ShouldGiveAsync(reader, reading, 61);

        reader.Close();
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

    /// <summary>In a silence before the first event, the hub names 8. Then it gives 6 and 9, and says that nothing has gone. The name from before the first event tells of the loss, wherever the read starts.</summary>
    [Theory]
    [InlineData("earliest")]
    [InlineData("newest")]
    [InlineData("at a number")]
    public async Task Read_AnAnswerBeforeTheFirstEventHasNamedALaterOne_CountsAtTheJump(string start)
    {
        HubReader reader;
        Task<PartitionItem> reading;
        if (start is "earliest")
        {
            reader = Reader();
            reading = ReadAsync(reader);
            await FallSilentAsync();
        }
        else
        {
            (reader, reading) = await SilentAtTheStartAsync(
                start is "newest" ? new Start.Newest() : new Start.AtNumber(6)
            );
        }
        HubNames(newest: 8);
        await UntilAsync(() => _hub.Openings == 2);
        HubNames(newest: 9);
        _hub.Give(Message(6), Message(9));

        await ShouldGiveAsync(reader, reading, 6);
        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.LivePositionMissing, Position(6), Position(9))
        );
        await ShouldGiveAsync(reader, ReadAsync(reader), 9);

        reader.Close();
    }

    /// <summary>
    /// The read goes on behind 4. The hub names an 8, and then its first event is another 8. Behind a checkpoint's event each name counts, so the first 8 is still known. Without such an event, the read would begin with the
    /// 8 that came, and nothing up to that would count.
    /// </summary>
    [Fact]
    public async Task Read_BehindACheckpointTheFirstEventHasTheNumberOfANamedOne_RemembersTheNamedOne()
    {
        HubReader reader = Reader(After(4));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 8, milliseconds: 1);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(8));

        await ShouldReportAsync(reader, reading, new Gap(GapReason.LivePositionMissing, Position(4), Position(8)));
        await ShouldGiveAsync(reader, ReadAsync(reader), 8);

        reader.Remembered.IsDueBefore(Position(8)).ShouldBeTrue();
        reader.Remembered.IsDueBefore(Position(8, milliseconds: 1)).ShouldBeFalse();
        reader.Close();
    }

    /// <summary>
    /// A read from the earliest event on. In one silence, the hub names 0 and 8, and in the next one 0 and 12. Then it gives 6 and 9. The 0 is from before the first event, so it takes no place, and the read knows of 8.
    /// </summary>
    [Fact]
    public async Task Read_TwoAnswersBeforeTheEarliestEvent_TheLowerNameStaysKnown()
    {
        HubReader reader = Reader();
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 8);
        await LookInVainAsync(openings: 2);
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(s_silence);
        await AskedAsync(2);
        HubNames(newest: 12);
        await UntilAsync(() => _hub.Openings == 3);
        HubNames(newest: 12);
        _hub.Give(Message(6), Message(9));

        await ShouldGiveAsync(reader, reading, 6);
        await ShouldReportAsync(
            reader,
            ReadAsync(reader),
            new Gap(GapReason.LivePositionMissing, Position(6), Position(9))
        );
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

    /// <summary>
    /// The same, but the start would open its receiver at event 5 too: at the newest event, at the number of that one, or ahead of it. So this receiver is the one of the start, and nothing that it has brought is let go.
    /// </summary>
    [Theory]
    [InlineData(null, new long[] { 5, 6, 7 }, new long[] { 6, 7 })]
    [InlineData(null, new long[] { 6, 7 }, new long[] { 6, 7 })]
    [InlineData(5L, new long[] { 5, 6 }, new long[] { 5, 6 })]
    [InlineData(6L, new long[] { 5, 6 }, new long[] { 6 })]
    [InlineData(8L, new long[] { 5, 7, 8 }, new long[] { 8 })]
    public async Task Read_TheHubNamesLessAndTheReadBeginsAtTheLook_KeepsTheReceiver(
        long? number,
        long[] found,
        long[] given
    )
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(StartAt(number));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give([.. found.Select(static one => Message(one))]);
        await ShouldKeepTheLookAsync(() => reading.IsCompleted);

        await ShouldGiveAsync(reader, reading, given);

        (_hub.Openings, _question.Asked).ShouldBe((2, 2));
        reader.Close();
    }

    /// <summary>The start is at 0, and that is the newest event too. The hub is opened at its beginning there, which is the same place.</summary>
    [Fact]
    public async Task Read_TheHubNamesNoneAndTheReadBeginsAtTheFirstEventOfAll_KeepsTheReceiver()
    {
        HubNames(newest: 0);
        HubReader reader = Reader(new Start.AtNumber(0));
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNamesNone();
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(0), Message(1));
        await ShouldKeepTheLookAsync(() => reading.IsCompleted);

        await ShouldGiveAsync(reader, reading, 0, 1);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(0)]);
        reader.Close();
    }

    /// <summary>The look brings only a later event. The rules of the start hold for it: the hub is asked what has gone before it, once.</summary>
    [Theory]
    [InlineData(null, 6)]
    [InlineData(5L, 5)]
    public async Task Read_TheHubNamesLessAndTheLookBringsALaterEvent_AsksWhatHasGone(long? number, long from)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(StartAt(number));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(8));
        await ShouldKeepTheLookAsync(() => _question.Asked == 3);
        HubNames(newest: 8, oldest: 8);

        await ShouldReportAsync(
            reader,
            reading,
            new Gap(GapReason.StartUnavailable, LastKnown: null, Position(8), Requested: from)
        );
        await ShouldGiveAsync(reader, ReadAsync(reader), 8);

        (_hub.Openings, _question.Asked).ShouldBe((2, 3));
        reader.Close();
    }

    /// <summary>
    /// The later event has no time that can be used. It settles the look, and the rules of the start hold for it: the hub is asked what has gone before it, the gap item comes, and then its error ends the read.
    /// </summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndTheKeptEventCannotBeUsed_EndsTheRead()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.Newest());
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(8, static own => own[5] = Text("x")));
        await ShouldKeepTheLookAsync(() => _question.Asked == 3 || reading.IsCompleted);
        (_question.Asked, reading.IsCompleted).ShouldBe((3, false));
        HubNames(newest: 8, oldest: 8);

        await ShouldReportAsync(reader, reading, StartGone(6));
        LiveError error = (await ShouldFailAsync(reader, ReadAsync(reader))).Error.ShouldNotBeNull();

        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.EnqueuedTimeUnusable, 8));
        _hub.Openings.ShouldBe(2);
    }

    /// <summary>The look has brought something, and the reader has gone on with that receiver.</summary>
    private async Task ShouldKeepTheLookAsync(Func<bool> hasGoneOn)
    {
        await UntilAsync(() => hasGoneOn() || _hub.Openings > 2);
        _hub.Openings.ShouldBe(2);
    }

    /// <summary>The start is ahead at 8, and the look brings 6 without a time that can be used. That settles the look, and 6 is passed over like any event before the start.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndAnEventBeforeTheStartCannotBeUsed_KeepsTheReceiver()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(8));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(6, static own => own[5] = Text("x")), Message(8));
        await ShouldKeepTheLookAsync(() => reading.IsCompleted);

        await ShouldGiveAsync(reader, reading, 8);

        _hub.Openings.ShouldBe(2);
        reader.Close();
    }

    /// <summary>The same, and then comes 6 again. The first one has been passed over on this receiver, so the number doesn't rise.</summary>
    [Fact]
    public async Task Read_TheHubNamesLessAndTheNumberDoesNotRiseBehindTheLook_EndsTheRead()
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(8));
        HubNames(newest: 2);
        await UntilAsync(() => _hub.Openings == 2);
        _hub.Give(Message(6, static own => own[5] = Text("x")), Message(6));
        await ShouldKeepTheLookAsync(() => reading.IsCompleted);

        LiveError error = (await ShouldFailAsync(reader, reading)).Error.ShouldNotBeNull();

        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.SequenceNumberNotRising, 6));
    }

    private static Start StartAt(long? number) => number is { } first ? new Start.AtNumber(first) : new Start.Newest();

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
    [InlineData("nothing comes")]
    [InlineData("the link breaks")]
    [InlineData("it doesn't open")]
    public async Task Read_TheLookAtTheNewestEventFails_IsMadeAgain(string how)
    {
        (HubReader reader, Task<PartitionItem> reading) = await SilentAtTheStartAsync(new Start.AtNumber(3), tries: 2);
        _hub.Next.Enqueue(how is "it doesn't open" ? s_busy : null);
        _hub.Next.Enqueue(s_refused);
        HubNames(newest: 2);
        if (how is "nothing comes")
        {
            await LookInVainAsync(openings: 2);
        }
        else if (how is "the link breaks")
        {
            await UntilAsync(() => _hub.Openings == 2);
            _hub.End(s_broken);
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

    /// <summary>
    /// The read goes on from a checkpoint at 4. All of that has gone, and the item says so. The link breaks, the next receiver brings 70, and the strategy throws as it hears of that. The item has covered all up to
    /// 70 already, so no other one comes.
    /// </summary>
    [Fact]
    public async Task Read_TheStrategyThrowsBehindTheItemThatAllHasGone_GivesNoSecondOne()
    {
        NotedStrategy strategy = new();
        HubReader reader = Reader(After(4), strategy: strategy);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        HubNames(newest: 50);
        await LookInVainAsync(openings: 2);
        await ShouldReportAsync(reader, reading, Gone(4));
        reading = ReadAsync(reader);
        // The second receiver has to count as repaired, or its break is a failed try, and the strategy hears of that.
        await UntilAsync(() => _clock.Waiting == 1);
        _clock.Advance(LastingReceiver.RepairedAfter);
        await UntilAsync(() => _clock.Waiting == 1);
        strategy.ThrowsIn = "Ended";
        _hub.End(s_broken);
        await UntilAsync(() => _hub.Openings == 3);
        _hub.Give(Message(70));

        LiveFailure failure = await ShouldFailAsync(reader, reading);

        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(strategy.Mistake);
    }

    /// <summary>
    /// The hub refuses the place of the event that it had named as its newest one, and never had an event by its own account. The strategy throws as it hears of the refusal. The item in front says already that the
    /// partition has another history. So the strategy's failure comes behind it, and not the refusal (decision 0200, point 2).
    /// </summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtTheRefusalOfTheNewestEvent_ComesBehindTheItem()
    {
        NotedStrategy strategy = new();
        HubNames(newest: 5);
        HubReader reader = Reader(new Start.AtNumber(3), strategy: strategy);
        Task<PartitionItem> reading = ReadAsync(reader);
        await FallSilentAsync();
        strategy.ThrowsIn = "Ended";
        _hub.Next.Enqueue(s_refused);
        HubNamesNone();

        await ShouldReportAsync(reader, reading, new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null));
        LiveFailure failure = await ShouldFailAsync(reader, ReadAsync(reader));

        failure.PlaceLost.ShouldBeNull();
        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(strategy.Mistake);
    }
}
