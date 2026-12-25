using System.Collections.Concurrent;
using System.Net.Security;
using System.Runtime.CompilerServices;
using Amqp;
using Amqp.Framing;
using Amqp.Handler;
using Amqp.Sasl;
using Amqp.Types;

namespace Spruit.Spikes.Amqp.Memory;

internal sealed class LiteClient : IClient
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _pumps = [];
    private Hooks? _hooks;
    private Connection? _connection;
    private readonly List<ReceiverLink> _links = [];
    private Session? _prepared;
    private LiteCbs? _cbs;
    private Target? _target;

    public DateTimeOffset TokenExpires { get; private set; }

    public bool Open => _connection is { IsClosed: false } && _links.TrueForAll(l => !l.IsClosed);

    public async Task ConnectAsync(Target target, Closed closed, CancellationToken cancellationToken)
    {
        _target = target;
        Endpoint ep = target.Endpoint;
        var factory = new ConnectionFactory();
        factory.SASL.Profile = SaslProfile.Anonymous;
        factory.AMQP.HostName = ep.Namespace;
        factory.AMQP.ContainerId = Guid.NewGuid().ToString("N");
        _hooks = new Hooks(ep.Namespace);
        var address = new Address(ep.ConnectHost, ep.ConnectPort, null, null, "/", ep.UseTls ? "amqps" : "amqp");
        // The caller's limit ends the wait, also while the server has not answered yet. The TLS handshake
        // blocks its thread, which can be the caller's if the connection is there at once: hence Task.Run.
        // A connection that opens after that is left alone: it has no link, and ends with the process.
        _connection = await Task.Run(() => factory.CreateAsync(address, cancellationToken, _hooks), cancellationToken)
            .WaitAsync(cancellationToken);
        _connection.AddClosedCallback((_, error) => closed(Condition(error), null));
        _cbs = new LiteCbs(new Session(_connection), Clients.OpenTimeout);
        await RenewAsync(cancellationToken);
        _prepared = new Session(_connection); // asks for the session at once
    }

    public async Task RenewAsync(CancellationToken cancellationToken)
    {
        SpikeToken token = await _target!.TokenAsync(cancellationToken); // set by ConnectAsync, as is _cbs
        await _cbs!.PutTokenAsync(token, _target.Audience).WaitAsync(cancellationToken);
        TokenExpires = token.ExpiresAt;
    }

    public async Task<Action<int>> AttachAsync(
        LinkPlan plan,
        Sink sink,
        Closed closed,
        CancellationToken cancellationToken
    )
    {
        var attach = new Attach
        {
            Source = new Source
            {
                Address = plan.Path,
                FilterSet = new Map
                {
                    {
                        new Symbol(EventHubsLink.SelectorFilterName),
                        new DescribedValue(EventHubsLink.SelectorFilterCode, plan.Filter)
                    },
                },
            },
            Target = new global::Amqp.Framing.Target { Address = Guid.NewGuid().ToString("N") },
            SndSettleMode = SenderSettleMode.Settled,
            RcvSettleMode = ReceiverSettleMode.First,
        };
        if (plan.Epoch is { } epoch)
        {
            attach.Properties = new Fields { { new Symbol(EventHubsLink.EpochProperty), epoch } };
        }

        var attached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Session session = _prepared ?? new Session(_connection);
        _prepared = null;
        string name = "spike-" + Guid.NewGuid().ToString("N");
        _hooks!.Sinks[name] = sink; // before the attach, so that a message sent without credit is seen too
        var link = new ReceiverLink(session, name, attach, (_, _) => attached.TrySetResult(true));
        link.AddClosedCallback(
            (_, error) =>
            {
                closed(Condition(error), null);
                attached.TrySetResult(false);
            }
        );
        if (!await attached.Task.WaitAsync(cancellationToken))
        {
            throw new LinkRefusedException("the link was refused");
        }

        _links.Add(link);
        link.SetCredit(0, CreditMode.Manual);
        _pumps.Add(Task.Run(() => PumpAsync(link, sink)));
        return credit => link.SetCredit(credit, CreditMode.Manual);
    }

    private static string? Condition(Error? error) => error?.Condition is { } c ? (string)c : null;

    // Takes the library's own copy of each message off its queue. The hook has copied the bytes; a
    // message is released only here, when the library holds nothing more of it.
    private async Task PumpAsync(ReceiverLink link, Sink sink)
    {
        while (!_stop.IsCancellationRequested && !link.IsClosed)
        {
            try
            {
                Message? message = await link.ReceiveAsync(TimeSpan.FromSeconds(1));
                if (message is not null)
                {
                    message.Dispose();
                    sink.Released();
                }
            }
            catch (AmqpException)
            {
                return; // the link ended, which its closed callback reports
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_pumps);
        if (_connection is { IsClosed: false })
        {
            try
            {
                await _connection.CloseAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception) // best-effort dispose path: a connection that is cut off can't be closed in order
            { }
        }

        _stop.Dispose();
    }

    // Sees each delivery as it arrives, before the library queues it. AMQP Lite gives a message's
    // bytes nowhere else, so they are copied here. The library has
    // decoded the message by now.
    private sealed class Hooks(string tlsHost) : IHandler
    {
        private const string DeliveryType = "Amqp.Delivery, Amqp.Net";

        public ConcurrentDictionary<string, Sink> Sinks { get; } = new(StringComparer.Ordinal);

        public bool CanHandle(EventId id) => id is EventId.SslAuthenticate or EventId.ReceiveDelivery;

        public void Handle(Event protocolEvent)
        {
            if (protocolEvent.Id == EventId.SslAuthenticate)
            {
                ((SslStream)protocolEvent.Context).AuthenticateAsClient(tlsHost);
                return;
            }

            if (protocolEvent.Link is null || !Sinks.TryGetValue(protocolEvent.Link.Name, out Sink? sink))
            {
                return;
            }

            if (sink.Arriving() is { } arrived)
            {
                Message decoded = DeliveryMessage(protocolEvent.Context);
                arrived(decoded.MessageAnnotations?[new Symbol(Clients.Sequence)] is long n ? n : -1);
            }

            ByteBuffer buffer = DeliveryBuffer(protocolEvent.Context);
            int start = BufferStart(buffer);
            ReadOnlySpan<byte> frames = buffer.Buffer.AsSpan(start, buffer.WritePos - start);
            ReadOnlySpan<byte> message = frames[Encoded.Payload(frames)..];
            Span<byte> copy = sink.Copy(message.Length);
            message.CopyTo(copy);
            sink.Copied(copy);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Buffer")]
        private static extern ref ByteBuffer DeliveryBuffer([UnsafeAccessorType(DeliveryType)] object delivery);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Message")]
        private static extern Message DeliveryMessage([UnsafeAccessorType(DeliveryType)] object delivery);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Start")]
        private static extern int BufferStart(ByteBuffer buffer);
    }
}
