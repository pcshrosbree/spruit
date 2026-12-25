namespace Spruit.Spikes.Amqp;

// Where to connect. Namespace is the host name the service knows: the TLS host and the host in the CBS
// audience. ConnectHost and ConnectPort are where the TCP connection goes, which differs only for the fake
// peer on loopback and for the relay in front of a hub. A connection to a real hub always uses TLS.
internal sealed record Endpoint(string Namespace, string ConnectHost, int ConnectPort, bool UseTls)
{
    public static Endpoint ForNamespace(string fqns) => new(fqns, fqns, 5671, true);
}
