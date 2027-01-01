using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>When a receiver counts as one that somebody has waited for (decision 0187, point 4).</summary>
public sealed class LastingReceiverWaitTests
{
    /// <summary>A hub whose message comes when a silence has lasted so long, and not before.</summary>
    private sealed class Late(SetClock clock) : IHubConnector, IHubReceiver
    {
        public Func<TimeSpan> After { get; set; } = static () => TimeSpan.Zero;

        public long Connection => 1;

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Task.FromResult(new HubOpening(this));

        public ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            if (stop.IsCancellationRequested)
            {
                // Nothing is there yet.
                return ValueTask.FromResult(default(HubDelivery));
            }
            clock.Advance(After());
            return ValueTask.FromResult(new HubDelivery([new byte[] { 1, 2, 3 }]));
        }

        public void Close() { }
    }

    /// <summary>The message is there just as the silence is over, or a moment before. In the first case the time has run out, although nobody has asked the hub.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task LookAsync_AMessageComesAtTheEndOfTheSilence_CountsAsAWaitOnlyIfItWasOver(
        long ticksBefore,
        int waits
    )
    {
        SetClock clock = new();
        Late hub = new(clock);
        HubAccess access = new(hub, new NotedStrategy(), Limit: null, new StorageMemory(), clock, new NothingGone());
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
        // Long before, the connection counts as repaired. That ends a wait too, but no silence.
        silence.Steps.BeginWith(TimeSpan.FromSeconds(7));
        hub.After = () => silence.Steps.Left - TimeSpan.FromTicks(ticksBefore);

        LastingDelivery delivery = await receiver.LookAsync(TestContext.Current.CancellationToken);

        delivery.Messages.ShouldNotBeNull();
        receiver.Waits.ShouldBe(waits);
        receiver.Close();
    }
}
