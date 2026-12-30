using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A layer that makes faults can stand around any connector. While it makes none, nobody can tell that it is there.</summary>
public sealed class FaultLayerTests : HubContractTests
{
    /// <summary>For an opening that the caller does not give up.</summary>
    private static readonly CancellationToken s_none = CancellationToken.None;

    private readonly FaultLayer _layer;

    public FaultLayerTests() => _layer = new FaultLayer(Hub);

    private protected override IHubConnector Connector => _layer;

    [Fact]
    public async Task Open_Delayed_OpensWhenItIsLetThrough()
    {
        _layer.SetOpening(OpeningFault.Delay);
        Task<HubOpening> opening = _layer.OpenAsync(Request(), s_none);
        Hub.Openings.ShouldBeEmpty();
        opening.IsCompleted.ShouldBeFalse();
        _layer.SetOpening(OpeningFault.None);
        (await SoonAsync(opening)).IsOpen.ShouldBeTrue();
        Hub.Openings.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Open_DelayedUntilTheCallerGivesUp_OpensNothing()
    {
        _layer.SetOpening(OpeningFault.Delay);
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = _layer.OpenAsync(Request(), stop.Token);
        await stop.CancelAsync();
        (await SoonAsync(opening)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
        Hub.Openings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Open_DelayedAndThenRefused_IsRefused()
    {
        _layer.SetOpening(OpeningFault.Delay);
        Task<HubOpening> opening = _layer.OpenAsync(Request(), s_none);
        _layer.SetOpening(OpeningFault.Refuse);
        (await SoonAsync(opening)).Ending.ShouldBe(FaultLayer.Refusal);
    }

    [Fact]
    public async Task Open_GivenUpBeforeItIsRefused_IsGivenUp()
    {
        _layer.SetOpening(OpeningFault.Refuse);
        HubOpening opening = await SoonAsync(_layer.OpenAsync(Request(), new CancellationToken(canceled: true)));
        opening.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
    }

    [Fact]
    public async Task Open_Refused_OpensNothing()
    {
        _layer.SetOpening(OpeningFault.Refuse);
        (await SoonAsync(_layer.OpenAsync(Request(), s_none))).Ending.ShouldBe(FaultLayer.Refusal);
        Hub.Openings.ShouldBeEmpty();
    }

    /// <summary>
    /// The hub has let the receiver in and has put the other reader out for it. The caller hears nothing of that until it gives up, and then
    /// no receiver is left open.
    /// </summary>
    [Fact]
    public async Task Open_WhoseReplyIsLost_TakesThePartitionAndLeavesNothingOpen()
    {
        IHubReceiver other = await OpenAsync(Request(epoch: 1));
        _layer.SetOpening(OpeningFault.LoseReply);
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = _layer.OpenAsync(Request(epoch: 2), stop.Token);
        (await TakeAsync(other)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
        Hub.OpenReceivers.ShouldBe(1);
        opening.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        HubEnding ending = (await SoonAsync(opening)).Ending.ShouldNotBeNull();
        ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.OpeningLink, Connection: other.Connection));
        Hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>Everything that had arrived comes first, more than one answer if need be, and then the ending for each receiver.</summary>
    [Fact]
    public async Task Receive_OnAConnectionThatIsCut_GivesWhatHadArrivedAndThenTheEnding()
    {
        IHubReceiver[] together = [await OpenAsync(Request()), await OpenAsync(Request(partition: "1"))];
        await ShouldHaveNothingAsync(together[0]);
        Hub.Partition().Arrive(Events(1, 3));
        Hub.Sent.ShouldBe(3);
        Task<HubDelivery> wait = TakeAsync(together[1]);
        await SoonAsync(_layer.CutAsync(together[0].Connection));
        HubEnding cut = new(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: together[0].Connection);
        (await TakeAsync(together[0], 3)).ShouldBe([1, 2, 3]);
        await ShouldEndAsync(together[0], cut);
        (await wait).Ending.ShouldBe(cut);
        Hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>The hub fills up the room that each answer makes. What comes in after the cut had not arrived before it.</summary>
    [Theory]
    [InlineData(2, long.MaxValue)]
    [InlineData(100, 4)]
    public async Task Receive_OnAConnectionThatIsCut_GivesNoMoreThanHadArrived(int most, long bytes)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        await ShouldHaveNothingAsync(receiver);
        Hub.Partition().Arrive(Events(1, 10));
        Hub.Sent.ShouldBe(2);
        await SoonAsync(_layer.CutAsync(receiver.Connection));
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>The cut takes hold at once, for a receiver that somebody waits for and for one that nobody asks.</summary>
    [Fact]
    public async Task Receive_WhatArrivesAfterTheCut_NeverComes()
    {
        IHubReceiver[] together = [await OpenAsync(Request()), await OpenAsync(Request(partition: "1"))];
        Task<HubDelivery> wait = TakeAsync(together[0]);
        await SoonAsync(_layer.CutAsync(together[0].Connection));
        Hub.OpenReceivers.ShouldBe(0);
        Hub.Partition().Arrive(Events(1, 1));
        Hub.Partition("1").Arrive(Events(1, 1));
        (await wait).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
        (await TakeAsync(together[1])).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>
    /// In a silence the layer takes nothing out, so no more waits than the limit allows. What waits then comes before the ending, and no
    /// message behind it.
    /// </summary>
    [Theory]
    [InlineData(2, 2)]
    [InlineData(100, 4)]
    public async Task Receive_OnAConnectionThatIsCutInASilence_GivesWhatWaitedAndEnds(int most, int waited)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most));
        // Only what somebody has asked for can wait.
        await ShouldHaveNothingAsync(receiver);
        await SoonAsync(_layer.SilenceAsync(receiver.Connection));
        Hub.Partition().Arrive(Events(1, 4));
        await ShouldHaveNothingAsync(receiver);
        Hub.MostWaiting.ShouldBe(waited);
        await SoonAsync(_layer.CutAsync(receiver.Connection));
        (await TakeAsync(receiver, waited)).ShouldBe(Enumerable.Range(1, waited));
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>With room for one message, that one hides the ending behind it. The layer looks once more.</summary>
    [Theory]
    [InlineData(1, long.MaxValue)]
    [InlineData(100, 1)]
    public async Task Receive_OnAConnectionThatIsCut_FindsARealEndingBehindAFullReceiver(int most, long bytes)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        await ShouldHaveNothingAsync(receiver);
        Hub.Partition().Arrive(Events(1, 1));
        Hub.Partition().EndReceivers(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        await SoonAsync(_layer.CutAsync(receiver.Connection));
        (await TakeAsync(receiver, 1)).ShouldBe([1]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
    }

    /// <summary>
    /// A message came as the silence began, so the layer has it. Behind it the inner receiver is full again, and behind that is an ending.
    /// </summary>
    [Fact]
    public async Task Receive_OnAConnectionThatIsCut_FindsARealEndingBehindAMessageThatWasKept()
    {
        Scripted inner = new() { WhenStopped = Delivery(1) };
        IHubReceiver receiver = await OpenAsync(inner, most: 1);
        using CancellationTokenSource stop = new();
        Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
        await SoonAsync(inner.Layer.SilenceAsync(inner.Connection));
        // Nobody takes the message while the layer collects, so it is still there and must not count.
        await stop.CancelAsync();
        (await SoonAsync(wait)).IsGivenUp.ShouldBeTrue();
        HubEnding ending = new(HubEndingKind.AnotherReader, HubStep.Receiving);
        inner.Ready.Enqueue(Delivery(2));
        inner.Ready.Enqueue(new HubDelivery(ending));
        await SoonAsync(inner.Layer.CutAsync(inner.Connection));
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        await ShouldEndAsync(receiver, ending);
    }

    /// <summary>An answer can hold a message that came before the cut and one that came later. The second one does not get through.</summary>
    [Theory]
    [InlineData(2, long.MaxValue)]
    [InlineData(100, 4)]
    public async Task Receive_OnAConnectionThatIsCut_TakesAnAnswerInPart(int most, long bytes)
    {
        Scripted inner = new();
        IHubReceiver receiver = await OpenAsync(inner, most, bytes);
        inner.Ready.Enqueue(Delivery(1));
        inner.Ready.Enqueue(new HubDelivery([Message(2), Message(3)]));
        await SoonAsync(inner.Layer.CutAsync(inner.Connection));
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>A second cut of the same connection does nothing, also while the first one still collects.</summary>
    [Fact]
    public async Task CutAsync_Twice_CollectsOnce()
    {
        Scripted inner = new() { Hold = new TaskCompletionSource() };
        IHubReceiver receiver = await OpenAsync(inner);
        inner.Ready.Enqueue(Delivery(1));
        inner.Ready.Enqueue(Delivery(2));
        Task first = inner.Layer.CutAsync(inner.Connection);
        await SoonAsync(inner.Layer.CutAsync(inner.Connection));
        inner.Calls.ShouldBe(1);
        first.IsCompleted.ShouldBeFalse();
        inner.Hold.SetResult();
        await SoonAsync(first);
        (await TakeAsync(receiver, 2)).ShouldBe([1, 2]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    [Fact]
    public async Task Receive_AfterTheEnding_GivesItInASilenceToo()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Partition().EndReceivers(HubEndingKind.Busy);
        HubEnding ending = (await TakeAsync(receiver)).Ending.ShouldNotBeNull();
        await SoonAsync(_layer.SilenceAsync(receiver.Connection));
        await ShouldEndAsync(receiver, ending);
        await SoonAsync(_layer.CutAsync(receiver.Connection));
        await ShouldEndAsync(receiver, ending);
    }

    /// <summary>A cut also hits a receiver that the hub has open and that the caller has not heard of.</summary>
    [Fact]
    public async Task Open_WhoseReplyIsLostOnAConnectionThatIsCut_LeavesNothingOpenAtTheHub()
    {
        _layer.SetOpening(OpeningFault.LoseReply);
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = _layer.OpenAsync(Request(), stop.Token);
        Hub.OpenReceivers.ShouldBe(1);
        await SoonAsync(_layer.CutAsync(Hub.Current.Number));
        Hub.OpenReceivers.ShouldBe(0);
        opening.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        (await SoonAsync(opening)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
    }

    [Fact]
    public async Task Open_OnAConnectionThatIsCut_GivesAReceiverThatHasEnded()
    {
        await SoonAsync(_layer.CutAsync(Hub.Current.Number));
        Hub.Partition().Arrive(Events(1, 1));
        IHubReceiver receiver = await OpenAsync(Request());
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>A real ending that is there already wins over the one that the layer makes.</summary>
    [Fact]
    public async Task Receive_OnAConnectionThatIsCutAfterARealEnding_GivesTheRealOne()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Partition().EndReceivers(HubEndingKind.Busy, HubCondition.ServerBusy);
        await SoonAsync(_layer.CutAsync(receiver.Connection));
        await ShouldEndAsync(
            receiver,
            new HubEnding(HubEndingKind.Busy, HubStep.Receiving, HubCondition.ServerBusy, receiver.Connection)
        );
    }

    /// <summary>Two receivers of one connection hear nothing while the layer is silent, and nothing says why.</summary>
    [Fact]
    public async Task Receive_WhileTheLayerIsSilent_GivesNothingToAnyReceiverOfTheConnection()
    {
        IHubReceiver[] together = [await OpenAsync(Request()), await OpenAsync(Request(partition: "1"))];
        await SoonAsync(_layer.SilenceAsync(together[0].Connection));
        foreach ((int i, IHubReceiver receiver) in together.Index())
        {
            Hub.Partition(i == 0 ? "0" : "1").Arrive(Events(1, 3));
            using CancellationTokenSource stop = new();
            Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
            await stop.CancelAsync();
            (await SoonAsync(wait)).IsGivenUp.ShouldBeTrue();
        }
        _layer.EndSilence(together[0].Connection);
        foreach (IHubReceiver receiver in together)
        {
            (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
            receiver.Close();
        }
    }

    /// <summary>Once the silence has begun, nobody waits at the hub any more. So nothing that arrives can get through.</summary>
    [Fact]
    public async Task Receive_WhileTheLayerIsSilent_LosesNothing()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        await SoonAsync(_layer.SilenceAsync(receiver.Connection));
        Hub.OpenCalls.ShouldBe(0);
        Hub.Partition().Arrive(Events(1, 3));
        Hub.OpenCalls.ShouldBe(0);
        wait.IsCompleted.ShouldBeFalse();
        _layer.EndSilence(receiver.Connection);
        HubDelivery first = await wait;
        int[] numbers = [.. first.Messages.ShouldNotBeNull().Select(NumberOf)];
        int[] rest = await TakeAsync(receiver, 3 - numbers.Length);
        numbers.Concat(rest).ShouldBe([1, 2, 3]);
        receiver.Close();
    }

    [Fact]
    public async Task Close_WhileTheLayerIsSilent_IsOverAtOnce()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        await SoonAsync(_layer.SilenceAsync(receiver.Connection));
        Task<HubDelivery> wait = TakeAsync(receiver);
        await CloseAsync(receiver);
        (await wait).IsGivenUp.ShouldBeTrue();
        Hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>
    /// The layer is silent and the hub's side is well, so an ordinary opening lands on the silent connection again and hears nothing. One that
    /// avoids it gets through.
    /// </summary>
    [Fact]
    public async Task Open_NotOnTheConnectionThatTheLayerSilences_GetsThrough()
    {
        Hub.Partition().Arrive(Events(1, 1));
        IHubReceiver first = await OpenAsync(Request());
        await SoonAsync(_layer.SilenceAsync(first.Connection));
        IHubReceiver again = await OpenAsync(Request());
        again.Connection.ShouldBe(first.Connection);
        await ShouldHaveNothingAsync(again);
        IHubReceiver elsewhere = await OpenAsync(Request(avoid: first.Connection));
        elsewhere.Connection.ShouldNotBe(first.Connection);
        (await TakeAsync(elsewhere, 1)).ShouldBe([1]);
        await ShouldHaveNothingAsync(again);
    }

    private static HubDelivery Delivery(int n) => new([Message(n)]);

    private static async Task<IHubReceiver> OpenAsync(Scripted inner, int most = 100, long bytes = long.MaxValue)
    {
        FaultLayer layer = new(inner);
        inner.Layer = layer;
        return (await SoonAsync(layer.OpenAsync(Request(most: most, bytes: bytes), s_none))).Receiver.ShouldNotBeNull();
    }

    /// <summary>A message can come just when a fault stops the wait for it. It waits for the end of the silence, and comes once.</summary>
    [Fact]
    public async Task Receive_AMessageThatComesAsTheSilenceBegins_ComesAfterIt()
    {
        Scripted inner = new() { WhenStopped = Delivery(1) };
        IHubReceiver receiver = await OpenAsync(inner);
        using CancellationTokenSource stop = new();
        Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
        await SoonAsync(inner.Layer.SilenceAsync(inner.Connection));
        await stop.CancelAsync();
        (await SoonAsync(wait)).IsGivenUp.ShouldBeTrue();
        inner.Layer.EndSilence(inner.Connection);
        (await TakeAsync(receiver, 1)).ShouldBe([1]);
        (await SoonAsync(receiver.ReceiveAsync(stop.Token).AsTask())).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>The same for an ending: in a silence nobody hears that the receiver has ended.</summary>
    [Fact]
    public async Task Receive_AnEndingThatComesAsTheSilenceBegins_ComesAfterIt()
    {
        HubEnding ending = new(HubEndingKind.Busy, HubStep.Receiving, HubCondition.ServerBusy, 7);
        Scripted inner = new() { WhenStopped = new HubDelivery(ending) };
        IHubReceiver receiver = await OpenAsync(inner);
        using CancellationTokenSource stop = new();
        Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
        await SoonAsync(inner.Layer.SilenceAsync(inner.Connection));
        await stop.CancelAsync();
        (await SoonAsync(wait)).IsGivenUp.ShouldBeTrue();
        inner.Layer.EndSilence(inner.Connection);
        await ShouldEndAsync(receiver, ending);
    }

    [Fact]
    public async Task Receive_AMessageThatComesAsTheConnectionIsCut_ComesBeforeTheEnding()
    {
        Scripted inner = new() { WhenStopped = Delivery(1) };
        IHubReceiver receiver = await OpenAsync(inner);
        Task<int[]> wait = TakeAsync(receiver, 1);
        await SoonAsync(inner.Layer.CutAsync(inner.Connection));
        (await wait).ShouldBe([1]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
        inner.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task Receive_AMessageThatComesAsTheCallerGivesUp_IsNotLost()
    {
        IHubReceiver receiver = await OpenAsync(new Scripted { WhenStopped = Delivery(1) });
        using CancellationTokenSource stop = new();
        Task<HubDelivery> wait = receiver.ReceiveAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        NumberOf((await SoonAsync(wait)).Messages.ShouldNotBeNull().ShouldHaveSingleItem()).ShouldBe(1);
    }

    /// <summary>What had arrived can take more than one answer of the inner receiver.</summary>
    [Fact]
    public async Task Receive_WhatHadArrivedInSeveralAnswers_ComesWholeBeforeTheEnding()
    {
        Scripted inner = new();
        IHubReceiver receiver = await OpenAsync(inner);
        inner.Ready.Enqueue(Delivery(1));
        inner.Ready.Enqueue(Delivery(2));
        inner.Ready.Enqueue(Delivery(3));
        await SoonAsync(inner.Layer.CutAsync(inner.Connection));
        (await TakeAsync(receiver, 3)).ShouldBe([1, 2, 3]);
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>A receiver that does what the test has written down. It opens itself.</summary>
    private sealed class Scripted : IHubConnector, IHubReceiver
    {
        public FaultLayer Layer { get; set; } = null!; // Set before anybody asks for it: the helper that opens the receiver does that.

        /// <summary>What each call gives at once, one after the other.</summary>
        public Queue<HubDelivery> Ready { get; } = [];

        /// <summary>What a wait gives when its token fires, once. That is a message that has come first.</summary>
        public HubDelivery WhenStopped { get; set; }

        /// <summary>Each answer waits for this first, if it is there.</summary>
        public TaskCompletionSource? Hold { get; init; }

        /// <summary>How often somebody has asked.</summary>
        public int Calls { get; private set; }

        public bool IsClosed { get; private set; }

        public long Connection => 7;

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Task.FromResult(new HubOpening(this));

        public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            Calls++;
            await (Hold?.Task ?? Task.CompletedTask);
            if (Ready.TryDequeue(out HubDelivery there) || stop.IsCancellationRequested)
            {
                return there;
            }
            TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (stop.UnsafeRegister(_ => stopped.SetResult(), null))
            {
                await stopped.Task;
            }
            there = WhenStopped;
            WhenStopped = default;
            return there;
        }

        public void Close() => IsClosed = true;
    }
}
