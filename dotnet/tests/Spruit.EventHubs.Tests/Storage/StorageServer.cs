using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A request as the server has read it.</summary>
/// <param name="Method">Such as <c>HEAD</c>.</param>
/// <param name="Target">The path with the query, as sent.</param>
/// <param name="Headers">All headers. The case of their names does not count. All values of one name stand together, with a comma between them.</param>
/// <param name="Connection">Which connection it came over, counted from one.</param>
internal sealed record ServerRequest(
    string Method,
    string Target,
    IReadOnlyDictionary<string, string> Headers,
    int Connection
)
{
    /// <summary>The value of a part of the query, or null.</summary>
    public string? Query(string name) =>
        Target[(Target.IndexOf('?', StringComparison.Ordinal) + 1)..]
            .Split('&')
            .Select(part => part.Split('=', 2))
            .Where(part => string.Equals(part[0], name, StringComparison.Ordinal))
            .Select(part => Uri.UnescapeDataString(part[1]))
            .SingleOrDefault();
}

/// <summary>What the server answers.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The bytes behind the headers, in pieces.</param>
/// <param name="Headers">Further headers, a line each.</param>
/// <param name="GivesLength">Whether the headers say how long the body is.</param>
/// <param name="Before">Is awaited before each piece but the first, which holds the headers or their beginning.</param>
/// <param name="SplitsHeaders">Whether the headers come in two pieces.</param>
/// <param name="KeepsOpen">Whether the connection stays open for another request.</param>
/// <param name="Reason">The text behind the status.</param>
internal sealed record ServerAnswer(
    int Status,
    IReadOnlyList<byte[]> Body,
    string Headers = "",
    bool GivesLength = true,
    Func<Task>? Before = null,
    bool SplitsHeaders = false,
    bool KeepsOpen = false,
    string Reason = "Said"
)
{
    /// <summary>An answer in one piece.</summary>
    public static ServerAnswer Of(int status, string body = "", string headers = "") =>
        new(status, [Encoding.UTF8.GetBytes(body)], headers);
}

/// <summary>How a client has left a connection.</summary>
internal enum ClientEnd
{
    /// <summary>What it sends has come to an end. A client that closes only its sending side looks the same.</summary>
    InOrder,

    /// <summary>The connection was broken off. A system does so if a client closes it before it has read all that was sent, and a client can also want it.</summary>
    Reset,
}

/// <summary>
/// A server on this machine that takes the place of storage. It writes what the test says, byte for byte, also what no sound server would.
/// It closes a connection after an answer that does not say otherwise, and without one if the test has none.
/// </summary>
internal sealed class StorageServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<ServerRequest> _requests = new();
    private readonly Func<ServerRequest, ServerAnswer?> _answer;
    private readonly SslStreamCertificateContext? _certificate;
    private readonly Task _begins;
    private readonly Task _running;
    private readonly TaskCompletionSource<ClientEnd> _isLeft = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How each connection stands, by its number. It is for the message of a test that fails.</summary>
    private readonly ConcurrentDictionary<int, string> _states = new();

    /// <summary>By its number: is over once the server has done with a connection.</summary>
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _over = new();
    private int _connections;

    /// <param name="answer">Gives the answer to a request. Null closes the connection without one.</param>
    /// <param name="certificate">With one, the server speaks TLS.</param>
    /// <param name="between">Those that it sends along, between its own and the root.</param>
    /// <param name="begins">It takes no connection until this is over. They wait. Null for at once.</param>
    public StorageServer(
        Func<ServerRequest, ServerAnswer?> answer,
        X509Certificate2? certificate = null,
        X509Certificate2Collection? between = null,
        Task? begins = null
    )
    {
        _answer = answer;
        _begins = begins ?? Task.CompletedTask;
        // Offline: the server must not look for a missing certificate itself.
        _certificate = certificate is null
            ? null
            : SslStreamCertificateContext.Create(certificate, between, offline: true);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = RunAsync();
    }

    public int Port { get; }

    /// <summary>How many connections have been opened so far, also those without a request.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Is over once the client has closed a connection that the server would have kept.</summary>
    /// <param name="longest">After that, the test fails.</param>
    /// <param name="cancellationToken">The test's.</param>
    /// <returns>How it left. Which of the two it is depends on the system and on what was still on its way.</returns>
    /// <exception cref="TimeoutException">None has. The message says how each connection stands.</exception>
    public async Task<ClientEnd> LeftAsync(TimeSpan longest, CancellationToken cancellationToken)
    {
        try
        {
            return await _isLeft.Task.WaitAsync(longest, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            IEnumerable<string> states = _states.OrderBy(one => one.Key).Select(one => $"{one.Key} {one.Value}");
            throw new TimeoutException(
                $"No client has left a connection that the server would have kept. The connections: {string.Join(", ", states)}.",
                exception
            );
        }
    }

    /// <summary>Is over once the server has done with a connection.</summary>
    /// <param name="connection">Its number, from one on.</param>
    /// <param name="longest">After that, the test fails.</param>
    /// <param name="cancellationToken">The test's.</param>
    /// <returns>How it ended.</returns>
    public async Task<string> OverAsync(int connection, TimeSpan longest, CancellationToken cancellationToken)
    {
        await Over(connection).Task.WaitAsync(longest, cancellationToken);
        return _states[connection];
    }

    private TaskCompletionSource Over(int connection) =>
        _over.GetOrAdd(connection, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>All requests that have come so far.</summary>
    public IReadOnlyList<ServerRequest> Requests => [.. _requests];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
#pragma warning disable VSTHRD003 // This class has started it.
        await _running;
#pragma warning restore VSTHRD003
        _listener.Dispose();
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        List<Task> open = [];
        try
        {
#pragma warning disable VSTHRD003 // The test ends it.
            await _begins.WaitAsync(_stop.Token);
#pragma warning restore VSTHRD003
            while (true)
            {
#pragma warning disable IDISP001 // Whoever serves it disposes of it.
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
#pragma warning restore IDISP001
                // Each piece goes out at once. Otherwise a small one waits until the client's system has confirmed the one before it.
                client.NoDelay = true;
                open.Add(ServeAsync(client, Interlocked.Increment(ref _connections)));
            }
        }
        catch (Exception exception)
            when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(open);
        }
    }

    private async Task ServeAsync(TcpClient client, int number)
    {
#pragma warning disable IDISP007 // Nobody else has it.
        using (client)
#pragma warning restore IDISP007
        {
            bool goesOn = true;
            // Only there does an error speak of the client, and not in what the test runs in between.
            StrongBox<bool> isAtTheSocket = new();
            _states[number] = "is open";
            try
            {
                await using Stream stream = await StreamOfAsync(client);
                while (goesOn && await ReadAsync(stream, number, isAtTheSocket) is { } request)
                {
                    _requests.Enqueue(request);
                    ServerAnswer? answer = _answer(request);
                    goesOn = answer is { KeepsOpen: true };
                    if (answer is not null)
                    {
                        await WriteAsync(stream, answer, isAtTheSocket);
                    }
                }
                _states[number] = goesOn ? "was closed by the client" : "was closed by the server";
                if (goesOn)
                {
                    _isLeft.TrySetResult(ClientEnd.InOrder);
                }
            }
            catch (IOException exception)
                when (goesOn && isAtTheSocket.Value && !_stop.IsCancellationRequested && IsBrokenOff(exception))
            {
                _states[number] = "was broken off by the client";
                _isLeft.TrySetResult(ClientEnd.Reset);
            }
            catch (Exception exception)
                when (exception
                        is IOException
                            or OperationCanceledException
                            or System.Security.Authentication.AuthenticationException
                )
            {
                // The client has gone away, or the test is over.
                SocketError? why = (exception.InnerException as SocketException)?.SocketErrorCode;
                _states[number] = $"ended with {exception.GetType().Name} {why}";
            }
            finally
            {
                Over(number).TrySetResult();
            }
        }
    }

    /// <summary>
    /// Whether the connection was broken off. A read hears of a reset. A write behind that hears of an aborted connection on Windows, and elsewhere of one
    /// that takes no more. Nothing in this server breaks one off. On Windows, the machine itself can.
    /// </summary>
    private static bool IsBrokenOff(IOException exception) =>
        exception.InnerException
            is SocketException
            {
                SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown
            };

    private async Task<Stream> StreamOfAsync(TcpClient client)
    {
#pragma warning disable IDISP001 // The caller disposes of both.
        NetworkStream plain = client.GetStream();
        if (_certificate is null)
        {
            return plain;
        }
        SslStream secure = new(plain);
#pragma warning restore IDISP001
        bool isDone = false;
        try
        {
            await secure.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = _certificate,
                    // It would rather speak the later version.
                    ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
                },
                _stop.Token
            );
            isDone = true;
        }
        finally
        {
            if (!isDone)
            {
                await secure.DisposeAsync();
            }
        }
        return secure;
    }

    private async Task<ServerRequest?> ReadAsync(Stream stream, int connection, StrongBox<bool> isAtTheSocket)
    {
        StringBuilder text = new();
        byte[] one = new byte[1];
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            isAtTheSocket.Value = true;
            int count = await stream.ReadAsync(one, _stop.Token);
            isAtTheSocket.Value = false;
            if (count == 0)
            {
                return null;
            }
            text.Append((char)one[0]);
        }
        string[] lines = text.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            string[] parts = line.Split(':', 2);
            string value = parts[1].Trim();
            headers[parts[0]] = headers.TryGetValue(parts[0], out string? before) ? $"{before}, {value}" : value;
        }
        string[] first = lines[0].Split(' ');
        return new ServerRequest(first[0], first[1], headers, connection);
    }

    private async Task WriteAsync(Stream stream, ServerAnswer answer, StrongBox<bool> isAtTheSocket)
    {
        string length = answer.GivesLength
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Content-Length: {answer.Body.Sum(piece => piece.Length)}\r\n"
            )
            : "";
        string head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {answer.Status} {answer.Reason}\r\n{(answer.KeepsOpen ? "" : "Connection: close\r\n")}{length}{answer.Headers}\r\n"
        );
        byte[] first = Encoding.ASCII.GetBytes(head);
        int half = answer.SplitsHeaders ? first.Length / 2 : first.Length;
        await SendAsync(first.AsMemory(0, half));
        foreach (byte[] piece in answer.SplitsHeaders ? [first[half..], .. answer.Body] : answer.Body)
        {
            if (answer.Before is { } before)
            {
                await before().WaitAsync(_stop.Token);
            }
            await SendAsync(piece);
        }

        async Task SendAsync(ReadOnlyMemory<byte> piece)
        {
            isAtTheSocket.Value = true;
            await stream.WriteAsync(piece, _stop.Token);
            isAtTheSocket.Value = false;
        }
    }
}
