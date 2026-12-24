using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;
using Microsoft.Azure.Amqp.Transport;

namespace Spruit.Spikes.AotReceive;

// The receive path on Microsoft.Azure.Amqp: TLS and SASL connection, CBS token exchange, a
// receiver link with explicit credit, and message decoding.
internal static class AzureLoop
{
    private static readonly string[] s_listen = ["Listen"];

    public static async Task RunAsync(Target target, CancellationToken cancellationToken)
    {
        AmqpConnection connection = await ConnectAsync(target, cancellationToken).ConfigureAwait(false);
        try
        {
            var cbs = new AmqpCbsLink(connection);
            await PutTokenAsync(cbs, target, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            ReceivingAmqpLink link = await AttachAsync(connection, target, cancellationToken).ConfigureAwait(false);
            await PutTokenAsync(cbs, target, TimeSpan.FromMinutes(20), cancellationToken).ConfigureAwait(false);
            await ReceiveAsync(link, target.Count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            connection.Abort();
        }
    }

    private static async Task ReceiveAsync(ReceivingAmqpLink link, int count, CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        link.Closed += (_, _) =>
            done.TrySetException(link.TerminalException ?? new IOException("the link closed without an error"));
        int received = 0;
        link.RegisterMessageListener(message =>
        {
            using (message)
            {
                Console.WriteLine("azure: " + Describe(message));
            }

            if (Interlocked.Increment(ref received) == count)
            {
                done.TrySetResult();
            }
        });
        link.IssueCredit((uint)count, false, AmqpConstants.NullBinary);
        await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static string DecodeSample(byte[] wire)
    {
        using var stream = new BufferListStream([new ArraySegment<byte>(wire)]);
        using AmqpMessage message = AmqpMessage.CreateInputMessage(stream);
        return Describe(message);
    }

    private static async Task<AmqpConnection> ConnectAsync(Target target, CancellationToken cancellationToken)
    {
        var settings = new AmqpSettings();
        var sasl = new SaslTransportProvider();
        sasl.Versions.Add(new AmqpVersion(1, 0, 0));
        sasl.AddHandler(new SaslAnonymousHandler("ANONYMOUS"));
        settings.TransportProviders.Add(sasl);
        var amqp = new AmqpTransportProvider();
        amqp.Versions.Add(new AmqpVersion(1, 0, 0));
        settings.TransportProviders.Add(amqp);
        var tcp = new TcpTransportSettings { Host = target.Namespace, Port = 5671 };
        var tls = new TlsTransportSettings(tcp) { TargetHost = target.Namespace };
        var initiator = new AmqpTransportInitiator(settings, tls);
        TransportBase transport = await initiator.ConnectAsync(cancellationToken).ConfigureAwait(false);
        var connectionSettings = new AmqpConnectionSettings
        {
            ContainerId = Guid.NewGuid().ToString("N"),
            HostName = target.Namespace,
        };
        var connection = new AmqpConnection(transport, settings, connectionSettings);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static Task PutTokenAsync(
        AmqpCbsLink cbs,
        Target target,
        TimeSpan lifetime,
        CancellationToken cancellationToken
    ) =>
        cbs.SendTokenAsync(
            new SasProvider(target, lifetime),
            new Uri("sb://" + target.Namespace),
            target.Audience,
            target.Audience,
            s_listen,
            cancellationToken
        );

    private static async Task<ReceivingAmqpLink> AttachAsync(
        AmqpConnection connection,
        Target target,
        CancellationToken cancellationToken
    )
    {
        AmqpSession session = connection.CreateSession(new AmqpSessionSettings());
        await session.OpenAsync(cancellationToken).ConfigureAwait(false);
        var filters = new FilterSet();
        filters.Add(Target.FilterName, new DescribedType(Target.FilterCode, Target.FromStart));
        var settings = new AmqpLinkSettings
        {
            Role = true,
            LinkName = "aot-" + Guid.NewGuid().ToString("N"),
            Source = new Source { Address = target.Path, FilterSet = filters },
            Target = new Microsoft.Azure.Amqp.Framing.Target { Address = Guid.NewGuid().ToString("N") },
            SettleType = SettleMode.SettleOnSend,
            AutoSendFlow = false,
            TotalLinkCredit = 0,
            Properties = new Fields(),
            DesiredCapabilities = new Multiple<AmqpSymbol>([new AmqpSymbol(Target.RuntimeMetric)]),
        };
        settings.Properties.Add(Target.EpochName, 1L);
        var link = new ReceivingAmqpLink(settings);
        link.AttachTo(session);
        await link.OpenAsync(cancellationToken).ConfigureAwait(false);
        return link;
    }

    // Reads every section, so that the analysis covers the decoding of each: the bytes as received
    // first, then the library's own view of them.
    private static string Describe(AmqpMessage message)
    {
        using Stream stream = message.ToStream();
        byte[] wire = new byte[stream.Length];
        stream.ReadExactly(wire);
        int body = 0;
        if ((message.Sections & SectionFlag.Data) != 0)
        {
            foreach (Data data in message.DataBody)
            {
                body += ((ArraySegment<byte>)data.Value).Count;
            }
        }
        else if ((message.Sections & SectionFlag.AmqpValue) != 0)
        {
            body = message.ValueBody.Value is null ? 0 : 1;
        }
        else if ((message.Sections & SectionFlag.AmqpSequence) != 0)
        {
            body = message.SequenceBody.Count();
        }

        return $"wire={wire.Length} durable={message.Header.Durable} id={message.Properties.MessageId} "
            + $"delivery=[{Text(message.DeliveryAnnotations.Map)}] annotations=[{Text(message.MessageAnnotations.Map)}] "
            + $"properties=[{Text(message.ApplicationProperties.Map)}] body={body} footer=[{Text(message.Footer.Map)}]";
    }

    private static string Text(IEnumerable<KeyValuePair<MapKey, object>> map) =>
        string.Join(',', map.Select(pair => $"{pair.Key.Key}={pair.Value}"));

    private sealed class SasProvider(Target target, TimeSpan lifetime) : ICbsTokenProvider
    {
        public Task<CbsToken> GetTokenAsync(Uri namespaceAddress, string appliesTo, string[] requiredClaims)
        {
            (string token, DateTime expires) = target.SasToken(lifetime);
            return Task.FromResult(new CbsToken(token, Target.TokenType, expires));
        }
    }
}
