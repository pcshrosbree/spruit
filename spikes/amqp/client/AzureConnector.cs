using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;
using Microsoft.Azure.Amqp.Transport;

namespace Spruit.Spikes.Amqp;

// Opens a Microsoft.Azure.Amqp connection the way Event Hubs expects: TCP, TLS (unless the
// endpoint says otherwise), SASL with the anonymous mechanism the Event Hubs SDK names MSSBCBS,
// then AMQP.
internal static class AzureConnector
{
    public static async Task<AmqpConnection> OpenAsync(Endpoint endpoint, CancellationToken cancellationToken)
    {
        var settings = new AmqpSettings();
        var sasl = new SaslTransportProvider();
        sasl.Versions.Add(new AmqpVersion(1, 0, 0));
        sasl.AddHandler(new SaslAnonymousHandler("MSSBCBS"));
        settings.TransportProviders.Add(sasl);
        var amqp = new AmqpTransportProvider();
        amqp.Versions.Add(new AmqpVersion(1, 0, 0));
        settings.TransportProviders.Add(amqp);
        TransportSettings transportSettings = new TcpTransportSettings
        {
            Host = endpoint.ConnectHost,
            Port = endpoint.ConnectPort,
        };
        if (endpoint.UseTls)
        {
            transportSettings = new TlsTransportSettings(transportSettings) { TargetHost = endpoint.Namespace };
        }

        var initiator = new AmqpTransportInitiator(settings, transportSettings);
        TransportBase transport = await initiator.ConnectAsync(cancellationToken).ConfigureAwait(false);
        var connectionSettings = new AmqpConnectionSettings
        {
            ContainerId = Guid.NewGuid().ToString("N"),
            HostName = endpoint.Namespace,
            IdleTimeOut = 60_000,
        };
        var connection = new AmqpConnection(transport, settings, connectionSettings);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
