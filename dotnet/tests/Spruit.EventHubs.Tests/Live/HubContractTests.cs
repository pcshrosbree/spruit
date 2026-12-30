using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// What a reader may rely on beside <see cref="ReceiverContractTests"/>, if a connector puts several receivers on one connection, and a hub has several readers. One case is here for another reason, which it
/// names.
/// </summary>
public abstract class HubContractTests : ReceiverContractTests
{
    private static readonly CancellationToken s_fired = new(canceled: true);

    private static CancellationToken End => TestContext.Current.CancellationToken;

    /// <summary>The hub's words alone don't say this ending: the token's time does. So the real receiver has a test of its own for it.</summary>
    [Fact]
    public async Task Receive_ATokenThatRunsOutWhileSomebodyWaits_ReachesThem()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        Hub.Partition().EndReceivers(HubEndingKind.TokenRanOut, HubCondition.UnauthorizedAccess);
        (await wait).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.TokenRanOut);
    }

    [Fact]
    public async Task Open_WithATokenThatHasFired_PutsNobodyOut()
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
}
