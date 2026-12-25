using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;

namespace Spruit.Spikes.Amqp.Memory;

// dispose is false only for WindowRun, which asks what happens without the call.
internal sealed class AzureClient(bool dispose = true) : IClient
{
    private static readonly string[] s_listen = ["Listen"];
    private AmqpConnection? _connection;
    private readonly List<ReceivingAmqpLink> _links = [];
    private AmqpSession? _prepared;
    private AmqpCbsLink? _cbs;
    private Target? _target;

    public DateTimeOffset TokenExpires { get; private set; }

    public bool Open =>
        _connection?.State == AmqpObjectState.Opened && _links.TrueForAll(l => l.State == AmqpObjectState.Opened);

    public async Task ConnectAsync(Target target, Closed closed, CancellationToken cancellationToken)
    {
        _target = target;
        AmqpConnection connection = await AzureConnector.OpenAsync(target.Endpoint, cancellationToken);
        _connection = connection;
        connection.Closed += (_, _) => closed(Condition(connection.TerminalException), connection.TerminalException);
        _cbs = new AmqpCbsLink(connection);
        await RenewAsync(cancellationToken);
        _prepared = await SessionAsync(cancellationToken);
    }

    private async Task<AmqpSession> SessionAsync(CancellationToken cancellationToken)
    {
        AmqpSession session = _connection!.CreateSession(new AmqpSessionSettings()); // set by ConnectAsync
        await session.OpenAsync(cancellationToken);
        return session;
    }

    public async Task RenewAsync(CancellationToken cancellationToken)
    {
        SpikeToken token = await _target!.TokenAsync(cancellationToken); // set by ConnectAsync, as is _cbs
        await AzureCbs.PutAsync(
            _cbs!,
            _target.Endpoint.Namespace,
            _target.Audience,
            s_listen,
            token,
            cancellationToken
        );
        TokenExpires = token.ExpiresAt;
    }

    public async Task<Action<int>> AttachAsync(
        LinkPlan plan,
        Sink sink,
        Closed closed,
        CancellationToken cancellationToken
    )
    {
        AmqpSession session = _prepared ?? await SessionAsync(cancellationToken);
        _prepared = null;
        var filters = new FilterSet();
        filters.Add(EventHubsLink.SelectorFilterName, new DescribedType(EventHubsLink.SelectorFilterCode, plan.Filter));
        var settings = new AmqpLinkSettings
        {
            Role = true,
            LinkName = "spike-" + Guid.NewGuid().ToString("N"),
            Source = new Source { Address = plan.Path, FilterSet = filters },
            Target = new Microsoft.Azure.Amqp.Framing.Target { Address = Guid.NewGuid().ToString("N") },
            SettleType = SettleMode.SettleOnSend,
            AutoSendFlow = false,
            TotalLinkCredit = 0,
        };
        if (plan.Epoch is { } epoch)
        {
            settings.Properties = new Fields();
            settings.Properties.Add(EventHubsLink.EpochProperty, epoch);
        }

        var link = new ReceivingAmqpLink(settings);
        link.AttachTo(session);
        link.Closed += (_, _) => closed(Condition(link.TerminalException), link.TerminalException);
        // Before the link opens, so that a message sent without credit is seen too.
        link.RegisterMessageListener(m => OnMessage(link, sink, m, dispose));
        await link.OpenAsync(cancellationToken);
        _links.Add(link);
        return credit => link.IssueCredit((uint)credit, false, AmqpConstants.NullBinary);
    }

    // DisposeDelivery is what opens the session's window again, for a settled delivery too: without
    // it the window of 5,000 transfers runs out, and a hub that keeps to it sends no more.
    private static void OnMessage(ReceivingAmqpLink link, Sink sink, AmqpMessage message, bool dispose)
    {
        Action<long>? arrived = sink.Arriving();
        using (message)
        {
            arrived?.Invoke(message.MessageAnnotations.Map.TryGetValue(Clients.Sequence, out long n) ? n : -1);

            Stream wire = message.ToStream();
            int length = (int)wire.Length;
            Span<byte> copy = sink.Copy(length);
            wire.ReadExactly(copy);
            sink.Copied(copy);
            if (dispose)
            {
                link.DisposeDelivery(message, true, AmqpConstants.AcceptedOutcome);
            }
        }

        sink.Released();
    }

    private static string? Condition(Exception? e) => (e as AmqpException)?.Error?.Condition.Value;

    public async ValueTask DisposeAsync()
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            await _connection.CloseAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception) // best-effort dispose path: a connection that is cut off can't be closed in order
        {
            _connection.Abort();
        }
    }
}
