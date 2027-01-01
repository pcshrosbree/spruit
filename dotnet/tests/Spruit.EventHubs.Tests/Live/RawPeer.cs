using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Spruit.EventHubs.Tests.Storage;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: this class or the test does it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// A server on this machine that does with each connection what the test says, down to the bytes. When that is done, it reads until the client
/// has closed, and then says so. Each test's own client speaks TLS, so its first bytes come first. Another program on the machine can call any port: if one does and doesn't speak TLS, it gets nothing, and doesn't count.
/// </summary>
internal sealed class RawPeer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<NetworkStream, CancellationToken, Task> _serve;
    private readonly Task _running;
    private int _connections;

    /// <param name="serve">What it does with a connection. Null for nothing: it takes the connection and stays silent.</param>
    public RawPeer(Func<NetworkStream, CancellationToken, Task>? serve = null)
    {
        _serve = serve ?? ((_, _) => Task.CompletedTask);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = RunAsync();
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Ends when it has done what it was told to do with a connection, and is silent from then on.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Ends when the connection over TCP has come to its end, below any encryption, and this server has not closed it.</summary>
    public Task Closed => _closed.Task;

    /// <summary>One that speaks TLS and gives back each byte that it gets.</summary>
    /// <param name="server">Its certificate.</param>
    /// <param name="between">Those that it sends along.</param>
    public static RawPeer Echo(X509Certificate2 server, X509Certificate2Collection between)
    {
        // Offline: the server must not look for a missing certificate itself.
        SslStreamCertificateContext certificate = SslStreamCertificateContext.Create(server, between, offline: true);
        return new RawPeer(
            async (plain, stop) =>
            {
                await using SslStream encrypted = new(plain, leaveInnerStreamOpen: true);
                await encrypted.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificateContext = certificate },
                    stop
                );
                byte[] piece = new byte[16];
                int read;
                while ((read = await encrypted.ReadAsync(piece, stop)) > 0)
                {
                    await encrypted.WriteAsync(piece.AsMemory(0, read), stop);
                }
            }
        );
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        // Before the listener goes: to wait for a client on one that has stopped is an error of its own.
        await _running;
        _listener.Dispose();
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        List<Task> open = [];
        try
        {
            while (true)
            {
#pragma warning disable IDISP001 // Whoever serves it disposes of it.
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
#pragma warning restore IDISP001
                // It counts until it shows that it is somebody else's. So one that stays silent counts.
                Interlocked.Increment(ref _connections);
                open.Add(ServeAsync(client));
            }
        }
        catch (Exception exception)
            when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(open);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
#pragma warning disable IDISP007 // Nobody else has it.
        using (client)
#pragma warning restore IDISP007
        {
            try
            {
                if (!await StorageServer.SpeaksTlsAsync(client.Client, _stop.Token))
                {
                    Interlocked.Decrement(ref _connections);
                    return;
                }
                await using NetworkStream stream = client.GetStream();
                try
                {
                    await _serve(stream, _stop.Token);
                }
                catch (Exception exception) when (exception is AuthenticationException or IOException)
                {
                    // The two did not agree. Whether the client also closes is what comes now.
                }
                _reached.TrySetResult();
                byte[] rest = new byte[1024];
                while (await stream.ReadAsync(rest, _stop.Token) > 0)
                {
                    // Whatever still comes.
                }
                _closed.TrySetResult();
            }
            catch (IOException exception) when (exception.InnerException is SocketException)
            {
                // The client has broken it off.
                _closed.TrySetResult();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The test has closed it from here, so nobody can say what the client did.
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }
    }
}
