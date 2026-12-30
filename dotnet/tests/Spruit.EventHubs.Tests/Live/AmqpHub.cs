using Azure.Core;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// Puts the real receiver, AMQP and a hub on this machine in front of the stand-in. The stand-in says which events a receiver gets, and here they go over a
/// connection. For one receiver.
/// </summary>
internal sealed class AmqpHub(HubStandIn hub) : IHubConnector, IAsyncDisposable
{
    private readonly FakePartition _partition = new();
    private FakeHub? _served;
    private IHubReceiver? _source;

    /// <summary>The stand-in's receiver has one caller at a time.</summary>
    private readonly SemaphoreSlim _one = new(1);

    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        HubOpening there = await hub.OpenAsync(request, stop);
        if (!there.IsOpen)
        {
            return there;
        }
        _source = there.Receiver;
        HubConnector connector = new(new OneToken(), new OneTry(), new SetClock(), async (_, _) =>
        {
            _served = await FakeHub.StartAsync(desk: new FakeTokenDesk(), partition: _partition);
            return new HubStreamOpening(_served.Client);
        });
        HubOpening opening = await connector.OpenAsync(request, stop);
        await SendAsync();
        return opening;
    }

    /// <summary>What has come to the stand-in's receiver goes on to the real one. A test calls it after it has let events arrive.</summary>
    public async Task SendAsync()
    {
        await _one.WaitAsync();
        try
        {
            while (
                _source is not null
                && (await _source.ReceiveAsync(new CancellationToken(canceled: true))).Messages is { } messages
            )
            {
                await _partition.ArriveAsync([.. messages.Select(static one => one.ToArray())]);
            }
        }
        finally
        {
            _one.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _source?.Close();
        if (_served is not null)
        {
            await _served.DisposeAsync();
        }
        _partition.Dispose();
        _one.Dispose();
    }

    private sealed class OneToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Spruit must not block a thread.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(new AccessToken("made up", DateTimeOffset.UnixEpoch.AddHours(1)));
    }

    private sealed class OneTry : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;
    }
}
