using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// What a reader may rely on, whatever connects it to the hub. A class for each connector runs this list. The hub behind it can be the
/// stand-in or something nearer to a real one, as long as it does what these few methods say.
/// </summary>
public abstract class HubContractTests
{
    /// <summary>Of real time. A test that would wait for ever fails instead.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromSeconds(20);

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

    /// <summary>Closes it, and fails the test if that takes long.</summary>
    private protected static async Task CloseAsync(IHubReceiver receiver) =>
        await Task.Run(receiver.Close, End).WaitAsync(s_longEnough, End);

    private protected static async Task ShouldEndAsync(IHubReceiver receiver, HubEnding ending)
    {
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
        // And so it stays.
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
    }

    [Fact]
    public async Task Receive_WhatIsHeldAndWhatArrives_ComesOnceAndInOrder()
    {
        Hub.Partition().Arrive(Events(1, 3));
        IHubReceiver receiver = await OpenAsync(Request());
        (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
        Task<int[]> next = TakeAsync(receiver, 2);
        Hub.Partition().Arrive(Events(4, 5));
        (await next).ShouldBe([4, 5]);
        await ShouldHaveNothingAsync(receiver);
        receiver.Close();
    }

    /// <summary>The memory of a message is the caller's, and nobody writes to it again.</summary>
    [Fact]
    public async Task Receive_AMessageThatWasTaken_StaysAsItIs()
    {
        Hub.Partition().Arrive(Events(1, 1));
        IHubReceiver receiver = await OpenAsync(Request());
        ReadOnlyMemory<byte> first = (await TakeAsync(receiver)).Messages.ShouldNotBeNull()[0];
        Hub.Partition().Arrive(Events(2, 9));
        (await TakeAsync(receiver, 8)).ShouldBe(Enumerable.Range(2, 8));
        NumberOf(first).ShouldBe(1);
        receiver.Close();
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
        Hub.Partition().Arrive(Events(1, 2));
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        receiver.Close();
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
            Task arrival = OwnThread.RunAsync(() =>
            {
                together.SignalAndWait(OwnThread.Limit, End).ShouldBeTrue("the test has not come");
                Hub.Partition().Arrive(Events(n, n));
            });
            together
                .SignalAndWait(OwnThread.Limit, End)
                .ShouldBeTrue("the thread on which the event arrives has not come");
            await SoonAsync(stop.CancelAsync());
            await SoonAsync(arrival);
            HubDelivery first = await SoonAsync(wait);
            int[] numbers = first.Messages is { } messages
                ? [.. messages.Select(NumberOf)]
                : await TakeAsync(receiver, 1);
            numbers.ShouldBe([n]);
            await ShouldHaveNothingAsync(receiver);
        }
        receiver.Close();
    }

    /// <summary>An ending that comes while nobody waits is not lost either.</summary>
    [Fact]
    public async Task Receive_AfterAWaitWasGivenUp_GivesTheEndingThatCameMeanwhile()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await ShouldHaveNothingAsync(receiver);
        Hub.Partition().EndReceivers(HubEndingKind.Other, HubCondition.DetachForced);
        HubEnding ending = new(HubEndingKind.Other, HubStep.Receiving, HubCondition.DetachForced, receiver.Connection);
        // It is there, so a call that waits for nothing gets it too.
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).Ending.ShouldBe(ending);
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Receive_WithATokenThatHasFired_GivesWhatHasArrived()
    {
        Hub.Partition().Arrive(Events(1, 1));
        IHubReceiver receiver = await OpenAsync(Request());
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).Messages.ShouldNotBeNull().Count.ShouldBe(1);
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        receiver.Close();
    }

    [Fact]
    public async Task Receive_WhenItHasEnded_GivesWhatHadArrivedFirst()
    {
        Hub.Partition().Arrive(Events(1, 3));
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Partition().EndReceivers(HubEndingKind.ClosedWithoutError);
        (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
        await ShouldEndAsync(
            receiver,
            new HubEnding(HubEndingKind.ClosedWithoutError, HubStep.Receiving, Connection: receiver.Connection)
        );
        // Nothing opens again by itself.
        Hub.Openings.Count.ShouldBe(1);
    }

    /// <summary>What happens to the connection later changes nothing for a receiver that has ended.</summary>
    [Fact]
    public async Task Receive_AfterTheEnding_GivesTheSameOneWhateverHappens()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        StandInConnection connection = Hub.Current;
        Hub.Partition().EndReceivers(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        HubEnding ending = new(
            HubEndingKind.AnotherReader,
            HubStep.Receiving,
            HubCondition.LinkStolen,
            connection.Number
        );
        await ShouldEndAsync(receiver, ending);
        connection.FallSilent();
        await ShouldEndAsync(receiver, ending);
        connection.Break();
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Receive_AnEndingWhileSomebodyWaits_ReachesThem()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        Hub.Partition().EndReceivers(HubEndingKind.TokenRanOut, HubCondition.UnauthorizedAccess);
        (await wait).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.TokenRanOut);
    }

    [Fact]
    public async Task Close_WhileSomebodyWaits_GivesTheirWaitUp()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        receiver.Close();
        (await wait).IsGivenUp.ShouldBeTrue();
        Hub.OpenReceivers.ShouldBe(0);
        Hub.Partition().Arrive(Events(1, 1));
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>What had arrived and was not taken is dropped, and so is an ending.</summary>
    [Fact]
    public async Task Close_WithMessagesThatNobodyTook_DropsThem()
    {
        Hub.Partition().Arrive(Events(1, 3));
        IHubReceiver receiver = await OpenAsync(Request());
        receiver.Close();
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
        receiver.Close();
    }

    [Fact]
    public async Task Close_AfterItHasEnded_DropsTheEnding()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Partition().EndReceivers(HubEndingKind.Busy);
        receiver.Close();
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>
    /// A caller that does not take holds the hub back, by the number of messages and by their size. Of messages with three bytes, the second
    /// one goes over a limit of four, and a third one does not come.
    /// </summary>
    [Theory]
    [InlineData(4, long.MaxValue, 4)]
    [InlineData(100, 4, 2)]
    [InlineData(100, 1, 1)]
    public async Task Receive_ACallerThatDoesNotTake_HoldsTheHubBack(int most, long bytes, int waiting)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        Hub.Partition().Arrive(Events(1, 50));
        // Nobody has taken anything, so the hub has sent no more than may wait, wherever that is.
        Hub.Sent.ShouldBe(waiting);
        (await TakeAsync(receiver, 50)).ShouldBe(Enumerable.Range(1, 50));
        Hub.MostWaiting.ShouldBe(waiting);
        receiver.Close();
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
        Hub.Partition().Arrive(Events(1, 8));
        Hub.Partition().AgeOut(2);
        IHubReceiver receiver = await OpenAsync(Request(Place(kind, n)));
        Hub.Partition().Arrive(Events(9, 9));
        (await TakeAsync(receiver, 1))[0].ShouldBe(first);
        receiver.Close();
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
        Hub.Partition().Arrive(Events(0, 0));
        (await TakeAsync(receiver, 1)).ShouldBe([0]);
        receiver.Close();
    }

    [Theory]
    [InlineData(nameof(HubPlaceKind.AtNumber))]
    [InlineData(nameof(HubPlaceKind.AfterNumber))]
    public async Task Open_ANumberThatTheHubHasNotGiven_IsRefused(string kind)
    {
        Hub.Partition().Arrive(Events(1, 8));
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
        Hub.OpenReceivers.ShouldBe(0);
    }

    [Fact]
    public async Task Open_WithATokenThatHasFired_OpensNothing()
    {
        IHubReceiver other = await OpenAsync(Request(epoch: 1));
        HubOpening opening = await SoonAsync(Connector.OpenAsync(Request(epoch: 2), s_fired));
        opening.IsOpen.ShouldBeFalse();
        opening.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
        // Nobody was put out for it.
        Hub.OpenReceivers.ShouldBe(1);
        await ShouldHaveNothingAsync(other);
        other.Close();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Open_WithAnEqualOrAGreaterEpoch_PutsTheOtherReaderOut(long epoch)
    {
        IHubReceiver first = await OpenAsync(Request(epoch: 3));
        IHubReceiver second = await OpenAsync(Request(epoch: epoch));
        (await TakeAsync(first)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
        foreach (long? lower in new long?[] { 2, null })
        {
            HubOpening refused = await SoonAsync(Connector.OpenAsync(Request(epoch: lower), End));
            refused.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
        }
        Hub.OpenReceivers.ShouldBe(1);
        second.Close();
    }

    /// <summary>Two receivers of one connection fall silent together, and a third on another one does not.</summary>
    [Fact]
    public async Task Receive_OnASilentConnection_GivesEverythingInOrderAfterwards()
    {
        IHubReceiver[] together = [await OpenAsync(Request()), await OpenAsync(Request(partition: "1"))];
        StandInConnection silent = Hub.Current;
        Hub.NewConnection();
        IHubReceiver other = await OpenAsync(Request(partition: "2"));
        together[1].Connection.ShouldBe(together[0].Connection);
        other.Connection.ShouldNotBe(together[0].Connection);
        silent.FallSilent();
        foreach (string partition in new[] { "0", "1", "2" })
        {
            Hub.Partition(partition).Arrive(Events(1, 3));
        }
        (await TakeAsync(other, 3)).ShouldBe([1, 2, 3]);
        foreach (IHubReceiver receiver in together)
        {
            (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        }
        silent.Resume();
        foreach (IHubReceiver receiver in together)
        {
            (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
            receiver.Close();
        }
        other.Close();
    }

    /// <summary>
    /// A reader that takes a silent connection for dead gets another one, and so does everybody after it. Who is on the silent one stays
    /// there.
    /// </summary>
    [Fact]
    public async Task Open_NotOnASilentConnection_OpensThisAndTheNextOnAnother()
    {
        IHubReceiver first = await OpenAsync(Request());
        StandInConnection silent = Hub.Current;
        silent.FallSilent();
        Hub.Partition().Arrive(Events(1, 2));
        IHubReceiver second = await OpenAsync(Request(avoid: first.Connection));
        second.Connection.ShouldNotBe(first.Connection);
        (await TakeAsync(second, 2)).ShouldBe([1, 2]);
        IHubReceiver third = await OpenAsync(Request(partition: "1"));
        third.Connection.ShouldBe(second.Connection);
        await ShouldHaveNothingAsync(first);
        silent.Resume();
        (await TakeAsync(first, 2)).ShouldBe([1, 2]);
    }

    /// <summary>All the readers of a dead connection come together on one other, and not on one each.</summary>
    [Fact]
    public async Task Open_NotOnAConnectionThatWasLeft_SharesTheOneInUse()
    {
        IHubReceiver first = await OpenAsync(Request());
        IHubReceiver second = await OpenAsync(Request(avoid: first.Connection));
        second.Connection.ShouldNotBe(first.Connection);
        IHubReceiver third = await OpenAsync(Request(partition: "1", avoid: first.Connection));
        third.Connection.ShouldBe(second.Connection);
    }

    /// <summary>What came during the silence is behind a hole, so the ending comes and not that.</summary>
    [Fact]
    public async Task Receive_WhenASilentConnectionBreaks_GivesTheEndingAndNothingBehindTheHole()
    {
        Hub.Partition().Arrive(Events(1, 2));
        IHubReceiver receiver = await OpenAsync(Request());
        StandInConnection connection = Hub.Current;
        connection.FallSilent();
        Hub.Partition().Arrive(Events(3, 4));
        connection.Break();
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        await ShouldEndAsync(
            receiver,
            new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: connection.Number)
        );
    }

    /// <summary>Each receiver of the connection gets an ending of its own, and one on another connection goes on.</summary>
    [Fact]
    public async Task Receive_WhenAConnectionBreaks_EndsItsReceiversAndNoOther()
    {
        StandInConnection connection = Hub.Current;
        IHubReceiver[] together = [await OpenAsync(Request()), await OpenAsync(Request(partition: "1"))];
        Hub.NewConnection();
        IHubReceiver other = await OpenAsync(Request());
        connection.Break();
        foreach (IHubReceiver receiver in together)
        {
            await ShouldEndAsync(
                receiver,
                new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: connection.Number)
            );
        }
        Hub.Partition().Arrive(Events(1, 1));
        (await TakeAsync(other, 1)).ShouldBe([1]);
        other.Close();
    }

    /// <summary>What had come before the silence is there: the message, and the ending behind it.</summary>
    [Fact]
    public async Task Receive_OfWhatCameBeforeASilence_GivesTheMessageAndTheEnding()
    {
        Hub.Partition().Arrive(Events(1, 1));
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Partition().EndReceivers(HubEndingKind.Busy, HubCondition.ServerBusy);
        Hub.Current.FallSilent();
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
        Hub.Current.FallSilent();
        await CloseAsync(receiver);
        (await wait).IsGivenUp.ShouldBeTrue();
        Hub.OpenReceivers.ShouldBe(0);
    }
}
