using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: this class or the test does it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>How a <see cref="FakeHub"/> greets a client.</summary>
internal sealed record FakeGreeting
{
    /// <summary>What it says to the login.</summary>
    public SaslCode Login { get; init; } = SaslCode.Ok;

    /// <summary>A condition that it puts into its greeting, or null.</summary>
    public string? OpenError { get; init; }

    /// <summary>So often it wants to hear from the client, in milliseconds.</summary>
    public uint IdleTimeOut { get; init; } = 120_000;

    /// <summary>It stops before this step, and says nothing more by itself.</summary>
    public FakeStep StopsBefore { get; init; } = FakeStep.Never;
}

/// <summary>The steps of a greeting.</summary>
internal enum FakeStep
{
    /// <summary>The answer to the first eight bytes, which ask for a login.</summary>
    Login,

    /// <summary>What it says to the login.</summary>
    Outcome,

    /// <summary>The answer to the next eight bytes, which ask for AMQP.</summary>
    Header,

    /// <summary>Its own opening.</summary>
    Open,

    /// <summary>It goes through all of them.</summary>
    Never,
}

/// <summary>
/// A hub for one connection on this machine, without encryption. It is built on the library that Spruit uses. So a mistake that both make in
/// the same way would not show here.
/// </summary>
internal sealed class FakeHub : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly FakeGreeting _greeting;
    private readonly NetworkStream _served;
    private readonly Channel<Performative?> _frames = Channel.CreateUnbounded<Performative?>();
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _writes = new(1);
    private Task _running = Task.CompletedTask;

    /// <summary>What it would have sent during a silence. Null if it is not silent.</summary>
    private List<byte[]>? _heldBack;

    private FakeHub(FakeGreeting greeting, NetworkStream client, NetworkStream served)
    {
        _greeting = greeting;
        Client = client;
        _served = served;
    }

    /// <summary>The client's end of the connection. Whoever is tested closes it.</summary>
    public Stream Client { get; }

    /// <summary>How the client wanted to log in.</summary>
    public string? Mechanism { get; private set; }

    /// <summary>What the client said in its greeting.</summary>
    public Open? Greeting { get; private set; }

    /// <summary>Serves the links for tokens. Null if it only notes what comes.</summary>
    public FakeTokenDesk? Desk { get; init; }

    /// <summary>Serves the receiver's session. Null if there is no partition.</summary>
    public FakePartition? Partition { get; init; }

    /// <summary>Fires when the test is over.</summary>
    public CancellationToken IsOver => _stop.Token;

    /// <summary>Whether it answers a close.</summary>
    public bool AnswersClose { get; set; } = true;

    /// <summary>Ends when it has come to the step before which it stops, or through all of them.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Ends when the client has closed the connection over TCP.</summary>
    public Task Closed => _closed.Task;

    public static async Task<FakeHub> StartAsync(
        FakeGreeting? greeting = null,
        FakeTokenDesk? desk = null,
        FakePartition? partition = null
    )
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
#pragma warning disable CA2000, IDISP001, IDISP004 // The streams own the sockets, and the hub or whoever is tested closes the streams.
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndpoint);
        Socket served = await listener.AcceptSocketAsync();
        while (!Equals(served.RemoteEndPoint, client.LocalEndPoint))
        {
            // Another program on the machine was faster.
            served.Dispose();
            served = await listener.AcceptSocketAsync();
        }
        FakeHub hub = new(
            greeting ?? new FakeGreeting(),
            new NetworkStream(client, ownsSocket: true),
            new NetworkStream(served, ownsSocket: true)
        )
        {
            Desk = desk,
            Partition = partition,
        };
#pragma warning restore CA2000, IDISP001, IDISP004
        hub._running = hub.RunAsync();
        return hub;
    }

    /// <summary>The next frame after the greeting. Null for a sign of life.</summary>
    public async Task<Performative?> NextAsync(CancellationToken stop) => await _frames.Reader.ReadAsync(stop);

    /// <summary>Ends the connection with a condition, or without one.</summary>
    public Task CloseAsync(string? condition) =>
        SendAsync(
            FrameType.Amqp,
            new Close { Error = condition is null ? null : new Error { Condition = condition, Description = "a text" } }
        );

    /// <summary>Hangs up without a word, but goes on reading. So <see cref="Closed"/> shows when the client has hung up too.</summary>
    public void StopSending() => _served.Socket.Shutdown(SocketShutdown.Send);

    /// <summary>Hangs up without a word.</summary>
    public void HangUp() => _served.Socket.Shutdown(SocketShutdown.Both);

    /// <summary>Sends a frame on the first channel.</summary>
    public Task SendAsync(Performative command) => SendAsync(FrameType.Amqp, command);

    public async Task SendAsync(byte[] bytes)
    {
        await _writes.WaitAsync(_stop.Token);
        try
        {
            if (_heldBack is not null)
            {
                _heldBack.Add(bytes);
                return;
            }
            await _served.WriteAsync(bytes, _stop.Token);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>From now on it holds back what it would send. It goes on reading.</summary>
    public async Task FallSilentAsync()
    {
        await _writes.WaitAsync(_stop.Token);
        _heldBack ??= [];
        _writes.Release();
    }

    /// <summary>Sends what it has held back, in order, and is silent no more.</summary>
    public async Task ResumeAsync()
    {
        await _writes.WaitAsync(_stop.Token);
        try
        {
            foreach (byte[] bytes in _heldBack ?? [])
            {
                await _served.WriteAsync(bytes, _stop.Token);
            }
            _heldBack = null;
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Sends a frame on a channel, with a part of a message behind it.</summary>
    public Task SendAsync(ushort channel, Performative command, byte[]? payload = null) =>
        SendAsync(Encode(FrameType.Amqp, command, channel, payload));

    private Task SendAsync(FrameType type, Performative command) => SendAsync(Encode(type, command));

    /// <summary>A frame, on the first channel if none is given.</summary>
    public static byte[] Encode(FrameType type, Performative command, ushort channel = 0, byte[]? payload = null)
    {
        payload ??= [];
        using ByteBuffer frame = Frame.EncodeCommand(type, channel, command, payload.Length);
        return [.. frame.Buffer.AsSpan(frame.Offset, frame.Length), .. payload];
    }

    private async Task RunAsync()
    {
        try
        {
            await GreetAsync();
            _reached.TrySetResult();
            while (await ReadFrameAsync() is { } frame)
            {
                if (
                    (Partition is not null && await Partition.ServesAsync(this, frame))
                    || (Desk is not null && await Desk.ServesAsync(this, frame))
                )
                {
                    continue;
                }
                await _frames.Writer.WriteAsync(frame.Command, _stop.Token);
                if (frame.Command is Close && AnswersClose)
                {
                    await CloseAsync(null);
                }
            }
            _closed.TrySetResult();
        }
        catch (IOException)
        {
            _closed.TrySetResult();
        }
        catch (OperationCanceledException)
        {
            // The test is over.
        }
    }

    private async Task GreetAsync()
    {
        byte[] header = new byte[8];
        await _served.ReadExactlyAsync(header, _stop.Token);
        if (_greeting.StopsBefore is FakeStep.Login)
        {
            return;
        }
        await SendAsync(header);
        await SendAsync(
            FrameType.Sasl,
            new SaslMechanisms { SaslServerMechanisms = new Multiple<AmqpSymbol>(["MSSBCBS", "ANONYMOUS"]) }
        );
        Mechanism = ((await ReadFrameAsync())?.Command as SaslInit)?.Mechanism.Value;
        if (_greeting.StopsBefore is FakeStep.Outcome)
        {
            return;
        }
        await SendAsync(FrameType.Sasl, new SaslOutcome { OutcomeCode = _greeting.Login });
        if (_greeting.Login is not SaslCode.Ok)
        {
            return;
        }
        await _served.ReadExactlyAsync(header, _stop.Token);
        if (_greeting.StopsBefore is FakeStep.Header)
        {
            return;
        }
        await SendAsync(header);
        Greeting = (await ReadFrameAsync())?.Command as Open;
        if (_greeting.StopsBefore is FakeStep.Open)
        {
            return;
        }
        Open open = new()
        {
            ContainerId = "fake",
            MaxFrameSize = 64 * 1024,
            ChannelMax = 255,
            // The library puts half of this into the frame.
            IdleTimeOut = _greeting.IdleTimeOut * 2,
        };
        if (_greeting.OpenError is { } condition)
        {
            open.Properties = new Fields
            {
                {
                    "com.microsoft:open-error",
                    new Error { Condition = condition }
                },
            };
        }
        await SendAsync(FrameType.Amqp, open);
    }

    /// <summary>The next frame, or null if the client has closed.</summary>
    private async Task<Frame?> ReadFrameAsync()
    {
        byte[] size = new byte[4];
        if (await _served.ReadAtLeastAsync(size, size.Length, throwOnEndOfStream: false, _stop.Token) < size.Length)
        {
            return null;
        }
        byte[] whole = new byte[BinaryPrimitives.ReadInt32BigEndian(size)];
        size.CopyTo(whole, 0);
        await _served.ReadExactlyAsync(whole.AsMemory(size.Length), _stop.Token);
#pragma warning disable CA2000, IDISP004 // Its buffer is an array of its own.
        Frame frame = new();
        frame.Decode(new ByteBuffer(whole, 0, whole.Length));
#pragma warning restore CA2000, IDISP004
        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _running;
        await Client.DisposeAsync();
        await _served.DisposeAsync();
        _writes.Dispose();
        _stop.Dispose();
    }
}
