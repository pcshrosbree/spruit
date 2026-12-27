using System.Net.Security;
using System.Net.Sockets;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;

namespace Spruit.Spikes.Amqp.Peer;

internal sealed class PeerLink
{
    public required ushort Channel { get; init; }
    public required uint Handle { get; init; }
    public required bool ClientReceives { get; init; }
    public required string Address { get; init; }
    public long? Epoch { get; set; }
    public int NextIndex { get; set; }
    public uint DeliveryCount { get; set; }
    public long Credit { get; set; }
    public bool Granted { get; set; }
    public uint ClientDeliveryCount { get; set; }
    public long ClientCredit { get; set; }
    public MemoryStream? Pending { get; set; }
    public uint PendingId { get; set; }
    public uint PendingFormat { get; set; }
    public bool PendingSettled { get; set; }
    public bool Detached { get; set; }
}

internal sealed class PeerSession
{
    public uint ClientNextOutgoing { get; set; }
    public uint Received { get; set; }
    public uint NextTransferId { get; set; }
    public uint NextDeliveryId { get; set; }

    // The client takes transfers with an id below this: its next incoming id plus its window.
    public long WindowEnd { get; set; }
}

// One client connection to the fake peer. State and writes share one lock, so a message's
// transfer frames are never interleaved with another's.
internal sealed class PeerConnection(FakePeer peer, TcpClient client) : IDisposable
{
    private Stream _stream = client.GetStream();
    private readonly Lock _lock = new();
    private readonly Dictionary<(ushort, uint), PeerLink> _links = [];
    private readonly Dictionary<ushort, PeerSession> _sessions = [];
    private DateTimeOffset _tokenValidUntil = DateTimeOffset.MinValue;
    private bool _closed;
    private bool _closeSent;

    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            if (peer.Options.Certificate is { } certificate)
            {
                var tls = new SslStream(_stream);
                await tls.AuthenticateAsServerAsync(certificate);
                _stream = tls;
            }

            await HandshakeAsync(stop);
            using var expiry = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            Task watcher = WatchExpiryAsync(expiry, stop);
            while (await ReadFrameAsync(stop) is { } frame)
            {
                if (!Handle(frame))
                {
                    break;
                }
            }

            expiry.Dispose();
            await watcher;
        }
        catch (Exception) // containment boundary: a connection's loop ends when its socket does
        { }
        finally
        {
            Dispose();
        }
    }

    private async Task<byte[]?> ReadExactAsync(int n, CancellationToken stop)
    {
        byte[] b = new byte[n];
        int got = 0;
        while (got < n)
        {
            int r = await _stream.ReadAsync(b.AsMemory(got, n - got), stop);
            if (r == 0)
            {
                return null;
            }

            got += r;
        }

        return b;
    }

    private async Task HandshakeAsync(CancellationToken stop)
    {
        byte[] header = await ReadExactAsync(8, stop) ?? throw new IOException("closed in the header");
        _stream.Write(header);
        if (header[4] != 3)
        {
            return; // no SASL
        }

        Write(FrameType.Sasl, 0, new SaslMechanisms { SaslServerMechanisms = FakePeer.Mechanisms });
        Frame init = await ReadFrameAsync(stop) ?? throw new IOException("closed in SASL");
        if (init.Command is not SaslInit sasl)
        {
            throw new IOException("expected sasl-init");
        }

        peer.Chosen.Enqueue(sasl.Mechanism.Value);

        Write(FrameType.Sasl, 0, new SaslOutcome { OutcomeCode = SaslCode.Ok });
        byte[] amqp = await ReadExactAsync(8, stop) ?? throw new IOException("closed after SASL");
        _stream.Write(amqp);
    }

    private async Task<Frame?> ReadFrameAsync(CancellationToken stop)
    {
        while (true)
        {
            byte[]? size = await ReadExactAsync(4, stop);
            if (size is null)
            {
                return null;
            }

            int n = (size[0] << 24) | (size[1] << 16) | (size[2] << 8) | size[3];
            byte[]? rest = await ReadExactAsync(n - 4, stop);
            if (rest is null)
            {
                return null;
            }

            if (n == 8)
            {
                continue; // an empty frame: a heartbeat
            }

            byte[] all = [.. size, .. rest];
            var frame = new Frame();
            frame.Decode(new ByteBuffer(all, 0, all.Length));
            return frame;
        }
    }

    private void Write(FrameType type, ushort channel, Performative command, ReadOnlySpan<byte> payload = default)
    {
        lock (_lock)
        {
            ByteBuffer buffer = Frame.EncodeCommand(type, channel, command, payload.Length);
            _stream.Write(buffer.Buffer, buffer.Offset, buffer.Length);
            if (!payload.IsEmpty)
            {
                _stream.Write(payload);
            }
        }
    }

    private bool Handle(Frame frame)
    {
        ushort ch = frame.Channel;
        lock (_lock)
        {
            switch (frame.Command)
            {
                case Open open:
                    if (open.HostName != peer.Options.Namespace)
                    {
                        return false; // no such namespace here
                    }

                    Write(
                        FrameType.Amqp,
                        0,
                        new Open
                        {
                            ContainerId = "fake-peer",
                            MaxFrameSize = 65536,
                            ChannelMax = 255,
                        }
                    );
                    break;
                case Begin b:
                    _sessions[ch] = new PeerSession
                    {
                        ClientNextOutgoing = b.NextOutgoingId ?? 0,
                        WindowEnd = b.IncomingWindow ?? 0,
                    };
                    Write(
                        FrameType.Amqp,
                        ch,
                        new Begin
                        {
                            RemoteChannel = ch,
                            NextOutgoingId = 0,
                            IncomingWindow = 100_000,
                            OutgoingWindow = 100_000,
                            HandleMax = 255,
                        }
                    );
                    break;
                case Attach a:
                    OnAttach(ch, a);
                    break;
                case Flow f:
                    OnFlow(ch, f);
                    break;
                case Transfer t:
                    OnTransfer(ch, t, frame.Payload);
                    break;
                case Detach d:
                    // A detach that answers the peer's own (a takeover, an expiry) needs no reply:
                    // a second detach for the handle would be a protocol error.
                    if (_links.Remove((ch, d.Handle ?? 0), out PeerLink? gone) && !gone.Detached)
                    {
                        Write(FrameType.Amqp, ch, new Detach { Handle = d.Handle, Closed = true });
                    }

                    break;
                case End:
                    Write(FrameType.Amqp, ch, new End());
                    break;
                case Close:
                    if (!_closeSent)
                    {
                        Write(FrameType.Amqp, 0, new Close());
                    }

                    return false;
            }
        }

        return true;
    }

    // A flow opens the session's window, and with a handle sets that link's credit. A wider window
    // may let any link of the session go on.
    private void OnFlow(ushort ch, Flow f)
    {
        _sessions[ch].WindowEnd = (long)(f.NextIncomingId ?? 0) + (f.IncomingWindow ?? 0);
        if (f.Handle is { } h && _links.TryGetValue((ch, h), out PeerLink? link))
        {
            link.Granted = f.LinkCredit > 0;
            link.Credit = (long)(f.DeliveryCount ?? link.DeliveryCount) + (f.LinkCredit ?? 0) - link.DeliveryCount;
        }

        foreach (PeerLink l in _links.Values.Where(l => l.Channel == ch).ToList())
        {
            Pump(l);
        }
    }

    private Flow SessionFlow(ushort ch)
    {
        PeerSession s = _sessions[ch];
        return new Flow
        {
            NextIncomingId = s.ClientNextOutgoing + s.Received,
            IncomingWindow = 100_000,
            NextOutgoingId = s.NextTransferId,
            OutgoingWindow = 100_000,
        };
    }

    private void OnAttach(ushort ch, Attach a)
    {
        bool clientReceives = a.Role == true;
        string address = (clientReceives ? (a.Source as Source)?.Address : (a.Target as Target)?.Address)?.ToString()
            ?? "";
        var link = new PeerLink
        {
            Channel = ch,
            Handle = a.Handle ?? 0,
            ClientReceives = clientReceives,
            Address = address,
        };
        _links[(ch, link.Handle)] = link;
        var reply = new Attach
        {
            LinkName = a.LinkName,
            Handle = a.Handle,
            Role = !clientReceives,
            SndSettleMode = a.SndSettleMode,
            RcvSettleMode = a.RcvSettleMode,
            Source = a.Source,
            Target = a.Target,
            InitialDeliveryCount = clientReceives ? 0u : null,
        };
        Write(FrameType.Amqp, ch, reply);
        if (!clientReceives)
        {
            link.ClientDeliveryCount = a.InitialDeliveryCount ?? 0;
            if (address != "$cbs" && (peer.Options.RefuseSenders || DateTimeOffset.UtcNow > _tokenValidUntil))
            {
                DetachWithError(link, AmqpErrorCode.UnauthorizedAccess.Value, "no valid token for this connection");
                return;
            }

            link.ClientCredit = 100;
            GrantClient(link);
            return;
        }

        if (address == "$cbs")
        {
            return;
        }

        if (DateTimeOffset.UtcNow > _tokenValidUntil)
        {
            DetachWithError(link, AmqpErrorCode.UnauthorizedAccess.Value, "no valid token for this connection");
            return;
        }

        string? filter =
            (
                (a.Source as Source)?.FilterSet?[EventHubsLink.SelectorFilterName]
                as Microsoft.Azure.Amqp.Encoding.DescribedType
            )?.Value as string;
        link.NextIndex = FakePeer.StartIndex(filter);
        if (a.Properties is { } props && props.TryGetValue(EventHubsLink.EpochProperty, out long epoch))
        {
            link.Epoch = epoch;
            if (!peer.Takeover(address, epoch, link))
            {
                DetachWithError(link, AmqpErrorCode.Stolen.Value, "a receiver with a higher epoch exists");
            }
        }

        if (peer.Options.UnaskedAtAttach)
        {
            SendMessage(link, peer.Partition(address)[link.NextIndex++]);
            link.DeliveryCount++;
        }
    }

    private void GrantClient(PeerLink link)
    {
        Flow flow = SessionFlow(link.Channel);
        flow.Handle = link.Handle;
        flow.DeliveryCount = link.ClientDeliveryCount;
        flow.LinkCredit = (uint)link.ClientCredit;
        Write(FrameType.Amqp, link.Channel, flow);
    }

    internal IEnumerable<PeerLink> ReceiversOn(string address)
    {
        lock (_lock)
        {
            return _closed
                ? []
                : _links.Values.Where(l => l.ClientReceives && !l.Detached && l.Address == address).ToList();
        }
    }

    private Error Error(string condition, string description) =>
        new() { Condition = condition, Description = peer.Options.ErrorText ?? description };

    internal void DetachWithError(PeerLink link, string condition, string description)
    {
        lock (_lock)
        {
            link.Detached = true;
            Error error = Error(condition, description);
            try
            {
                Write(
                    FrameType.Amqp,
                    link.Channel,
                    new Detach
                    {
                        Handle = link.Handle,
                        Closed = true,
                        Error = error,
                    }
                );
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The link's client has gone; there is no one to tell.
            }
        }
    }

    // Delivers the partition's next messages while the link has credit.
    internal void Pump(PeerLink link)
    {
        lock (_lock)
        {
            if (link.Detached || !link.ClientReceives || link.Address == "$cbs")
            {
                return;
            }

            List<byte[]> queue = peer.Partition(link.Address);
            while (link.Credit > (peer.Options.ExtraAfterGrant && link.Granted ? -1 : 0))
            {
                byte[] next;
                lock (queue)
                {
                    if (peer.Options.Repeat is null && link.NextIndex >= queue.Count)
                    {
                        return;
                    }

                    next = peer.Options.Repeat ?? queue[link.NextIndex];
                }

                PeerSession s = _sessions[link.Channel];
                int frames = Math.Max(1, (next.Length + FrameSize - 1) / FrameSize);
                if (s.NextTransferId + frames > s.WindowEnd)
                {
                    return; // the client's next flow goes on
                }

                SendMessage(link, next);
                link.NextIndex++;
                link.DeliveryCount++;
                link.Credit--;
            }
        }
    }

    public void Pump()
    {
        try
        {
            lock (_lock)
            {
                foreach (PeerLink l in _links.Values.ToList())
                {
                    Pump(l);
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The client has gone; nothing to deliver to.
        }
    }

    private int FrameSize => Math.Max(1, peer.Options.FragmentSize);

    private void SendMessage(PeerLink link, byte[] payload)
    {
        PeerSession s = _sessions[link.Channel];
        uint deliveryId = s.NextDeliveryId++;
        int size = FrameSize;
        for (int at = 0; at < payload.Length || at == 0; at += size)
        {
            int n = Math.Min(size, payload.Length - at);
            bool last = at + n >= payload.Length;
            var t = new Transfer { Handle = link.Handle, More = !last };
            if (at == 0)
            {
                t.DeliveryId = deliveryId;
                t.DeliveryTag = new ArraySegment<byte>(BitConverter.GetBytes(deliveryId));
                t.MessageFormat = 0;
                t.Settled = true;
            }

            Write(FrameType.Amqp, link.Channel, t, payload.AsSpan(at, n));
            s.NextTransferId++;
            if (last)
            {
                break;
            }
        }
    }

    private void OnTransfer(ushort ch, Transfer t, ArraySegment<byte> payload)
    {
        PeerLink link = _links[(ch, t.Handle ?? 0)];
        _sessions[ch].Received++;
        if (t.DeliveryId is { } id)
        {
            link.Pending = new MemoryStream();
            link.PendingId = id;
            link.PendingFormat = t.MessageFormat ?? 0;
            link.PendingSettled = t.Settled ?? false;
        }

        link.Pending!.Write(payload); // a delivery's first transfer carries its id (above)
        if (t.More == true)
        {
            return;
        }

        byte[] message = link.Pending.ToArray();
        link.Pending = null;
        link.ClientDeliveryCount++;
        link.ClientCredit--;
        if (link.Address == "$cbs")
        {
            OnPutToken(ch, message);
        }
        else
        {
            peer.OnSent(link.Address, link.PendingFormat, message);
        }

        if (!link.PendingSettled)
        {
            var disposition = new Disposition
            {
                Role = true,
                First = link.PendingId,
                Settled = true,
                State = new Accepted(),
            };
            Write(FrameType.Amqp, ch, disposition);
        }

        if (link.ClientCredit < 10)
        {
            link.ClientCredit = 100;
            GrantClient(link);
        }
    }

    // The modelled CBS contract: the audience must begin with
    // amqp://NAMESPACE/, whatever the hub; the token type sastoken or jwt; a SAS token made out for that audience
    // (sr) and not yet expired (se). An accepted token is valid until its own expiry: se for SAS,
    // the request's expiration otherwise, cut short by ValidityCap when a test sets it. A refused
    // request leaves the earlier validity as it was.
    private void OnPutToken(ushort ch, byte[] request)
    {
        using AmqpMessage req = FakePeer.Decode(request);
        var props = req.ApplicationProperties.Map;
        var seen = new PutTokenSeen(
            DateTimeOffset.UtcNow,
            props["type"] as string,
            props["name"] as string,
            req.ValueBody?.Value as string
        );
        DateTimeOffset? expiration = props["expiration"] is DateTime e
            ? new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc))
            : null;
        string? refusal = FakePeer.CheckToken(seen, expiration, peer.Options.Namespace, out DateTimeOffset validUntil);
        if (peer.Options.RefuseTokensAfter is { } most && peer.PutTokens.Count >= most)
        {
            refusal ??= "no more tokens are accepted";
        }

        if (refusal is null)
        {
            _tokenValidUntil =
                peer.Options.ValidityCap is { } cap && seen.At + cap < validUntil ? seen.At + cap : validUntil;
        }

        PeerLink replyLink = _links.Values.First(l => l.Channel == ch && l.ClientReceives && l.Address == "$cbs");
        if (peer.Options.StrayReply is { } stray)
        {
            string? other = stray == "accepted" ? null : "the token of another request";
            SendMessage(replyLink, Reply(Guid.NewGuid().ToString("N"), other));
        }

        byte[] encoded = Reply(req.Properties.MessageId, refusal);
        peer.OnPutToken(seen with { Refusal = refusal });
        if (peer.Options.CbsReplyDelay is { } delay)
        {
            _ = ReplyLaterAsync(replyLink, encoded, delay);
        }
        else
        {
            SendMessage(replyLink, encoded);
        }
    }

    private byte[] Reply(MessageId request, string? refusal)
    {
        string text = peer.Options.ErrorText ?? refusal ?? "Accepted";
        using AmqpMessage reply = AmqpMessage.Create(new AmqpValue { Value = text });
        reply.Properties.CorrelationId = request;
        reply.ApplicationProperties.Map["status-code"] = refusal is null ? 202 : 401;
        reply.ApplicationProperties.Map["status-description"] = text;
        return FakePeer.Encode(reply);
    }

    private async Task ReplyLaterAsync(PeerLink link, byte[] reply, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay);
            lock (_lock)
            {
                SendMessage(link, reply);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The client has gone.
        }
    }

    private async Task WatchExpiryAsync(PeriodicTimer timer, CancellationToken stop)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                lock (_lock)
                {
                    // Looked at under the lock: a token that arrives while this waits for it is a valid one.
                    if (peer.Options.IgnoreExpiry || DateTimeOffset.UtcNow <= _tokenValidUntil)
                    {
                        continue;
                    }

                    if (peer.Options.CloseOnExpiry)
                    {
                        // Only a connection that had been given a token is closed, and once.
                        if (!_closeSent && _tokenValidUntil != DateTimeOffset.MinValue)
                        {
                            _closeSent = true;
                            Error? error = peer.Options.CloseWithoutError
                                ? null
                                : Error(AmqpErrorCode.ConnectionForced.Value, "the token has expired");
                            Write(FrameType.Amqp, 0, new Close { Error = error });
                        }

                        continue;
                    }

                    foreach (PeerLink l in _links.Values.Where(l => !l.Detached && l.Address != "$cbs").ToList())
                    {
                        DetachWithError(l, AmqpErrorCode.UnauthorizedAccess.Value, "the token has expired");
                    }
                }
            }
        }
        catch (Exception) // containment boundary: the watcher ends with its connection
        { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _closed = true;
        }

        client.Dispose();
    }
}
