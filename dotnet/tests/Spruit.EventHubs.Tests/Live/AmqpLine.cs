using Spruit.EventHubs.Live;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Puts a new connection in front of the hub for each receiver, so that one can break and the next one opens.</summary>
internal sealed class AmqpLine(HubStandIn hub) : IHubConnector, IAsyncDisposable
{
    private readonly List<AmqpHub> _all = [];

    public int Openings => _all.Count;

    public AmqpHub Last => _all[^1];

    public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        _all.Add(new AmqpHub(hub));
        return Last.OpenAsync(request, stop);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (AmqpHub one in _all)
        {
            await one.DisposeAsync();
        }
    }
}
