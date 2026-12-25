using System.Net;
using System.Net.Sockets;

namespace Spruit.Spikes.Amqp.Memory;

// A pass-through on loopback for one connection, with three ways of failing. TLS passes through it
// end to end. Each failure is one call, and returns what the socket said, or null if it worked.
internal sealed class Relay : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _endDown = new();
    private readonly SemaphoreSlim _passing = new(1, 1);
    private readonly TaskCompletionSource<SocketError?> _downEnded = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly Task _run;
    private Socket? _client;
    private Socket? _hub;
    private bool _silent;
    private bool _endedClient;
    private int _connections;
    private long _passed;
    private long _passedWhenSilent;

    public Relay(string host, int port)
    {
        _listener.Start();
        _run = RunAsync(host, port);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    // Bytes passed on, in either direction, since Silence.
    public long PassedWhenSilent => Interlocked.Read(ref _passedWhenSilent);

    // Bytes passed on in all, and connections taken: the proof that the receiver came through here.
    public long Passed => Interlocked.Read(ref _passed);

    public int Connections => Volatile.Read(ref _connections);

    // Whether the relay has ended or closed the receiver's side of the connection.
    public bool EndedClient => Volatile.Read(ref _endedClient);

    private async Task RunAsync(string host, int port)
    {
        try
        {
            _client = await _listener.AcceptSocketAsync(_stop.Token);
            Interlocked.Increment(ref _connections);
            _hub = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await _hub.ConnectAsync(host, port, _stop.Token);
            await Task.WhenAll(UpAsync(_client, _hub), DownAsync(_hub, _client));
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The relay was cut or stopped.
        }
    }

    private async Task UpAsync(Socket from, Socket to)
    {
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = await from.ReceiveAsync(buffer, _stop.Token)) > 0)
        {
            await PassAsync(to, buffer.AsMemory(0, n));
        }

        await EndClientAsync(from.Close); // the client has ended its side, and nothing that it sent is unread
    }

    // The hub's bytes, until End: then what was read is passed on, and the sending side ends.
    private async Task DownAsync(Socket from, Socket to)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _endDown.Token);
        byte[] buffer = new byte[64 * 1024];
        SocketError? error = null;
        try
        {
            int n;
            while ((n = await from.ReceiveAsync(buffer, either.Token)) > 0)
            {
                await PassAsync(to, buffer.AsMemory(0, n));
            }
        }
        catch (OperationCanceledException) when (_endDown.IsCancellationRequested)
        {
            // End was called.
        }

        try
        {
            await EndClientAsync(() => to.Shutdown(SocketShutdown.Send));
        }
        catch (SocketException e)
        {
            error = e.SocketErrorCode;
        }

        _downEnded.TrySetResult(error);
    }

    // Ends the client's side, but not while the relay is silent: then the client has to face an open
    // connection, whatever the hub does.
    private async Task EndClientAsync(Action end)
    {
        await _passing.WaitAsync(_stop.Token);
        try
        {
            if (!_silent)
            {
                Volatile.Write(ref _endedClient, true);
                end();
            }
        }
        finally
        {
            _passing.Release();
        }
    }

    private async Task PassAsync(Socket to, ReadOnlyMemory<byte> bytes)
    {
        await _passing.WaitAsync(_stop.Token);
        try
        {
            if (_silent)
            {
                return; // held back for good
            }

            while (!bytes.IsEmpty)
            {
                int sent = await to.SendAsync(bytes, _stop.Token);
                bytes = bytes[sent..];
                Interlocked.Add(ref _passed, sent);
                if (_silent)
                {
                    // Counted where bytes leave, so that a fault in holding back shows in the record.
                    Interlocked.Add(ref _passedWhenSilent, sent);
                }
            }
        }
        finally
        {
            _passing.Release();
        }
    }

    // Resets the client's connection, as a failed network does.
    public string? Reset()
    {
        try
        {
            _client!.LingerState = new LingerOption(true, 0); // a receiver has come through by now
            _client.Close();
            _hub!.Close();
            return null;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            return Name(e);
        }
    }

    // Passes on what the relay holds, then ends its sending side: the client sees an ordinary end.
    public async Task<string?> EndAsync()
    {
        await _endDown.CancelAsync();
        try
        {
            return (await _downEnded.Task.WaitAsync(TimeSpan.FromSeconds(10)))?.ToString();
        }
        catch (TimeoutException e)
        {
            return Name(e);
        }
    }

    // Keeps the connection and passes nothing on, in either direction.
    public async Task<string?> SilenceAsync()
    {
        await _passing.WaitAsync();
        _silent = true;
        _passing.Release();
        return _client!.Connected && _hub!.Connected ? null : nameof(SocketError.NotConnected);
    }

    private static string Name(Exception e) => e is SocketException s ? s.SocketErrorCode.ToString() : e.GetType().Name;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        _client?.Dispose();
        _hub?.Dispose();
        await _run;
        _stop.Dispose();
        _endDown.Dispose();
        _passing.Dispose();
    }
}
