using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Reading;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// What the shared cases (<see cref="LiveCaseTests"/>) don't show of a live read: how each failure ends it, giving up, and the look for the place by itself. The
/// test says what the receiver gives.
/// </summary>
public sealed class HubReaderTests
{
    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly HubEnding s_broken = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);
    private static readonly CancellationToken s_fired = new(canceled: true);

    private readonly SetClock _clock = new();
    private readonly Script _script = new();

    private HubReader Reader(Start? start = null) =>
        new(
            _script,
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
            s_answerTime,
            _clock
        );

    /// <summary>The message of the event with this number. Every one here has the offset 100, and the same time but for what is added.</summary>
    private static ReadOnlyMemory<byte> Message(long number, TimeSpan later = default) =>
        (byte[])[.. AnnotationsOf(number, later), .. Section(0x75, Binary(1, 2, 3))];

    private static byte[] AnnotationsOf(long number, TimeSpan later) =>
        Section(
            0x72,
            LongMap([
                .. LiveMessages.HubsOwn(number)[..^1],
                LiveMessages.Timestamp((s_time + later).ToUnixTimeMilliseconds()),
            ])
        );

    /// <summary>One that cannot be read, and says which event it is: it has the annotations twice.</summary>
    private static ReadOnlyMemory<byte> Unreadable(long number, TimeSpan later = default) =>
        (byte[])[.. AnnotationsOf(number, later), .. Message(number, later).Span];

    private static EventPosition Position(long number) => new(number, s_time);

    private static Start.Resume After(long number, string offset = "100", TimeSpan later = default) =>
        new(
            new Reference(new EventPosition(number, s_time + later), offset),
            IsDue: false,
            MergeTime: s_time,
            PastUnreadable: false
        );

    private static async Task<PartitionItem> ReadAsync(HubReader reader) =>
        await SoonAsync(reader.ReadAsync(Cancel).AsTask());

    private static async Task<PlaceCheck> CheckAsync(HubReader reader) =>
        await SoonAsync(reader.CheckAsync(Cancel).AsTask());

    private static async Task ShouldGiveAsync(HubReader reader, params long[] numbers)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers);
    }

    private static async Task ShouldGiveAsync(HubReader reader, Gap gap)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(gap);
    }

    /// <summary>The read ends with an error, closes its receiver, and gives nothing more.</summary>
    private async Task ShouldFailAsync(HubReader reader, LiveFailure failure)
    {
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(failure);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        _script.Open.ShouldBe(0);
    }

    [Fact]
    public async Task Read_AReceiverThatDoesNotOpen_EndsWithItsReason()
    {
        HubEnding refused = new(HubEndingKind.RightRefused, HubStep.OpeningLink, HubCondition.UnauthorizedAccess, 3);
        _script.Refuses = refused;

        await ShouldFailAsync(Reader(), LiveFailure.Of(refused));

        _script.Openings.ShouldBe(1);
    }

    [Fact]
    public async Task Read_AReceiverThatEnds_GivesWhatHadComeAndThenTheReason()
    {
        HubReader reader = Reader();
        _script.Give(Message(1), Message(2));
        _script.End(s_broken);

        await ShouldGiveAsync(reader, 1, 2);
        await ShouldFailAsync(reader, LiveFailure.Of(s_broken) with { LastSequenceNumber = 2 });

        _script.Openings.ShouldBe(1);
    }

    /// <summary>In one delivery: an event, one that cannot be read, another event, and one whose number does not rise.</summary>
    [Fact]
    public async Task Read_AMixedDelivery_GivesEachInItsPlace()
    {
        HubReader reader = Reader();
        _script.Give(Message(1), Unreadable(2), Message(3), Message(3), Message(4));

        await ShouldGiveAsync(reader, 1);
        await ShouldGiveAsync(
            reader,
            new Gap(GapReason.EventUnreadable, Position(1), NextFound: null, UnreadableEvent: Position(2))
        );
        await ShouldGiveAsync(reader, 3);
        await ShouldFailAsync(reader, NotRising(3) with { LastSequenceNumber = 3 });
    }

    private static LiveFailure NotRising(long number) =>
        LiveFailure.Of(new LiveError(LiveFault.SequenceNumberNotRising, number, s_time));

    /// <summary>The numbers rise over the events that cannot be read, too.</summary>
    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 4)]
    [InlineData(true, 5)]
    [InlineData(false, 5)]
    public async Task Read_ANumberThatDoesNotRiseBehindAnUnreadableEvent_EndsTheRead(bool isReadable, long number)
    {
        HubReader reader = Reader();
        _script.Give(Unreadable(5));
        _script.Give(isReadable ? Message(number) : Unreadable(number));

        await ShouldGiveAsync(
            reader,
            new Gap(GapReason.EventUnreadable, LastKnown: null, NextFound: null, UnreadableEvent: Position(5))
        );
        await ShouldFailAsync(reader, NotRising(number));
    }

    /// <summary>The event behind which the read goes on does not come out, and its number counts all the same.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_TheEventOfTheStartOnceMore_EndsTheRead(bool isReadable)
    {
        HubReader reader = Reader(After(5));
        _script.Give(Message(5), isReadable ? Message(5) : Unreadable(5));

        await ShouldFailAsync(reader, NotRising(5));
    }

    /// <summary>
    /// The merge time is the greatest time of the events that came out. Neither the event that was only compared nor one that cannot be read counts.
    /// </summary>
    [Fact]
    public async Task Read_LaterTimesThatDoNotComeOut_DoNotCountForTheMergeTime()
    {
        TimeSpan later = TimeSpan.FromMinutes(5);
        HubReader reader = Reader(After(5, later: later) with { MergeTime = null });
        _script.Give(Message(5, later), Unreadable(6, later), Message(7));

        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        await ShouldGiveAsync(reader, 7);

        reader.Events[0].MergeTime.ShouldBe(s_time);
    }

    /// <summary>The hub's first event can't be used, and shows all the same that the one of the start is missing.</summary>
    [Theory]
    [InlineData(8, true, true)]
    [InlineData(8, false, true)]
    [InlineData(5, true, false)]
    public async Task Check_AFaultyFirstEvent_SaysWhatIsMissingBeforeTheError(long number, bool hasTime, bool isLater)
    {
        HubReader reader = Reader(After(5));
        byte[][] annotations =
        [
            Symbol("x-opt-sequence-number"),
            LiveMessages.Number(number),
            .. hasTime
                ? [Symbol("x-opt-enqueued-time"), LiveMessages.Timestamp(LiveMessages.Time)]
                : Array.Empty<byte[]>(),
        ];
        _script.Give((byte[])[.. Section(0x72, LongMap(annotations)), .. Section(0x75, Binary(1))]);
        LiveError error = new(
            hasTime ? LiveFault.OffsetUnusable : LiveFault.EnqueuedTimeUnusable,
            number,
            hasTime ? s_time : null
        );

        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Failed);

        if (isLater)
        {
            await ShouldGiveAsync(
                reader,
                new Gap(GapReason.LivePositionMissing, Position(5), hasTime ? Position(number) : null)
            );
        }
        await ShouldFailAsync(reader, LiveFailure.Of(error));
    }

    [Fact]
    public async Task Check_TheHubHoldsTheEvent_PassesBeforeAnythingIsGivenOut()
    {
        HubReader reader = Reader(After(5));
        _script.Give(Message(5), Message(6));

        PlaceCheck check = await CheckAsync(reader);

        check.ShouldBe(new PlaceCheck(PlaceOutcome.Passed, new Reference(Position(5), "100")));
        (await CheckAsync(reader)).ShouldBe(check);
        reader.Events.ShouldBeEmpty();
        _script.Asked.ShouldBe(HubPlace.At(5));
        await ShouldGiveAsync(reader, 6);
        _script.Openings.ShouldBe(1);
    }

    /// <summary>A checkpoint can hold a finer time than the hub's whole milliseconds.</summary>
    [Fact]
    public async Task Check_TheTimeDiffersByLessThanAMillisecond_Passes()
    {
        HubReader reader = Reader(After(5, later: TimeSpan.FromTicks(9_999)));
        _script.Give(Message(5));

        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Passed);
    }

    [Fact]
    public async Task Check_AHubThatRefusesThePlace_HasNotPassed()
    {
        HubEnding refused = new(HubEndingKind.PlaceRefused, HubStep.OpeningLink, HubCondition.ArgumentError, 3);
        _script.Refuses = refused;
        HubReader reader = Reader(After(5));

        (await CheckAsync(reader)).ShouldBe(new PlaceCheck(PlaceOutcome.Failed, Failure: LiveFailure.Of(refused)));

        await ShouldFailAsync(reader, LiveFailure.Of(refused));
    }

    [Fact]
    public async Task Check_AReceiverThatEndsBeforeTheFirstEvent_HasNotPassed()
    {
        HubReader reader = Reader(After(5));
        _script.End(s_broken);

        (await CheckAsync(reader)).ShouldBe(new PlaceCheck(PlaceOutcome.Failed, Failure: LiveFailure.Of(s_broken)));

        await ShouldFailAsync(reader, LiveFailure.Of(s_broken));
    }

    [Fact]
    public async Task Check_TheHubBeginsLater_SaysWithWhichEvent()
    {
        HubReader reader = Reader(After(5));
        _script.Give(Message(8));
        Gap gap = new(GapReason.LivePositionMissing, Position(5), Position(8));

        PlaceCheck check = await CheckAsync(reader);

        check.ShouldBe(new PlaceCheck(PlaceOutcome.SomethingLater, new Reference(Position(8), "100"), gap));
        await ShouldGiveAsync(reader, gap);
        await ShouldGiveAsync(reader, 8);
    }

    [Fact]
    public async Task Check_AnotherEventUnderTheNumber_SaysWhichAndEndsTheRead()
    {
        Start.Resume start = After(5, later: TimeSpan.FromSeconds(1));
        HubReader reader = Reader(start);
        _script.Give(Message(5), Message(6));
        Reference found = new(Position(5), "100");
        LiveFailure failure = LiveFailure.Of(new Mismatch(start.Event, found));
        Gap gap = new(GapReason.PositionMismatch, start.Event.Position, NextFound: null);

        (await CheckAsync(reader)).ShouldBe(new PlaceCheck(PlaceOutcome.AnotherEvent, found, gap, failure));

        await ShouldGiveAsync(reader, gap);
        await ShouldFailAsync(reader, failure);
    }

    /// <summary>The hub was asked for the number 5 or a greater one.</summary>
    [Fact]
    public async Task Check_TheHubBeginsEarlier_HasNotPassed()
    {
        HubReader reader = Reader(After(5));
        _script.Give(Message(4), Message(5), Message(6));

        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Failed);

        await ShouldFailAsync(reader, NotRising(4));
    }

    /// <summary>Only the offset differs, so it is probably the same event. The next one stands in the item if it is in hand.</summary>
    [Theory]
    [InlineData(false, 2, 6L)]
    [InlineData(false, 1, null)]
    [InlineData(true, 1, 5L)]
    public async Task Check_OnlyTheOffsetDiffers_GoesOnWithAGapItem(bool isDue, int inHand, long? next)
    {
        HubReader reader = Reader(After(5, offset: "another") with { IsDue = isDue });
        ReadOnlyMemory<byte>[] messages = [Message(5), Message(6)];
        _script.Give(messages.AsSpan(0, inHand));
        Gap gap = new(
            GapReason.PositionUnproven,
            isDue ? null : Position(5),
            next is { } number ? Position(number) : null
        );

        PlaceCheck check = await CheckAsync(reader);

        check.ShouldBe(new PlaceCheck(PlaceOutcome.ProbablyPassed, new Reference(Position(5), "100"), gap));
        await ShouldGiveAsync(reader, gap);
        _script.Give(messages.AsSpan(inHand));
        await ShouldGiveAsync(reader, isDue ? 5 : 6);
    }

    /// <summary>What follows the event does not come behind it. So the item does not name it, and the read ends.</summary>
    [Fact]
    public async Task Check_OnlyTheOffsetDiffersAndTheNextNumberFalls_NamesNoNextEvent()
    {
        HubReader reader = Reader(After(5, offset: "another"));
        _script.Give(Message(5), Unreadable(4));

        await ShouldGiveAsync(reader, new Gap(GapReason.PositionUnproven, Position(5), NextFound: null));
        await ShouldFailAsync(reader, NotRising(4));
    }

    /// <summary>A hub that holds nothing from the offset on says nothing. The search ends after its time, the opening and earlier calls included.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check_AnOffsetAndAHubThatSaysNothing_IsNotFoundAfterTheAnswerTime(bool isBehind)
    {
        HubReader reader = Reader(isBehind ? new Start.AfterOffset("100") : new Start.AtOffset("100"));
        (await SoonAsync(reader.CheckAsync(s_fired).AsTask())).Outcome.ShouldBe(PlaceOutcome.NoAnswer);
        _clock.Advance(s_answerTime - TimeSpan.FromTicks(1));
        Task<PlaceCheck> waiting = CheckAsync(reader);
        waiting.IsCompleted.ShouldBeFalse();

        _clock.Advance(TimeSpan.FromTicks(1));

        LiveFailure notFound = LiveFailure.OffsetNotFound(otherNumber: null);
        (await waiting).ShouldBe(new PlaceCheck(PlaceOutcome.Failed, Failure: notFound));
        await ShouldFailAsync(reader, notFound);
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>An event that is there by the end of the time counts.</summary>
    [Fact]
    public async Task Check_AnOffsetWhoseEventHasComeJustInTime_IsFound()
    {
        HubReader reader = Reader(new Start.AtOffset("100"));
        (await SoonAsync(reader.CheckAsync(s_fired).AsTask())).Outcome.ShouldBe(PlaceOutcome.NoAnswer);
        _script.Give(Message(5));
        _clock.Advance(s_answerTime);

        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Passed);

        await ShouldGiveAsync(reader, 5);
    }

    /// <summary>The hub's refusal stands, also if the caller has given up at the same moment.</summary>
    [Fact]
    public async Task Check_AHubThatRefusesAsTheCallerGivesUp_HasRefused()
    {
        _script.Refuses = new HubEnding(
            HubEndingKind.RightRefused,
            HubStep.OpeningLink,
            HubCondition.UnauthorizedAccess,
            3
        );
        HubReader reader = Reader(After(5));

        (await SoonAsync(reader.CheckAsync(s_fired).AsTask())).Outcome.ShouldBe(PlaceOutcome.Failed);

        await ShouldFailAsync(reader, LiveFailure.Of(_script.Refuses.GetValueOrDefault()));
        _script.Openings.ShouldBe(1);
    }

    /// <summary>Silence decides nothing. The next call waits on with the same receiver.</summary>
    [Fact]
    public async Task Check_ACallerThatWaitsNoLonger_HasNoAnswerAndCanAskAgain()
    {
        HubReader reader = Reader(After(5));

        (await SoonAsync(reader.CheckAsync(s_fired).AsTask())).ShouldBe(default);
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> waiting = reader.CheckAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        (await SoonAsync(waiting)).Outcome.ShouldBe(PlaceOutcome.NoAnswer);

        _script.Give(Message(5));
        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Passed);
        _script.Openings.ShouldBe(1);
    }

    /// <summary>Giving a wait up loses nothing, before the place is found and after it.</summary>
    [Fact]
    public async Task Read_AProgramThatGivesUp_GoesOnWithTheNextCall()
    {
        HubReader reader = Reader(After(5));
        await Should.ThrowAsync<OperationCanceledException>(() => reader.ReadAsync(s_fired).AsTask());
        _script.Give(Message(5), Message(6));
        await ShouldGiveAsync(reader, 6);

        await Should.ThrowAsync<OperationCanceledException>(() => reader.ReadAsync(s_fired).AsTask());
        _script.Give(Message(7));

        await ShouldGiveAsync(reader, 7);
        _script.Openings.ShouldBe(1);
    }

    [Fact]
    public async Task Check_ACallerThatWaitsNoLongerForTheOpening_OpensAgainWithTheNextCall()
    {
        _script.IsSilent = true;
        HubReader reader = Reader(After(5));
        using CancellationTokenSource stop = new();
        Task<PlaceCheck> waiting = reader.CheckAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        (await SoonAsync(waiting)).ShouldBe(default);

        _script.IsSilent = false;
        _script.Give(Message(5));

        (await CheckAsync(reader)).Outcome.ShouldBe(PlaceOutcome.Passed);
        _script.Openings.ShouldBe(2);
    }

    /// <summary>A hub can leave an opening without an answer. Nobody else ends it.</summary>
    [Fact]
    public async Task Read_AnOpeningWithoutAnAnswer_EndsAfterItsLimit()
    {
        _script.IsSilent = true;
        HubReader reader = Reader();
        Task<PartitionItem> reading = ReadAsync(reader);
        _clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1)); // Decision 0110, point 4.
        _script.Stop.IsCancellationRequested.ShouldBeFalse();

        _clock.Advance(TimeSpan.FromTicks(1));

        (await reading).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBe(LiveFailure.Of(Script.GivenUp));
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>The next delivery is asked for only when the program asks for more.</summary>
    [Fact]
    public async Task Read_ASlowProgram_HoldsTheReceiverBack()
    {
        HubReader reader = Reader();
        _script.Give(Message(1), Unreadable(2), Message(3));
        _script.Give(Message(4));

        await ShouldGiveAsync(reader, 1);
        _script.Calls.ShouldBe(1);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.Gap);
        await ShouldGiveAsync(reader, 3);
        _script.Calls.ShouldBe(1);
        await ShouldGiveAsync(reader, 4);
        _script.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task Close_WithEventsThatNobodyTook_EndsTheRead()
    {
        HubReader reader = Reader(After(5));
        _script.Give(Message(5), Message(6));
        await CheckAsync(reader);

        reader.Close();
        reader.Close();

        _script.Open.ShouldBe(0);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
    }

    /// <summary>It comes out as it is, and leaves no receiver open.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_NoMemory_ComesOutAndEndsTheRead(bool atTheOpening)
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        OutOfMemoryException lack = new("made up");
#pragma warning restore CA2201, MA0012
        (atTheOpening ? _script.OpeningFails : _script.CallFails).Push(lack);
        HubReader reader = Reader();

        (await Should.ThrowAsync<OutOfMemoryException>(() => ReadAsync(reader))).ShouldBeSameAs(lack);

        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        _script.Open.ShouldBe(0);
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>The delivery can be lost with the exception, so a second look must not take the next one for the hub's first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check_NoMemory_ClosesTheReaderAndLooksNoMore(bool atTheOpening)
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        OutOfMemoryException lack = new("made up");
#pragma warning restore CA2201, MA0012
        (atTheOpening ? _script.OpeningFails : _script.CallFails).Push(lack);
        HubReader reader = Reader(After(5));
        _script.Give(Message(8));

        (await Should.ThrowAsync<OutOfMemoryException>(() => CheckAsync(reader))).ShouldBeSameAs(lack);

        _script.Open.ShouldBe(0);
        (await CheckAsync(reader)).ShouldBe(default);
        (await ReadAsync(reader)).ShouldBe(PartitionItem.End);
        _script.Openings.ShouldBe(1);
    }

    /// <summary>If the reader closed here, the program would take the next call's end for the partition's.</summary>
    [Fact]
    public async Task Check_ACancellationThatComesOut_LeavesTheReaderOpen()
    {
        _script.CallFails.Push(new OperationCanceledException());
        HubReader reader = Reader(After(5));
        _script.Give(Message(5), Message(6));

        await Should.ThrowAsync<OperationCanceledException>(() => reader.ReadAsync(Cancel).AsTask());

        await ShouldGiveAsync(reader, 6);
    }

    /// <summary>Nobody waits for the opening any more, so it is told to end.</summary>
    [Fact]
    public async Task Check_NoMemoryAtTheOpening_GivesTheOpeningUp()
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        _script.OpeningFails.Push(new OutOfMemoryException("made up"));
#pragma warning restore CA2201, MA0012

        await Should.ThrowAsync<OutOfMemoryException>(() => CheckAsync(Reader()));

        _script.Stop.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public async Task Check_AClosedReader_OpensNothing()
    {
        HubReader reader = Reader(After(5));
        reader.Close();

        (await CheckAsync(reader)).ShouldBe(default);

        _script.Openings.ShouldBe(0);
    }

    /// <summary>The events have their own copies, so the hub's bytes go before the program works on them.</summary>
    [Fact]
    public async Task Read_TheLastMessageOfADelivery_LetsGoOfTheDelivery()
    {
        HubReader reader = Reader();
        WeakReference delivery = _script.GiveAndForget(Message(1), Message(2));

        await ShouldGiveAsync(reader, 1, 2);

        GC.Collect();
        delivery.IsAlive.ShouldBeFalse();
        reader.Events.Count.ShouldBe(2);
    }

    [Fact]
    public void Reader_AStartThatNeedsAQuestionToTheHub_IsRefusedAtOnce()
    {
        Start[] starts = [new Start.Newest(), new Start.AtNumber(5), new Start.AtTime(s_time)];
        foreach (Start start in starts)
        {
            Should.Throw<NotSupportedException>(() => Reader(start));
        }
        _script.Openings.ShouldBe(0);
    }

    /// <summary>A connector with one receiver, which gives what the test has put there.</summary>
    private sealed class Script : IHubConnector, IHubReceiver
    {
        public static readonly HubEnding GivenUp = new(HubEndingKind.GivenUp, HubStep.Tcp);

        private readonly Queue<HubDelivery> _deliveries = new();
        private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Openings end with this. Null if they don't.</summary>
        public HubEnding? Refuses { get; set; }

        /// <summary>Openings get no answer.</summary>
        public bool IsSilent { get; set; }

        public Stack<Exception> OpeningFails { get; } = new();

        public Stack<Exception> CallFails { get; } = new();

        /// <summary>The token of the last opening.</summary>
        public CancellationToken Stop { get; private set; }

        public int Openings { get; private set; }

        public int Calls { get; private set; }

        /// <summary>How many receivers are open.</summary>
        public int Open { get; private set; }

        public HubPlace Asked { get; private set; }

        public long Connection => 3;

        public void Give(params ReadOnlySpan<ReadOnlyMemory<byte>> messages)
        {
            if (messages.Length > 0)
            {
                Add(new HubDelivery(messages.ToArray()));
            }
        }

        /// <summary>Gives one delivery, and keeps only a weak hold on it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public WeakReference GiveAndForget(params ReadOnlySpan<ReadOnlyMemory<byte>> messages)
        {
            ReadOnlyMemory<byte>[] own = messages.ToArray();
            Add(new HubDelivery(own));
            return new WeakReference(own);
        }

        public void End(HubEnding ending) => Add(new HubDelivery(ending));

        private void Add(HubDelivery delivery)
        {
            TaskCompletionSource change;
            lock (_deliveries)
            {
                _deliveries.Enqueue(delivery);
                (change, _change) = (_change, new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            change.SetResult();
        }

        public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            Openings++;
            Asked = request.Place;
            Stop = stop;
            if (OpeningFails.TryPop(out Exception? failure))
            {
                throw failure;
            }
            if (IsSilent)
            {
                TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await never.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return new HubOpening(GivenUp);
            }
            if (Refuses is { } ending)
            {
                return new HubOpening(ending);
            }
            Open++;
            return new HubOpening(this);
        }

        public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            Calls++;
            if (CallFails.TryPop(out Exception? failure))
            {
                throw failure;
            }
            while (true)
            {
                Task change;
                lock (_deliveries)
                {
                    if (_deliveries.TryDequeue(out HubDelivery delivery))
                    {
                        return delivery;
                    }
                    change = _change.Task;
                }
                await change.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (stop.IsCancellationRequested)
                {
                    return default;
                }
            }
        }

        public void Close() => Open = 0;
    }
}
