using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;

namespace Spruit.Spikes.Amqp.Peer;

// How the fake peer behaves. A token is valid until its own expiry, then the peer detaches the hub's links
// with amqp:unauthorized-access; ValidityCap cuts that short, and CloseOnExpiry closes the whole
// connection with an error instead, or, with CloseWithoutError, without one. IgnoreExpiry: nothing ends.
// ErrorText replaces every description that the peer sends, as a service might echo a request in its errors.
// RefuseTokensAfter refuses every token after that many
// requests. CbsReplyDelay holds each CBS reply back. StrayReply, "accepted" or "refused": such a reply
// to some other request is sent before each CBS reply, at once.
// Namespace is the host name that a connection must be opened for and that the CBS audience must name. Certificate: connections use TLS with it.
// FragmentSize: the most payload that one transfer frame carries.
// FeedPath and FeedEvery: append an event to that partition at that interval. Repeat: every partition
// delivers this encoded event for as long as there is credit.
// RefuseSenders: a sending link to the hub is answered, then refused at once, as for an identity without
// the right.
// UnaskedAtAttach: a receiving link gets its partition's next event as soon as it is attached, without any
// credit. The partition has to hold one.
// ExtraAfterGrant: each grant of credit brings one event more than it allows.
internal sealed record FakePeerOptions
{
    public string Namespace { get; init; } = "fake.example";
    public TimeSpan? ValidityCap { get; init; }
    public string? FeedPath { get; init; }
    public TimeSpan FeedEvery { get; init; } = TimeSpan.FromMilliseconds(100);
    public int FragmentSize { get; init; } = 16 * 1024;
    public TimeSpan? CbsReplyDelay { get; init; }
    public string? StrayReply { get; init; }
    public bool CloseOnExpiry { get; init; }
    public bool CloseWithoutError { get; init; }
    public bool IgnoreExpiry { get; init; }
    public string? ErrorText { get; init; }
    public int? RefuseTokensAfter { get; init; }
    public byte[]? Repeat { get; init; }
    public bool ExtraAfterGrant { get; init; }
    public bool RefuseSenders { get; init; }
    public bool UnaskedAtAttach { get; init; }
    public X509Certificate2? Certificate { get; init; }
}

internal sealed record PutTokenSeen(DateTimeOffset At, string? Type, string? Audience, string? Token)
{
    public string? Refusal { get; init; }
}

// A fake AMQP 1.0 peer on loopback that plays an Event Hubs namespace closely enough for the
// tools' tests: SASL, sessions, CBS put-token, partition receivers with selector filter, epoch
// and credit, and frames encoded with Microsoft.Azure.Amqp's framing classes. A partition holds
// messages already encoded, and they are delivered as they are, with the sequence numbers they were given.
internal sealed partial class FakePeer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, List<byte[]>> _partitions = new(StringComparer.Ordinal);
    private readonly List<PeerConnection> _connections = [];
    private readonly Lock _lock = new();
    private readonly Task _accept;
    private readonly Task _feed;

    public FakePeer(FakePeerOptions? options = null)
    {
        Options = options ?? new FakePeerOptions();
        _listener.Start();
        _accept = AcceptAsync();
        _feed = Options.FeedPath is { } path ? FeedAsync(path) : Task.CompletedTask;
    }

    // A certificate for the peer, valid for a day. pemFile gets it without its key, for a client to trust.
    internal static X509Certificate2 SelfSigned(string name, string pemFile)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        X509Certificate2 made = request.CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
        File.WriteAllText(pemFile, made.ExportCertificatePem());
        if (!OperatingSystem.IsWindows())
        {
            return made;
        }

        // A server's key on Windows has to be in a key store, which this import puts it in.
        using (made)
        {
            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        }
    }

    private async Task FeedAsync(string path)
    {
        using var timer = new PeriodicTimer(Options.FeedEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                Enqueue(path, [Messages.Event(Partition(path).Count)]);
            }
        }
        catch (OperationCanceledException)
        {
            // The peer is stopping.
        }
    }

    // The modelled CBS contract: a refusal, or null and the token's own expiry.
    internal static string? CheckToken(
        PutTokenSeen seen,
        DateTimeOffset? expiration,
        string ns,
        out DateTimeOffset validUntil
    )
    {
        validUntil = expiration ?? DateTimeOffset.MinValue;
        if (seen.Audience is not { } audience || !audience.StartsWith("amqp://" + ns + "/", StringComparison.Ordinal))
        {
            return "the audience is not amqp://NAMESPACE/HUB";
        }

        if (seen.Type == SasTokenSource.TokenType)
        {
            Match m = SasToken().Match(seen.Token ?? "");
            if (!m.Success || m.Groups["sr"].Value != WebUtility.UrlEncode(audience))
            {
                return "the SAS token is not signed for this audience";
            }

            validUntil = DateTimeOffset.FromUnixTimeSeconds(
                long.Parse(m.Groups["se"].Value, CultureInfo.InvariantCulture)
            );
        }
        else if (seen.Type != "jwt")
        {
            return "unsupported token type";
        }

        return validUntil <= seen.At ? "the token has expired" : null;
    }

    [GeneratedRegex(@"^SharedAccessSignature sr=(?<sr>[^&]+)&sig=[^&]+&se=(?<se>\d+)&skn=[^&]+$")]
    private static partial Regex SasToken();

    public FakePeerOptions Options { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Endpoint Endpoint => new(Options.Namespace, "127.0.0.1", Port, Options.Certificate is not null);

    public ConcurrentQueue<PutTokenSeen> PutTokens { get; } = new();

    // The SASL mechanism that each connection chose. It tells the two libraries apart.
    public ConcurrentQueue<string> Chosen { get; } = new();

    // Every message a client sent to a hub address (not $cbs), as it arrived.
    public ConcurrentQueue<(string Address, uint Format, byte[] Message)> Sent { get; } = new();

    internal void OnSent(string address, uint format, byte[] message) => Sent.Enqueue((address, format, message));

    // Set when a put-token arrives, so a test can wait for one without sleeping.
    public event Action<PutTokenSeen>? TokenArrived;

    public void Enqueue(string entityPath, IEnumerable<byte[]> messages)
    {
        List<byte[]> queue = _partitions.GetOrAdd(entityPath, _ => []);
        lock (queue)
        {
            queue.AddRange(messages);
        }

        foreach (PeerConnection c in Connections())
        {
            c.Pump();
        }
    }

    internal List<byte[]> Partition(string entityPath) => _partitions.GetOrAdd(entityPath, _ => []);

    internal PeerConnection[] Connections()
    {
        lock (_lock)
        {
            return [.. _connections];
        }
    }

    internal void OnPutToken(PutTokenSeen seen)
    {
        PutTokens.Enqueue(seen);
        TokenArrived?.Invoke(seen);
    }

    // Detaches every older receiver on the address with a lower epoch or the same, as Event Hubs does when a
    // receiver with a higher epoch attaches. Returns false if the newcomer's epoch is lower.
    internal bool Takeover(string address, long epoch, PeerLink newcomer)
    {
        foreach (PeerConnection c in Connections())
        {
            foreach (PeerLink old in c.ReceiversOn(address))
            {
                if (old == newcomer)
                {
                    continue;
                }

                if ((old.Epoch ?? long.MinValue) > epoch)
                {
                    return false;
                }

                c.DetachWithError(
                    old,
                    AmqpErrorCode.Stolen.Value,
                    "New receiver with higher epoch of '"
                        + epoch.ToString(CultureInfo.InvariantCulture)
                        + "' is created"
                );
            }
        }

        return true;
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) // containment boundary: the accept loop ends with the listener
            {
                return;
            }

            var connection = new PeerConnection(this, client);
            lock (_lock)
            {
                _connections.Add(connection);
            }

            _ = connection.RunAsync(_stop.Token);
        }
    }

    // Start position from the selector filter: from or after a sequence number, or the start of the partition.
    internal static int StartIndex(string? filter)
    {
        if (filter is null || filter.Contains("> '-1'", StringComparison.Ordinal))
        {
            return 0;
        }

        Match m = SequenceFilter().Match(filter);
        return m.Success
            ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) + (m.Groups[1].Value == ">" ? 1 : 0)
            : 0;
    }

    [GeneratedRegex(@"x-opt-sequence-number (>=?) '(\d+)'")]
    private static partial Regex SequenceFilter();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (PeerConnection c in Connections())
        {
            c.Dispose();
        }

        await _accept;
        await _feed;
        _stop.Dispose();
    }

    // Encodes a message for the CBS reply with Microsoft.Azure.Amqp.
    internal static byte[] Encode(AmqpMessage message) => message.GetPayload().SelectMany(s => s.ToArray()).ToArray();

    internal static AmqpMessage Decode(byte[] payload) =>
        AmqpMessage.CreateAmqpStreamMessage(new BufferListStream([new ArraySegment<byte>(payload)]));

    internal static Multiple<AmqpSymbol> Mechanisms =>
        new([new AmqpSymbol("MSSBCBS"), new AmqpSymbol(SaslAnonymousHandler.Name)]);
}
