using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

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
/// <remarks>
/// Other programs on the machine can call any local port. So the server has a key, which the test's own callers show: in a header that <see cref="Mark"/> adds, or as the first folder of the address. With a certificate, it is
/// enough that they speak TLS. Whoever shows none gets no answer, and counts neither as a request nor as a connection. A request that shows the key goes to the test, however wrong the rest of it is.
/// </remarks>
internal sealed class StorageServer : IAsyncDisposable
{
    private const string KeyHeader = "x-key-of-the-tests-server";

    /// <summary>What a TLS connection begins with: the type of a handshake record.</summary>
    private const byte Handshake = 0x16;

    private static readonly ConcurrentDictionary<int, string> s_keys = new();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<ServerRequest> _requests = new();
    private readonly ConcurrentQueue<string> _turnedAway = new();
    private readonly string _key = Guid.NewGuid().ToString("N");
    private readonly Func<ServerRequest, ServerAnswer?> _answer;
    private readonly SslStreamCertificateContext? _certificate;
    private readonly Task _begins;
    private readonly Task _running;
    private readonly TaskCompletionSource<ClientEnd> _isLeft = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How each connection stands, by its number. It is for the message of a test that fails.</summary>
    private readonly ConcurrentDictionary<int, string> _states = new();

    /// <summary>By its number: is over once the server has done with a connection.</summary>
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _over = new();
    private readonly Lock _counts = new();
    private int _connections;

    /// <summary>So many are open and have not shown yet whose they are.</summary>
    private int _undecided;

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
        s_keys[Port] = _key;
        _running = RunAsync();
    }

    public int Port { get; }

    /// <summary>How many connections have been opened so far, also those without a request.</summary>
    public int Connections
    {
        get
        {
            lock (_counts)
            {
                return _connections + _undecided;
            }
        }
    }

    /// <summary>What others than the test's own callers have asked for.</summary>
    public IReadOnlyList<string> TurnedAway => [.. _turnedAway];

    /// <summary>The key of the server at this port. Null if there is none.</summary>
    public static string? KeyOf(int port) => s_keys.GetValueOrDefault(port);

    /// <summary>Shows the server at this port that the request is the test's own. If no such server is there, the request goes without a key.</summary>
    public static void Mark(HttpRequestMessage request, int port)
    {
        request.Headers.Remove(KeyHeader);
        if (KeyOf(port) is { } key)
        {
            request.Headers.Add(KeyHeader, key);
        }
    }

    /// <summary>The same for a test that writes its request itself: a line for its headers.</summary>
    public string KeyLine => $"{KeyHeader}: {_key}\r\n";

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
        try
        {
#pragma warning disable VSTHRD003 // This class has started it.
            await _running;
#pragma warning restore VSTHRD003
        }
        finally
        {
            // Above all if the test fails: then somebody wants to know who else has called.
            _listener.Dispose();
            _stop.Dispose();
            s_keys.TryRemove(new KeyValuePair<int, string>(Port, _key));
            foreach (string call in _turnedAway)
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"Somebody else called the test's server: {call}");
            }
        }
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
                lock (_counts)
                {
                    _undecided++;
                }
                open.Add(ServeAsync(client));
            }
        }
        catch (Exception exception)
            when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(open);
        }
    }

    /// <summary>The connection is one of the test's own.</summary>
    /// <returns>Its number.</returns>
    private int Count()
    {
        lock (_counts)
        {
            _undecided--;
            _states[++_connections] = "is open";
            return _connections;
        }
    }

    private void TurnAway(string call)
    {
        _turnedAway.Enqueue(call);
        lock (_counts)
        {
            _undecided--;
        }
    }

    private bool IsOwn(ServerRequest request) =>
        (request.Headers.TryGetValue(KeyHeader, out string? key) && string.Equals(key, _key, StringComparison.Ordinal))
        || request.Target.StartsWith($"/{_key}/", StringComparison.Ordinal);

    /// <summary>As the client has sent it, without the key.</summary>
    private static ServerRequest Bare(ServerRequest request, int number) =>
        request with
        {
            Connection = number,
            Headers = request
                .Headers.Where(static one => !one.Key.Equals(KeyHeader, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(StringComparer.OrdinalIgnoreCase),
        };

    /// <summary>Whether the client speaks TLS, or has gone without a word. That takes nothing from the stream.</summary>
    internal static async Task<bool> SpeaksTlsAsync(Socket client, CancellationToken stop)
    {
        byte[] one = new byte[1];
        try
        {
            return await client.ReceiveAsync(one, SocketFlags.Peek, stop) == 0 || one[0] == Handshake;
        }
        catch (SocketException)
        {
            // The stream hears of that too, and says it in its own way.
            return true;
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
#pragma warning disable IDISP007 // Nobody else has it.
        using (client)
#pragma warning restore IDISP007
        {
            bool goesOn = true;
            // Only there does an error speak of the client, and not in what the test runs in between.
            StrongBox<bool> isAtTheSocket = new();
            bool isOwn = true;
            int number = 0;
            // Also one that goes without a request.
            int Number() => number = number > 0 ? number : Count();
            try
            {
                if (_certificate is not null && !await SpeaksTlsAsync(client.Client, _stop.Token))
                {
                    isOwn = false;
                    TurnAway("it doesn't speak TLS");
                    return;
                }
                await using Stream stream = await StreamOfAsync(client);
                while (goesOn && await ReadAsync(stream, isAtTheSocket) is { } sent)
                {
                    if (number == 0 && _certificate is null && !IsOwn(sent))
                    {
                        isOwn = false;
                        TurnAway($"{sent.Method} {sent.Target}");
                        return;
                    }
                    ServerRequest request = Bare(sent, Number());
                    _requests.Enqueue(request);
                    ServerAnswer? answer = _answer(request);
                    goesOn = answer is { KeepsOpen: true };
                    if (answer is not null)
                    {
                        await WriteAsync(stream, answer, isAtTheSocket);
                    }
                }
                _states[Number()] = goesOn ? "was closed by the client" : "was closed by the server";
                if (goesOn)
                {
                    _isLeft.TrySetResult(ClientEnd.InOrder);
                }
            }
            catch (IOException exception)
                when (goesOn && isAtTheSocket.Value && !_stop.IsCancellationRequested && IsBrokenOff(exception))
            {
                _states[Number()] = "was broken off by the client";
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
                _states[Number()] = $"ended with {exception.GetType().Name} {why}";
            }
            finally
            {
                if (isOwn)
                {
                    Over(Number()).TrySetResult();
                }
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

    private async Task<ServerRequest?> ReadAsync(Stream stream, StrongBox<bool> isAtTheSocket)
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
        return new ServerRequest(first[0], first[1], headers, Connection: 0);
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
