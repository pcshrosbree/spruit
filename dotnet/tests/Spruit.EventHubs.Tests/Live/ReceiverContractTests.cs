using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// What a reader may rely on of one receiver, whatever connects it to the hub. A class for each connector runs this list. The hub behind it can be the stand-in
/// or something nearer to a real one, as long as it does what these few methods say.
/// </summary>
/// <remarks>What needs several receivers beside each other is in <see cref="HubContractTests"/>.</remarks>
public abstract class ReceiverContractTests
{
    /// <summary>Of real time. A test that would wait for ever fails instead.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>Its token fires when the test ends.</summary>
    private static CancellationToken End => TestContext.Current.CancellationToken;

    private static readonly CancellationToken s_fired = new(canceled: true);

    private protected HubStandIn Hub { get; } = new();

    private protected abstract IHubConnector Connector { get; }

    private protected static ReceiverRequest Request(
        HubPlace? place = null,
        string partition = "0",
        long? epoch = null,
        int most = 100,
        long bytes = long.MaxValue,
        long? avoid = null
    ) =>
        new(
            "example.servicebus.windows.net",
            "hub",
            "$Default",
            partition,
            place ?? HubPlace.Beginning,
            new WaitingLimits(most, bytes),
            epoch,
            avoid
        );

    /// <summary>The message of the event with this number: three bytes, so that a part of it does not pass for the whole.</summary>
    private protected static byte[] Message(int n) => [(byte)n, 0xA5, (byte)(255 - n)];

    /// <summary>Events with these numbers. The offset of each is ten times its number.</summary>
    private protected static HeldEvent[] Events(int first, int last) =>
        [
            .. Enumerable
                .Range(first, last - first + 1)
                .Select(n => new HeldEvent(n, (n * 10).ToString(CultureInfo.InvariantCulture), Message(n))),
        ];

    /// <summary>What the task gives, or a failure of the test if it takes too long.</summary>
    private protected static Task<T> SoonAsync<T>(Task<T> task) => task.WaitAsync(s_longEnough, End);

    /// <summary>The same for a task that gives nothing.</summary>
    private protected static Task SoonAsync(Task task) => task.WaitAsync(s_longEnough, End);

    private protected async Task<IHubReceiver> OpenAsync(ReceiverRequest request)
    {
        HubOpening opening = await SoonAsync(Connector.OpenAsync(request, End));
        opening.IsOpen.ShouldBeTrue($"{opening.Ending}");
        return opening.Receiver.ShouldNotBeNull();
    }

    private protected static async Task<HubDelivery> TakeAsync(IHubReceiver receiver) =>
        await SoonAsync(receiver.ReceiveAsync(End).AsTask());

    /// <summary>Takes until so many have come, and gives their numbers.</summary>
    private protected static async Task<int[]> TakeAsync(IHubReceiver receiver, int count)
    {
        List<int> numbers = [];
        while (numbers.Count < count)
        {
            HubDelivery there = await TakeAsync(receiver);
            there
                .Messages.ShouldNotBeNull($"Only {numbers.Count} have come, and then: {there.Ending}")
                .ShouldNotBeEmpty();
            numbers.AddRange(there.Messages.Select(NumberOf));
        }
        return [.. numbers];
    }

    /// <summary>The number of the event that this is the whole message of.</summary>
    private protected static int NumberOf(ReadOnlyMemory<byte> message)
    {
        message.ToArray().ShouldBe(Message(message.Span[0]));
        return message.Span[0];
    }

    /// <summary>Nothing is there, such as a message that has come already.</summary>
    private protected static async Task ShouldHaveNothingAsync(IHubReceiver receiver) =>
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();

    /// <summary>The numbers of all the messages that are there already. It waits for none.</summary>
    private protected static async Task<int[]> TakeWhatIsThereAsync(IHubReceiver receiver)
    {
        List<int> numbers = [];
        while ((await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).Messages is { } messages)
        {
            numbers.AddRange(messages.Select(NumberOf));
        }
        return [.. numbers];
    }

    /// <summary>Closes it, and fails the test if that takes long.</summary>
    private protected static async Task CloseAsync(IHubReceiver receiver) =>
        await Task.Run(receiver.Close, End).WaitAsync(s_longEnough, End);

    private protected static async Task ShouldEndAsync(IHubReceiver receiver, HubEnding ending)
    {
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
        // And so it stays.
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
    }

    /// <summary>Events come to the partition. The step is over when a receiver that may have them has them, but for a silence.</summary>
    private protected virtual Task ArriveAsync(params HeldEvent[] events)
    {
        Hub.Partition().Arrive(events);
        return Task.CompletedTask;
    }

    /// <summary>The hub ends the receiver, and the receiver has heard of it, but for a silence.</summary>
    private protected virtual Task EndAsync(HubEndingKind kind, HubCondition condition = HubCondition.None)
    {
        Hub.Partition().EndReceivers(kind, condition);
        return Task.CompletedTask;
    }

    /// <summary>Nothing comes over the connection any more, and nothing says so.</summary>
    private protected virtual Task FallSilentAsync()
    {
        Hub.Current.FallSilent();
        return Task.CompletedTask;
    }

    /// <summary>It works again.</summary>
    private protected virtual Task ResumeAsync()
    {
        Hub.Current.Resume();
        return Task.CompletedTask;
    }

    /// <summary>The connection breaks. The receiver hears of it now, or a moment later.</summary>
    private protected virtual Task BreakAsync()
    {
        Hub.Current.Break();
        return Task.CompletedTask;
    }

    /// <summary>How many messages the hub has sent, taken or not.</summary>
    private protected virtual int Sent => Hub.Sent;

    /// <summary>What is on its way has come: to the hub what the receiver has asked for, and to the receiver what the hub has sent because of it.</summary>
    private protected virtual Task SettleAsync() => Task.CompletedTask;

    /// <summary>Asks for messages while there are none, and waits for nothing. Over when the hub has heard it.</summary>
    private protected async Task AskAsync(IHubReceiver receiver)
    {
        await ShouldHaveNothingAsync(receiver);
        await SettleAsync();
    }

    /// <summary>The hub has let nobody in, and never had to.</summary>
    private protected virtual void ShouldHaveOpenedNothing() => Hub.OpenReceivers.ShouldBe(0);

    /// <summary>The hub has no receiver open, or soon has none.</summary>
    private protected virtual Task ShouldHaveNoReceiverAsync()
    {
        Hub.OpenReceivers.ShouldBe(0);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Receive_WhatIsHeldAndWhatArrives_ComesOnceAndInOrder()
    {
        await ArriveAsync(Events(1, 3));
        IHubReceiver receiver = await OpenAsync(Request());
        (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
        Task<int[]> next = TakeAsync(receiver, 2);
        await ArriveAsync(Events(4, 5));
        (await next).ShouldBe([4, 5]);
        await ShouldHaveNothingAsync(receiver);
        await CloseAsync(receiver);
    }

    /// <summary>The memory of a message is the caller's, and nobody writes to it again.</summary>
    [Fact]
    public async Task Receive_AMessageThatWasTaken_StaysAsItIs()
    {
        await ArriveAsync(Events(1, 1));
        IHubReceiver receiver = await OpenAsync(Request());
        ReadOnlyMemory<byte> first = (await TakeAsync(receiver)).Messages.ShouldNotBeNull()[0];
        await ArriveAsync(Events(2, 9));
        (await TakeAsync(receiver, 8)).ShouldBe(Enumerable.Range(2, 8));
        NumberOf(first).ShouldBe(1);
        await CloseAsync(receiver);
        NumberOf(first).ShouldBe(1);
    }

    /// <summary>A wait that is given up loses nothing.</summary>
    [Fact]
    public async Task Receive_AfterAWaitWasGivenUp_GivesWhatCameMeanwhile()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        using CancellationTokenSource stop = new();
        Task<HubDelivery> given = receiver.ReceiveAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        (await SoonAsync(given)).IsGivenUp.ShouldBeTrue();
        await ArriveAsync(Events(1, 2));
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        await CloseAsync(receiver);
    }

    /// <summary>
    /// An event arrives and the caller gives up, at the same moment on two threads. Whichever comes first, the event comes once: with this
    /// call or with the next one.
    /// </summary>
    [Fact]
    public async Task Receive_AnEventThatArrivesAsTheCallerGivesUp_ComesOnce()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        for (int n = 1; n <= 200; n++)
        {
            using CancellationTokenSource stop = new();
            using Barrier together = new(2);
            Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
            int number = n;
            // The thread begins it. Over a real connection, the rest goes on without it.
            Task<Task> arrival = OwnThread.RunAsync(async () =>
            {
                together.SignalAndWait(OwnThread.Limit, End).ShouldBeTrue("the test has not come");
                await ArriveAsync(Events(number, number));
            });
            together
                .SignalAndWait(OwnThread.Limit, End)
                .ShouldBeTrue("the thread on which the event arrives has not come");
            await SoonAsync(stop.CancelAsync());
            await SoonAsync(await SoonAsync(arrival));
            HubDelivery first = await SoonAsync(wait);
            first.Ending.ShouldBeNull();
            int[] numbers = first.Messages is { } messages
                ? [.. messages.Select(NumberOf)]
                : await TakeAsync(receiver, 1);
            numbers.ShouldBe([n]);
            await ShouldHaveNothingAsync(receiver);
        }
        await CloseAsync(receiver);
    }

    /// <summary>An ending that comes while nobody waits is not lost either.</summary>
    [Fact]
    public async Task Receive_AfterAWaitWasGivenUp_GivesTheEndingThatCameMeanwhile()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        HubEnding ending = new(HubEndingKind.Other, HubStep.Receiving, HubCondition.DetachForced, receiver.Connection);
        using CancellationTokenSource stop = new();
        Task<HubDelivery> given = receiver.ReceiveAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        (await SoonAsync(given)).IsGivenUp.ShouldBeTrue();
        await EndAsync(HubEndingKind.Other, HubCondition.DetachForced);
        // It is there, so a call that waits for nothing gets it too.
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).Ending.ShouldBe(ending);
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Receive_WithATokenThatHasFired_GivesWhatHasArrived()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        // Only what somebody has asked for can arrive.
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 1));
        HubDelivery there = await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask());
        there.Messages.ShouldNotBeNull().Select(NumberOf).ShouldBe([1]);
        await ShouldHaveNothingAsync(receiver);
        await CloseAsync(receiver);
    }

    [Fact]
    public async Task Receive_WhenItHasEnded_GivesWhatHadArrivedFirst()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        HubEnding ending = new(HubEndingKind.ClosedWithoutError, HubStep.Receiving, Connection: receiver.Connection);
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 3));
        await EndAsync(HubEndingKind.ClosedWithoutError);
        // Also for a caller that waits for nothing.
        (await TakeWhatIsThereAsync(receiver)).ShouldBe([1, 2, 3]);
        await ShouldEndAsync(receiver, ending);
        // Nothing opens again by itself.
        Hub.Openings.Count.ShouldBe(1);
    }

    /// <summary>What happens to the connection later changes nothing for a receiver that has ended.</summary>
    [Fact]
    public async Task Receive_AfterTheEnding_GivesTheSameOneWhateverHappens()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        HubEnding ending = new(
            HubEndingKind.AnotherReader,
            HubStep.Receiving,
            HubCondition.LinkStolen,
            receiver.Connection
        );
        await EndAsync(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        await ShouldEndAsync(receiver, ending);
        await FallSilentAsync();
        await ShouldEndAsync(receiver, ending);
        await BreakAsync();
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Receive_AnEndingWhileSomebodyWaits_ReachesThem()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        HubEnding ending = new(HubEndingKind.Busy, HubStep.Receiving, HubCondition.ServerBusy, receiver.Connection);
        Task<HubDelivery> wait = TakeAsync(receiver);
        await EndAsync(HubEndingKind.Busy, HubCondition.ServerBusy);
        (await wait).Ending.ShouldBe(ending);
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Close_WhileSomebodyWaits_GivesTheirWaitUp()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        await CloseAsync(receiver);
        (await wait).IsGivenUp.ShouldBeTrue();
        await ShouldHaveNoReceiverAsync();
        await ArriveAsync(Events(1, 1));
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>What had arrived and was not taken is dropped, and so is an ending.</summary>
    [Fact]
    public async Task Close_WithMessagesThatNobodyTook_DropsThem()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 3));
        await CloseAsync(receiver);
        await ShouldHaveNoReceiverAsync();
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
        await CloseAsync(receiver);
    }

    [Fact]
    public async Task Close_AfterItHasEnded_DropsTheEnding()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await EndAsync(HubEndingKind.Busy, HubCondition.ServerBusy);
        await CloseAsync(receiver);
        await ShouldHaveNoReceiverAsync();
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>Room for messages is made as somebody asks for them, and nowhere else. So an open receiver alone brings none.</summary>
    [Fact]
    public async Task Open_NobodyHasAsked_BringsNoMessage()
    {
        await ArriveAsync(Events(1, 3));
        IHubReceiver receiver = await OpenAsync(Request());
        await ArriveAsync(Events(4, 4));
        Sent.ShouldBe(0);
        (await TakeAsync(receiver, 4)).ShouldBe([1, 2, 3, 4]);
        await CloseAsync(receiver);
    }

    /// <summary>
    /// A caller that does not take holds the hub back, by the number of messages and by their size. Of messages with three bytes, the second one goes over a limit
    /// of four. A receiver may count a message as larger than it is, and then fewer wait, but never none.
    /// </summary>
    [Theory]
    [InlineData(4, long.MaxValue, 4)]
    [InlineData(100, 4, 2)]
    [InlineData(100, 1, 1)]
    public async Task Receive_ACallerThatDoesNotTake_HoldsTheHubBack(int most, long bytes, int waiting)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 50));
        // Nobody has taken anything, so the hub has sent no more than may wait, wherever that is.
        Sent.ShouldBeInRange(1, waiting);
        List<int> taken = [];
        while (taken.Count < 50)
        {
            taken.AddRange(await TakeAsync(receiver, 1));
            await SettleAsync();
            (Sent - taken.Count).ShouldBeLessThanOrEqualTo(waiting);
        }
        taken.ShouldBe(Enumerable.Range(1, 50));
        await CloseAsync(receiver);
    }

    [Theory]
    [InlineData(nameof(HubPlaceKind.Beginning), 0, 3)]
    [InlineData(nameof(HubPlaceKind.AtNumber), 5, 5)]
    [InlineData(nameof(HubPlaceKind.AtNumber), 1, 3)]
    [InlineData(nameof(HubPlaceKind.AtNumber), 8, 8)]
    [InlineData(nameof(HubPlaceKind.AfterNumber), 5, 6)]
    [InlineData(nameof(HubPlaceKind.AfterNumber), 1, 3)]
    [InlineData(nameof(HubPlaceKind.AfterNumber), 8, 9)]
    [InlineData(nameof(HubPlaceKind.AtOffset), 5, 5)]
    [InlineData(nameof(HubPlaceKind.AtOffset), 1, 3)]
    [InlineData(nameof(HubPlaceKind.AfterOffset), 5, 6)]
    public async Task Open_APlace_BeginsWithTheFirstEventThatIsHeldFromThereOn(string kind, int n, int first)
    {
        await ArriveAsync(Events(1, 8));
        Hub.Partition().AgeOut(2);
        IHubReceiver receiver = await OpenAsync(Request(Place(kind, n)));
        await ArriveAsync(Events(9, 9));
        (await TakeAsync(receiver, 1))[0].ShouldBe(first);
        await CloseAsync(receiver);
    }

    private static HubPlace Place(string kind, int n)
    {
        string offset = (n * 10).ToString(CultureInfo.InvariantCulture);
        return Enum.Parse<HubPlaceKind>(kind) switch
        {
            HubPlaceKind.Beginning => HubPlace.Beginning,
            HubPlaceKind.AtNumber => HubPlace.At(n),
            HubPlaceKind.AfterNumber => HubPlace.After(n),
            HubPlaceKind.AtOffset => HubPlace.At(offset),
            _ => HubPlace.After(offset),
        };
    }

    [Fact]
    public async Task Open_BeforeTheFirstEventOfAll_WaitsForIt()
    {
        IHubReceiver receiver = await OpenAsync(Request(HubPlace.After(-1)));
        await ArriveAsync(Events(0, 0));
        (await TakeAsync(receiver, 1)).ShouldBe([0]);
        await CloseAsync(receiver);
    }

    [Theory]
    [InlineData(nameof(HubPlaceKind.AtNumber))]
    [InlineData(nameof(HubPlaceKind.AfterNumber))]
    public async Task Open_ANumberThatTheHubHasNotGiven_IsRefused(string kind)
    {
        await ArriveAsync(Events(1, 8));
        HubOpening opening = await SoonAsync(Connector.OpenAsync(Request(Place(kind, 9)), End));
        opening.IsOpen.ShouldBeFalse();
        HubEnding ending = opening.Ending.ShouldNotBeNull();
        ending.Connection.ShouldNotBeNull();
        ending.ShouldBe(
            new HubEnding(
                HubEndingKind.PlaceRefused,
                HubStep.OpeningLink,
                HubCondition.ArgumentError,
                ending.Connection
            )
        );
        await ShouldHaveNoReceiverAsync();
    }

    [Fact]
    public async Task Open_WithATokenThatHasFired_OpensNothing()
    {
        HubOpening opening = await SoonAsync(Connector.OpenAsync(Request(), s_fired));
        opening.IsOpen.ShouldBeFalse();
        opening.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
        ShouldHaveOpenedNothing();
    }

    [Fact]
    public async Task Receive_InASilence_GivesEverythingInOrderAfterwards()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 2));
        await FallSilentAsync();
        await ArriveAsync(Events(3, 5));
        // What had come before is there. Nothing else gets through.
        (await TakeWhatIsThereAsync(receiver)).ShouldBe([1, 2]);
        await ShouldHaveNothingAsync(receiver);
        await ResumeAsync();
        (await TakeAsync(receiver, 3)).ShouldBe([3, 4, 5]);
        await ShouldHaveNothingAsync(receiver);
        await CloseAsync(receiver);
    }

    /// <summary>What came during the silence is behind a hole, so the ending comes and not that.</summary>
    [Fact]
    public async Task Receive_WhenASilentConnectionBreaks_GivesTheEndingAndNothingBehindTheHole()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        HubEnding ending = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: receiver.Connection);
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 2));
        await FallSilentAsync();
        await ArriveAsync(Events(3, 4));
        await BreakAsync();
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        await ShouldEndAsync(receiver, ending);
    }

    /// <summary>What had come before the silence is there: the message, and the ending behind it.</summary>
    [Fact]
    public async Task Receive_OfWhatCameBeforeASilence_GivesTheMessageAndTheEnding()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await AskAsync(receiver);
        await ArriveAsync(Events(1, 1));
        await EndAsync(HubEndingKind.Busy, HubCondition.ServerBusy);
        await FallSilentAsync();
        (await TakeAsync(receiver, 1)).ShouldBe([1]);
        await ShouldEndAsync(
            receiver,
            new HubEnding(HubEndingKind.Busy, HubStep.Receiving, HubCondition.ServerBusy, receiver.Connection)
        );
    }

    [Fact]
    public async Task Close_InASilence_IsOverAtOnce()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        await FallSilentAsync();
        await CloseAsync(receiver);
        (await wait).IsGivenUp.ShouldBeTrue();
        await ShouldHaveNoReceiverAsync();
    }
}
