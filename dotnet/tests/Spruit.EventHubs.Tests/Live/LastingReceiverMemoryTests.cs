using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What it costs that a read outlives its connection, as long as the connection holds.</summary>
[Collection(MeasuringTests.Name)]
public sealed class LastingReceiverMemoryTests
{
    /// <summary>Its receiver always has the same message ready.</summary>
    private sealed class Ready : IHubConnector, IHubReceiver
    {
        private readonly HubDelivery _delivery = new([new byte[] { 1, 2, 3 }]);

        public long Connection => 1;

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Task.FromResult(new HubOpening(this));

        public ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop) => ValueTask.FromResult(_delivery);

        public void Close() { }
    }

    /// <summary>On a partition with few events, each message is a delivery of its own.</summary>
    [Fact]
    public void ReceiveAsync_MessagesThatAreThere_AllocatesNothing()
    {
        HubAccess access = new(
            new Ready(),
            new NotedStrategy(),
            Limit: null,
            new StorageMemory(),
            new SetClock(),
            new NothingGone()
        );
        // The time of a silence is counted here, as in a read.
        SilentLink silence = new(
            access,
            new RangeQuestion("example.servicebus.windows.net", "hub", "$Default", "0"),
            TimeSpan.FromSeconds(10),
            hear: static _ => { },
            hearAtOnce: static _ => { }
        )
        {
            Counts = true,
        };
        LastingReceiver receiver = new(
            access,
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            LiveMessages.MostEntries,
            silence
        );
        EventPosition position = new(5, DateTimeOffset.UnixEpoch);
        int came = 0;

        long allocated = Allocations.InRounds(rounds: 100, () =>
        {
#pragma warning disable VSTHRD002, CA2012 // The receiver has the message ready, so nobody waits.
            LastingDelivery delivery = receiver.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, CA2012
            came += delivery.Messages is null ? 0 : 1;
            receiver.Last = (position, "100");
        });

        allocated.ShouldBe(0);
        came.ShouldBe(100 * Allocations.Groups);
        receiver.Close();
    }
}
