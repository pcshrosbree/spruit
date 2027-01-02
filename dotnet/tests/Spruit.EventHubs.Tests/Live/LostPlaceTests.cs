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

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The link of a live read breaks, and the hub no longer has the read's last event, or has another one under its number (ITEM-18, "A lost place" and "A mismatch"). A gap item
/// says so, and the hub is asked nothing for that.
/// </summary>
public sealed class LostPlaceTests
{
    private const string Offset = "100";

    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();

    private HubReader Reader(Start? start = null) =>
        new(
            new HubAccess(_hub, _strategy, Limit: null, new StorageMemory(), _clock, _question),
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
            answerTime: TimeSpan.FromSeconds(30)
        );

    private static byte[] Annotations(long number, Action<byte[][]>? change)
    {
        byte[][] own = LiveMessages.HubsOwn(number);
        change?.Invoke(own);
        return Section(0x72, LongMap(own));
    }

    private static ReadOnlyMemory<byte> Message(long number, Action<byte[][]>? change = null) =>
        (byte[])[.. Annotations(number, change), .. Section(0x75, Binary(1, 2, 3))];

    /// <summary>One that cannot be read, and says which event it is: it has the annotations twice.</summary>
    private static ReadOnlyMemory<byte> Unreadable(long number, Action<byte[][]>? change = null) =>
        (byte[])[.. Annotations(number, change), .. Message(number, change).Span];

    private static void ATickLater(byte[][] own) => own[5] = LiveMessages.Timestamp(LiveMessages.Time + 1);

    private static EventPosition Position(long number, int milliseconds = 0) =>
        new(number, s_time.AddMilliseconds(milliseconds));

    private static Reference Event(long number, int milliseconds = 0) => new(Position(number, milliseconds), Offset);

    private static Gap Lost(long? last, long? next) =>
        new(
            GapReason.LivePositionMissing,
            last is { } known ? Position(known) : null,
            next is { } found ? Position(found) : null
        );

    private static Gap InPlaceOf(long number, long? last) =>
        new(
            GapReason.EventUnreadable,
            last is { } known ? Position(known) : null,
            NextFound: null,
            UnreadableEvent: Position(number)
        );

    private static Gap Mismatched(long last) => new(GapReason.PositionMismatch, Position(last), NextFound: null);

    private void HubSays(long oldest, long newest) =>
        _question.Answer(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, Offset, s_time)))
        );

    private static Task<PartitionItem> ReadAsync(HubReader reader) => SoonAsync(reader.ReadAsync(Cancel).AsTask());

    private static async Task ShouldGiveAsync(HubReader reader, params long[] numbers)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static async Task ShouldReportAsync(HubReader reader, Gap gap)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    /// <summary>The read ends with this, and leaves nothing open.</summary>
    private async Task ShouldFailAsync(HubReader reader, LiveFailure failure, long last)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(failure with { LastSequenceNumber = last });
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        (_hub.Open, _clock.Waiting).ShouldBe((0, 0));
    }

    /// <summary>The program has had event 5, and the link has broken behind it.</summary>
    private async Task<HubReader> BrokenBehindFiveAsync()
    {
        HubReader reader = Reader();
        _hub.Give(Message(4), Message(5));
        await ShouldGiveAsync(reader, 4, 5);
        _hub.End(s_broken);
        return reader;
    }

    /// <summary>The same, and events 6 and 7 were reported as unreadable behind event 5.</summary>
    private async Task<HubReader> BrokenBehindAnUnreadableSevenAsync()
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Unreadable(6), Unreadable(7));
        await ShouldGiveAsync(reader, 5);
        await ShouldReportAsync(reader, InPlaceOf(6, last: 5));
        await ShouldReportAsync(reader, InPlaceOf(7, last: 5));
        _hub.End(s_broken);
        return reader;
    }

    /// <summary>Event 6 may have been there and be gone, also if event 6 itself comes: nobody saw what the hub had.</summary>
    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public async Task Read_ALaterEventComesFirst_IsReportedAndTheReadGoesOn(long next)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(next), Message(next + 1));

        await ShouldReportAsync(reader, Lost(5, next));
        await ShouldGiveAsync(reader, next, next + 1);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5)]);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Answered", "may I, 0 failed", "Answered"]);
        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The item is for the step to event 8 alone. Behind that, a jump is one like any other.</summary>
    [Fact]
    public async Task Read_AJumpBehindTheFoundEvent_IsAskedAbout()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(8), Message(12));

        await ShouldReportAsync(reader, Lost(5, 8));
        await ShouldGiveAsync(reader, 8);
        _question.Asked.ShouldBe(0);
        HubSays(oldest: 12, newest: 12);
        await ShouldReportAsync(reader, Lost(8, 12));
        await ShouldGiveAsync(reader, 12);

        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    [Fact]
    public async Task Read_TheFoundEventCannotBeRead_IsNamedAndThenReported()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Unreadable(8), Message(9));

        await ShouldReportAsync(reader, Lost(5, 8));
        await ShouldReportAsync(reader, InPlaceOf(8, last: 5));
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The number shows the loss, whatever else of the event can't be used. If the number can't be, nothing shows it.</summary>
    [Theory]
    [InlineData("the time")]
    [InlineData("the offset")]
    [InlineData("the number")]
    public async Task Read_AFieldOfTheFoundEventCannotBeUsed_ReportsTheLossIfTheNumberShowsIt(string what)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        int field = what switch
        {
            "the number" => 1,
            "the offset" => 3,
            _ => 5,
        };
        _hub.Give(Message(8, own => own[field] = field == 3 ? Binary(1) : Text("x")));

        if (field != 1)
        {
            await ShouldReportAsync(reader, Lost(5, field == 3 ? 8 : null));
        }

        LiveError error = what switch
        {
            "the number" => new(LiveFault.SequenceNumberUnusable, SequenceNumber: null, s_time),
            "the offset" => new(LiveFault.OffsetUnusable, 8, s_time),
            _ => new(LiveFault.EnqueuedTimeUnusable, 8, EnqueuedTime: null),
        };
        await ShouldFailAsync(reader, LiveFailure.Of(error), last: 5);
    }

    /// <summary>The number of the last event itself, or a lower one, shows no loss.</summary>
    [Fact]
    public async Task Read_TheLastEventComesWithoutATime_EndsWithoutAnItem()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(5, static own => own[5] = Text("x")));

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(new LiveError(LiveFault.EnqueuedTimeUnusable, 5, EnqueuedTime: null)),
            last: 5
        );
    }

    [Fact]
    public async Task Read_AnotherEventUnderTheLastNumber_IsReportedAndEndsTheRead()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(5, ATickLater), Message(6));

        await ShouldReportAsync(reader, Mismatched(last: 5));
        await ShouldFailAsync(reader, LiveFailure.Of(new Mismatch(Event(5), Event(5, 1))), last: 5);
    }

    /// <summary>The hub was asked for number 5 or a greater one. Whether the lower one can be read is no matter.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ALowerNumberComes_EndsWithoutAnItem(bool isReadable)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(isReadable ? Message(4) : Unreadable(4), Message(5), Message(6));

        await ShouldFailAsync(
            reader,
            LiveFailure.Of(new LiveError(LiveFault.SequenceNumberNotRising, 4, s_time)),
            last: 5
        );
    }

    /// <summary>What was reported as unreadable has gone too. The program has had event 5 last.</summary>
    [Fact]
    public async Task Read_TheUnreadableEventHasGoneToo_IsReportedFromTheLastOneOn()
    {
        HubReader reader = await BrokenBehindAnUnreadableSevenAsync();
        _hub.Give(Message(9));

        await ShouldReportAsync(reader, Lost(5, 9));
        await ShouldGiveAsync(reader, 9);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>All between event 5 and event 7 was seen and reported, so nothing is missing. Event 6 can be there still, or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_OnlyTheUnreadableEventIsLeft_GoesOnBehindItWithoutASign(bool hasTheOneBefore)
    {
        HubReader reader = await BrokenBehindAnUnreadableSevenAsync();
        if (hasTheOneBefore)
        {
            _hub.Give(Unreadable(6));
        }
        _hub.Give(Unreadable(7), Message(8));

        await ShouldGiveAsync(reader, 8);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The hub removes its oldest events first. So if event 6 is there and event 7 isn't, that is not their age.</summary>
    [Fact]
    public async Task Read_TheOneBeforeTheUnreadableEventIsLeftAlone_EndsTheRead()
    {
        HubReader reader = await BrokenBehindAnUnreadableSevenAsync();
        _hub.Give(Unreadable(6), Message(9));

        await ShouldFailAsync(reader, LiveFailure.Of(new PlaceLost(Event(7), Event(9))), last: 5);
    }

    /// <summary>It can be read or not: the number and the time show that it is another one.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Read_AnotherEventUnderTheUnreadableNumber_IsReportedAndEndsTheRead(bool isReadable, bool hasLast)
    {
        HubReader reader = await BrokenBehindAnUnreadableSevenAsync();
        if (hasLast)
        {
            _hub.Give(Message(5));
        }
        _hub.Give(isReadable ? Message(7, ATickLater) : Unreadable(7, ATickLater));

        await ShouldReportAsync(reader, Mismatched(last: 5));
        await ShouldFailAsync(reader, LiveFailure.Of(new Mismatch(Event(7), Event(7, 1))), last: 5);
    }

    /// <summary>
    /// The program has had no event at all: the read began at the earliest one, or at the event of a checkpoint, and that one couldn't be read. So the item names none as the last one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_OnlyAnUnreadableEventBeforeTheBreakAndItHasGone_IsReportedWithoutALastOne(bool atAnEvent)
    {
        HubReader reader = Reader(
            atAnEvent ? new Start.Resume(Event(6), IsDue: true, MergeTime: null, PastUnreadable: false) : null
        );
        _hub.Give(Unreadable(6));
        await ShouldReportAsync(reader, InPlaceOf(6, last: null));
        _hub.End(s_broken);
        _hub.Give(Message(9));

        await ShouldReportAsync(reader, Lost(last: null, 9));
        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([atAnEvent ? HubPlace.At(6) : HubPlace.Beginning, HubPlace.At(6)]);
        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>
    /// The hub was opened at event 6, since that one was reported as unreadable and no event was given out. It gives a lower one, so it isn't what was asked for (decision 0171). No item
    /// comes for that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ALowerNumberThanTheReportedEventComes_EndsWithoutAnItem(bool isReadable)
    {
        HubReader reader = Reader();
        _hub.Give(Unreadable(5), Unreadable(6));
        await ShouldReportAsync(reader, InPlaceOf(5, last: null));
        await ShouldReportAsync(reader, InPlaceOf(6, last: null));
        _hub.End(s_broken);
        _hub.Give(isReadable ? Message(5) : Unreadable(5), Unreadable(6), Message(7));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        reader.Failure.ShouldBe(LiveFailure.Of(new LiveError(LiveFault.SequenceNumberNotRising, 5, s_time)));
        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(6)]);
    }

    /// <summary>
    /// The hub no longer has event 5, at which the read goes on, and an item has said so. Then events 7 and 8 can't be read, and the link breaks. The place is still event 5, so the
    /// hub may give 7 again. If 8 has gone too, the item names event 5 as the last one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheEventOfTheCheckpointHadGoneBeforeTheBreak_IsStillThePlace(bool isStillThere)
    {
        HubReader reader = Reader(new Start.Resume(Event(5), IsDue: false, MergeTime: s_time, PastUnreadable: false));
        _hub.Give(Unreadable(7), Unreadable(8));
        await ShouldReportAsync(reader, Lost(5, 7));
        await ShouldReportAsync(reader, InPlaceOf(7, last: 5));
        await ShouldReportAsync(reader, InPlaceOf(8, last: 5));
        _hub.End(s_broken);
        if (isStillThere)
        {
            _hub.Give(Unreadable(7), Unreadable(8), Message(9));
        }
        else
        {
            _hub.Give(Message(9));
            await ShouldReportAsync(reader, Lost(5, 9));
        }

        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>The hub was made again, and hasn't come as far as event 6 yet, which was reported as unreadable. So it refuses the place, and the error names that event.</summary>
    [Fact]
    public async Task Read_TheHubRefusesTheReportedEvent_NamesIt()
    {
        HubReader reader = Reader();
        _hub.Next.Enqueue(null);
        _hub.Next.Enqueue(new HubEnding(HubEndingKind.PlaceRefused, HubStep.OpeningLink, Connection: 3));
        _hub.Give(Unreadable(5), Unreadable(6));
        await ShouldReportAsync(reader, InPlaceOf(5, last: null));
        await ShouldReportAsync(reader, InPlaceOf(6, last: null));
        _hub.End(s_broken);

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        reader.Failure.ShouldBe(LiveFailure.Of(new PlaceLost(Event(6), Found: null)));
        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(6)]);
    }

    /// <summary>The hub no longer has event 5 of the checkpoint, and event 7 can't be read. After the break, it gives a number below 5, at which it was opened. So it isn't what was asked for.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_ALowerNumberThanTheCheckpointsThatHadGone_EndsWithoutAnItem(bool isReadable)
    {
        HubReader reader = Reader(new Start.Resume(Event(5), IsDue: false, MergeTime: s_time, PastUnreadable: false));
        _hub.Give(Unreadable(7));
        await ShouldReportAsync(reader, Lost(5, 7));
        await ShouldReportAsync(reader, InPlaceOf(7, last: 5));
        _hub.End(s_broken);
        _hub.Give(isReadable ? Message(4) : Unreadable(4), Unreadable(7), Message(8));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveError error = reader.Failure.ShouldNotBeNull().Error.ShouldNotBeNull();
        (error.Fault, error.SequenceNumber).ShouldBe((LiveFault.SequenceNumberNotRising, 4));
        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
    }

    /// <summary>The same, and the hub has another event under the number of event 5 now. That is another history, as for an event that was given out.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AnotherEventUnderTheNumberOfTheCheckpointsThatHadGone_IsReportedAndEndsTheRead(
        bool isReadable
    )
    {
        HubReader reader = Reader(new Start.Resume(Event(5), IsDue: false, MergeTime: s_time, PastUnreadable: false));
        _hub.Give(Unreadable(7));
        await ShouldReportAsync(reader, Lost(5, 7));
        await ShouldReportAsync(reader, InPlaceOf(7, last: 5));
        _hub.End(s_broken);
        _hub.Give(isReadable ? Message(5, ATickLater) : Unreadable(5, ATickLater), Unreadable(7), Message(8));

        await ShouldReportAsync(reader, Mismatched(last: 5));
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        reader.Failure.ShouldNotBeNull().Mismatch.ShouldBe(new Mismatch(Event(5), Event(5, 1)));
    }

    /// <summary>The hub has shown event 5, at which the read goes on, and event 6 can't be read. So the hub is opened at 5 again, and 6 has to come back too.</summary>
    [Fact]
    public async Task Read_AnUnreadableEventBehindTheOneOfTheCheckpoint_LeavesThePlaceThere()
    {
        HubReader reader = Reader(new Start.Resume(Event(5), IsDue: false, MergeTime: s_time, PastUnreadable: false));
        _hub.Give(Message(5), Unreadable(6));
        await ShouldReportAsync(reader, InPlaceOf(6, last: 5));
        _hub.End(s_broken);
        _hub.Give(Message(5), Unreadable(6), Message(7));

        await ShouldGiveAsync(reader, 7);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>The read went on at event 5 and has given event 6 since. Event 7 can't be read. So event 6 is the place, and no longer the one of the checkpoint.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_AnEventWasGivenBehindTheOneOfTheCheckpoint_IsThePlace(bool hadGone)
    {
        HubReader reader = Reader(new Start.Resume(Event(5), IsDue: false, MergeTime: s_time, PastUnreadable: false));
        if (hadGone)
        {
            _hub.Give(Message(6), Unreadable(7));
            await ShouldReportAsync(reader, Lost(5, 6));
        }
        else
        {
            _hub.Give(Message(5), Message(6), Unreadable(7));
        }
        await ShouldGiveAsync(reader, 6);
        await ShouldReportAsync(reader, InPlaceOf(7, last: 6));
        _hub.End(s_broken);
        _hub.Give(Message(6), Unreadable(7), Message(8));

        await ShouldGiveAsync(reader, 8);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(6)]);
        reader.Close();
    }

    /// <summary>
    /// The read goes on behind event 5, whether the program has had that one, or it was only the newest one at an earlier start. The hub has shown it once, and then the link breaks.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheEventOfTheCheckpointHasGoneSinceItWasSeen_IsReportedFromThatOneOn(bool wasHad)
    {
        HubReader reader = Reader(
            new Start.Resume(Event(5), IsDue: false, MergeTime: wasHad ? s_time : null, PastUnreadable: false)
        );
        _hub.Give(Message(5));
        _hub.End(s_broken);
        _hub.Give(Message(8));

        await ShouldReportAsync(reader, Lost(5, 8));
        await ShouldGiveAsync(reader, 8);

        _hub.Places.ShouldBe([HubPlace.At(5), HubPlace.At(5)]);
        reader.Close();
    }

    /// <summary>Event 9 waits for the hub's answer when the link breaks. It comes out first, and is the last event then.</summary>
    [Fact]
    public async Task Read_AnEventWaitsBehindAJumpWhenTheLinkBreaks_ComesOutBeforeTheItem()
    {
        HubReader reader = Reader();
        _hub.Give(Message(5), Message(9));
        _hub.End(s_broken);
        _hub.Give(Message(12));
        HubSays(oldest: 0, newest: 9);

        await ShouldGiveAsync(reader, 5);
        await ShouldGiveAsync(reader, 9);
        await ShouldReportAsync(reader, Lost(9, 12));
        await ShouldGiveAsync(reader, 12);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(9)]);
        _question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>The link breaks once more, before or after the program has had event 8. The loss was reported, and the next receiver begins at event 8.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheLinkBreaksAgain_ReportsTheLossOnce(bool isBeforeTheEvent)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Message(8));
        await ShouldReportAsync(reader, Lost(5, 8));
        if (isBeforeTheEvent)
        {
            _hub.End(s_broken);
        }
        await ShouldGiveAsync(reader, 8);
        if (!isBeforeTheEvent)
        {
            _hub.End(s_broken);
        }
        _hub.Give(Message(8), Message(9));

        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5), HubPlace.At(8)]);
        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The found event can't be read, and the link breaks behind it. It is the newest one that was seen, so the read goes on behind it, and nothing is said twice.</summary>
    [Fact]
    public async Task Read_TheLinkBreaksAgainBehindAnUnreadableFoundEvent_GoesOnBehindIt()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _hub.Give(Unreadable(8));
        await ShouldReportAsync(reader, Lost(5, 8));
        await ShouldReportAsync(reader, InPlaceOf(8, last: 5));
        _hub.End(s_broken);
        _hub.Give(Unreadable(8), Message(9));

        await ShouldGiveAsync(reader, 9);

        _hub.Places.ShouldBe([HubPlace.Beginning, HubPlace.At(5), HubPlace.At(5)]);
        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>The caller knows of an event from the files. The gap item comes also if the hub has gone past that one: the caller first looks whether the files go on.</summary>
    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Read_AnEventIsKnownFromTheFiles_IsReportedAllTheSame(long known)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        reader.Remembered.InFiles(new KnownEvent(Position(known, 0)));
        _hub.Give(Message(8));

        await ShouldReportAsync(reader, Lost(5, 8));
        reader.NumberBehindLoss.ShouldBe(8);
        await ShouldGiveAsync(reader, 8);

        _question.Asked.ShouldBe(0);
        reader.Close();
    }

    /// <summary>Behind the break, event 5 comes again as it was, and 6 behind it. Nothing is missing, so the strategy's failure comes alone. 6 stays out, and comes after a restart.</summary>
    [Fact]
    public async Task Read_TheStrategyThrowsAtTheNextEventAfterABreak_EndsWithThatAlone()
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.ThrowsIn = "Ended";
        _hub.Give(Message(5), Message(6));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        failure.LastSequenceNumber.ShouldBe(5);
    }

    /// <summary>Behind the break, the hub refuses the place. That can mean another history, and the strategy's failure gives way to it, as does a lack of memory (decision 0200, point 2).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheStrategyThrowsAtTheRefusalOfThePlace_TheProgramHearsOfThePlace(bool hasNoMemory)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.Mistake = MistakeOf(hasNoMemory);
        _strategy.ThrowsIn = "Ended";
        _hub.Refuses = new HubEnding(HubEndingKind.PlaceRefused, HubStep.OpeningLink, Connection: 3);

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.PlaceLost.ShouldNotBeNull().Found.ShouldBeNull();
        (failure.Tries, failure.LastSequenceNumber).ShouldBe((null, 5));
    }

    /// <summary>
    /// Behind the break, the hub gives something in place of the last event that age alone doesn't explain: the same number and time with another offset, or an event in front of the one that was reported last. Nobody
    /// can tell then whether events are missing. But it is no sign of another history, so what the strategy has thrown goes first, or the lack of memory (decision 0200, points 1 and 2).
    /// </summary>
    [Theory]
    [InlineData("another offset", false)]
    [InlineData("another offset", true)]
    [InlineData("the one before", false)]
    [InlineData("the one before", true)]
    public async Task Read_TheStrategyThrowsAtAnotherEventInThePlace_TheProgramHearsOfTheStrategy(
        string what,
        bool hasNoMemory
    )
    {
        bool isOffset = what is "another offset";
        HubReader reader = isOffset ? await BrokenBehindFiveAsync() : await BrokenBehindAnUnreadableSevenAsync();
        _strategy.Mistake = MistakeOf(hasNoMemory);
        _strategy.ThrowsIn = "Ended";
        if (isOffset)
        {
            _hub.Give(Message(5, static own => own[3] = Text("200")));
        }
        else
        {
            _hub.Give(Unreadable(6), Message(9));
        }

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);

        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        (failure.PlaceLost, failure.LastSequenceNumber).ShouldBe((null, 5));
    }

#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
    private static Exception MistakeOf(bool hasNoMemory) =>
        hasNoMemory ? new OutOfMemoryException() : new InvalidOperationException("the program's mistake");
#pragma warning restore CA2201, MA0012

    /// <summary>
    /// Behind the break, the hub begins with event 8, and the strategy throws as it hears that the receiver has worked. 8 stays out, and so does the item for it if it can't be read. That the events in front of it have
    /// gone is known by then, and comes first (decision 0200, point 5).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_TheStrategyThrowsAtALaterEventAfterABreak_SaysWhatIsMissingFirst(bool isUnreadable)
    {
        HubReader reader = await BrokenBehindFiveAsync();
        _strategy.ThrowsIn = "Ended";
        _hub.Give(isUnreadable ? Unreadable(8) : Message(8));

        await ShouldReportAsync(reader, Lost(5, 8));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
        LiveFailure failure = reader.Failure.ShouldNotBeNull();
        failure.Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(_strategy.Mistake);
        failure.LastSequenceNumber.ShouldBe(5);
    }
}
