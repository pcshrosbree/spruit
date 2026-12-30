using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The real receiver keeps the contract, over AMQP to a hub on this machine. It has a connection of its own, so the promises for several receivers on one
/// (<see cref="HubContractTests"/>) are not for it yet.
/// </summary>
public sealed class AmqpContractTests : ReceiverContractTests, IAsyncDisposable
{
    private readonly AmqpHub _amqp;

    public AmqpContractTests() => _amqp = new AmqpHub(Hub);

    private protected override IHubConnector Connector => _amqp;

    private protected override int Sent => _amqp.Sent;

    private protected override async Task ArriveAsync(params HeldEvent[] events)
    {
        await base.ArriveAsync(events);
        await SettleAsync();
    }

    private protected override Task SettleAsync() => SoonAsync(_amqp.HasArrivedAsync());

    private protected override Task EndAsync(HubEndingKind kind, HubCondition condition = HubCondition.None) =>
        SoonAsync(_amqp.EndAsync(kind, condition));

    private protected override Task FallSilentAsync() => SoonAsync(_amqp.FallSilentAsync());

    private protected override Task ResumeAsync() => SoonAsync(_amqp.ResumeAsync());

    private protected override Task BreakAsync() => SoonAsync(_amqp.BreakAsync());

    private protected override Task ShouldHaveNoReceiverAsync() =>
        SoonAsync(_amqp.HasNoClientAsync(TestContext.Current.CancellationToken));

    private protected override void ShouldHaveOpenedNothing() => _amqp.HasConnected.ShouldBeFalse();

    public ValueTask DisposeAsync() => _amqp.DisposeAsync();
}
