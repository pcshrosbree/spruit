using Spruit.EventHubs.Live;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Puts a new connection in front of the hub for each receiver, so that one can break and the next one opens.</summary>
internal sealed class AmqpLine(HubStandIn hub) : IHubConnector, IAsyncDisposable
{
    private readonly List<AmqpHub> _all = [];

    public int Openings => _all.Count;

    public AmqpHub Last => _all[^1];

    /// <summary>
    /// The last opening is over. If it has brought a receiver, the reader has taken all that the hub has sent to it, and waits for more. So the hub's next step can't take an event from the reader, and the clock
    /// doesn't run while one is on its way.
    /// </summary>
    public bool IsAtRest =>
        Openings > 0 && Last is { HasAnswered: true } last && _receiver?.WaitsAfter(last.Given) is not false;

    private WatchedReceiver? _receiver;

    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        AmqpHub one = new(hub);
        _all.Add(one);
        HubOpening opening = await one.OpenAsync(request, stop);
        _receiver = opening.Receiver is { } receiver ? new WatchedReceiver(receiver) : null;
        one.HasAnswered = true;
        return _receiver is null ? opening : new HubOpening(_receiver);
    }

    /// <summary>Counts what the reader takes, and knows whether it waits.</summary>
    private sealed class WatchedReceiver(IHubReceiver receiver) : IHubReceiver
    {
        private int _waiting;
        private int _taken;

        public long Connection => receiver.Connection;

        /// <summary>So many messages have been taken, and after the last of them the reader has come back for more.</summary>
        public bool WaitsAfter(int given) => Volatile.Read(ref _taken) == given && Volatile.Read(ref _waiting) > 0;

        public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            // A call that has been given up already only looks.
            int waits = stop.IsCancellationRequested ? 0 : 1;
            Interlocked.Add(ref _waiting, waits);
            HubDelivery delivery = default;
            try
            {
                delivery = await receiver.ReceiveAsync(stop);
            }
            finally
            {
                // In this order: otherwise it would look for a moment as if the reader had come back.
                Interlocked.Add(ref _waiting, -waits);
                Interlocked.Add(ref _taken, delivery.Messages?.Count ?? 0);
            }
            return delivery;
        }

        public void Close() => receiver.Close();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (AmqpHub one in _all)
        {
            await one.DisposeAsync();
        }
    }
}
