using System.Net;
using System.Net.Sockets;
using System.Text;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What the stand-in for storage notices of its clients. Tests of the product rest on it.</summary>
public sealed class StorageServerTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    /// <summary>For a test in which nobody leaves.</summary>
    private static readonly TimeSpan s_aMoment = TimeSpan.FromMilliseconds(200);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StorageServer Answering(bool keepsOpen) =>
        new(_ => ServerAnswer.Of(200, "x") with { KeepsOpen = keepsOpen });

    /// <param name="server">Whom it asks.</param>
    /// <param name="key">The line that shows whose request it is. Null for the server's own.</param>
    private static async Task<Socket> AskAsync(StorageServer server, string? key = null)
    {
        byte[] request = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\n{key ?? server.KeyLine}\r\n");
        Socket client = new(SocketType.Stream, ProtocolType.Tcp);
        bool isSent = false;
        try
        {
            await client
                .ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.Port), Cancel)
                .AsTask()
                .WaitAsync(s_longEnough, Cancel);
            (await client.SendAsync(request, Cancel).AsTask().WaitAsync(s_longEnough, Cancel)).ShouldBe(request.Length);
            isSent = true;
            return client;
        }
        finally
        {
            if (!isSent)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>Reads the whole answer, so that nothing is on its way any more.</summary>
    private static async Task ReadAsync(Socket client)
    {
        StringBuilder text = new();
        byte[] one = new byte[1];
        while (!text.ToString().EndsWith("\r\n\r\nx", StringComparison.Ordinal))
        {
            (await client.ReceiveAsync(one, Cancel).AsTask().WaitAsync(s_longEnough, Cancel)).ShouldBe(1);
            text.Append((char)one[0]);
        }
    }

    /// <summary>The server closes the connection without a byte. It hasn't read what the caller has sent, so some systems break the connection off.</summary>
    internal static async Task ShouldHearNothingAsync(Socket caller)
    {
        int heard = 0;
        try
        {
            heard = await caller.ReceiveAsync(new byte[1], Cancel).AsTask().WaitAsync(s_longEnough, Cancel);
        }
        catch (SocketException error)
            when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
        {
            // That is nothing, too.
        }
        heard.ShouldBe(0);
    }

    /// <summary>Every system then breaks the connection off, and says no goodbye.</summary>
    private static void BreakOff(Socket client)
    {
        client.LingerState = new LingerOption(enable: true, seconds: 0);
        client.Close();
    }

    /// <summary>Another program calls first. It gets nothing, and the test's own request is the first one, over the first connection.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("x-key-of-the-tests-server: another\r\n")]
    public async Task Requests_SomebodyElseCalls_AreTheTestsOwn(string key)
    {
        await using StorageServer server = Answering(keepsOpen: false);
        using Socket other = await AskAsync(server, key);
        (await other.ReceiveAsync(new byte[1], Cancel).AsTask().WaitAsync(s_longEnough, Cancel)).ShouldBe(0);
        (server.Requests.Count, server.Connections).ShouldBe((0, 0));

        using Socket client = await AskAsync(server);
        await ReadAsync(client);

        ServerRequest request = server.Requests.ShouldHaveSingleItem();
        request.Connection.ShouldBe(1);
        request.Headers.ShouldBeEmpty("the key is no part of what the client has sent");
        server.Connections.ShouldBe(1);
        server.TurnedAway.ShouldContain("GET /", StringComparer.Ordinal);
    }

    /// <summary>A request of the test's own client that makes no sense fails the test, as the test's own answer says so.</summary>
    [Fact]
    public async Task DisposeAsync_AnOwnRequestMakesNoSense_Fails()
    {
        StorageServer server = new(static request => throw new InvalidDataException(request.Target));
        using Socket client = await AskAsync(server);
        (await client.ReceiveAsync(new byte[1], Cancel).AsTask().WaitAsync(s_longEnough, Cancel)).ShouldBe(0);

        InvalidDataException error = await Should.ThrowAsync<InvalidDataException>(() =>
            server.DisposeAsync().AsTask()
        );

        error.Message.ShouldBe("/");
        StorageServer.KeyOf(server.Port).ShouldBeNull("the server has to clean up all the same");
    }

    /// <summary>An address in a certificate has the key in front: nobody can give the system's request a header.</summary>
    [Fact]
    public async Task Requests_TheAddressShowsTheKey_AreTheTestsOwn()
    {
        await using StorageServer server = Answering(keepsOpen: false);
        using SocketsHttpHandler handler = new() { UseProxy = false };
        using HttpClient client = new(handler);

        string target = $"/{StorageServer.KeyOf(server.Port)}/between.cer";
        (await client.GetStringAsync(new Uri($"http://127.0.0.1:{server.Port}{target}"), Cancel)).ShouldBe("x");

        server.Requests.ShouldHaveSingleItem().Target.ShouldBe(target);
    }

    /// <summary>With a certificate, a caller that doesn't speak TLS isn't the test's own.</summary>
    [Fact]
    public async Task Connections_SomebodyElseCallsWithoutTls_AreTheTestsOwn()
    {
        using MadeUpChain chain = new(port: 1);
        await using StorageServer server = new(static _ => null, chain.Server, [chain.Between]);

        using Socket other = await AskAsync(server);
        await ShouldHearNothingAsync(other);

        server.Connections.ShouldBe(0);
        server.TurnedAway.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task LeftAsync_TheClientCloses_SaysThatItLeftInOrder()
    {
        await using StorageServer server = Answering(keepsOpen: true);
        using Socket client = await AskAsync(server);
        await ReadAsync(client);

        client.Close();

        (await server.LeftAsync(s_longEnough, Cancel)).ShouldBe(ClientEnd.InOrder);
    }

    [Fact]
    public async Task LeftAsync_TheClientBreaksOff_SaysSo()
    {
        await using StorageServer server = Answering(keepsOpen: true);
        using Socket client = await AskAsync(server);
        await ReadAsync(client);

        BreakOff(client);

        (await server.LeftAsync(s_longEnough, Cancel)).ShouldBe(ClientEnd.Reset);
    }

    /// <summary>A test that waits for a client to leave has to fail if none does.</summary>
    [Fact]
    public async Task LeftAsync_TheClientStays_FailsAndSaysHowTheConnectionStands()
    {
        await using StorageServer server = Answering(keepsOpen: true);
        using Socket client = await AskAsync(server);
        await ReadAsync(client);

        TimeoutException error = await Should.ThrowAsync<TimeoutException>(() => server.LeftAsync(s_aMoment, Cancel));

        error.Message.ShouldContain("1 is open");
    }

    /// <summary>That the server has closed a connection says nothing about the client.</summary>
    [Fact]
    public async Task LeftAsync_TheServerCloses_IsNotTheClientLeaving()
    {
        await using StorageServer server = Answering(keepsOpen: false);
        using Socket client = await AskAsync(server);
        await ReadAsync(client);
        (await client.ReceiveAsync(new byte[1], Cancel)).ShouldBe(0);

        TimeoutException error = await Should.ThrowAsync<TimeoutException>(() => server.LeftAsync(s_aMoment, Cancel));

        error.Message.ShouldContain("1 was closed by the server");
    }

    /// <summary>
    /// The server would have closed the connection anyway, so it does not count that the client was first. The client leaves 256 MiB unread. That is far
    /// more than a system usually buffers, so the server should still be writing when it hears of the client.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeftAsync_TheClientBreaksOffWhereTheServerWouldClose_DoesNotCount(bool isBrokenFirst)
    {
        const int OneMebibyte = 1024 * 1024;
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using StorageServer server = new(_ => new ServerAnswer(
            200,
            ["x"u8.ToArray(), .. Enumerable.Repeat(new byte[OneMebibyte], 256)],
#pragma warning disable VSTHRD003 // The test ends it.
            Before: async () => await goesOn.Task
#pragma warning restore VSTHRD003
        ));
        using Socket client = await AskAsync(server);
        (await client.ReceiveAsync(new byte[1], Cancel).AsTask().WaitAsync(s_longEnough, Cancel)).ShouldBe(1);

        if (!isBrokenFirst)
        {
            goesOn.SetResult();
            await ReadAsync(client);
        }
        BreakOff(client);
        goesOn.TrySetResult();

        // Waits until the server is done with the connection. Each of these errors would count as the client leaving if the server had meant to keep it.
        (await server.OverAsync(1, s_longEnough, Cancel)).ShouldBeOneOf(
            "ended with IOException ConnectionReset",
            "ended with IOException ConnectionAborted",
            "ended with IOException Shutdown"
        );
        await Should.ThrowAsync<TimeoutException>(() => server.LeftAsync(s_aMoment, Cancel));
    }

    /// <summary>What the test itself does between two pieces can fail like a connection. The client has not left for that.</summary>
    [Fact]
    public async Task LeftAsync_TheTestsOwnStepFailsLikeAConnection_DoesNotCount()
    {
        await using StorageServer server = new(_ => new ServerAnswer(
            200,
            ["x"u8.ToArray()],
            Before: static () =>
                throw new IOException("made up", new SocketException((int)SocketError.ConnectionReset)),
            KeepsOpen: true
        ));
        using Socket client = await AskAsync(server);

        (await server.OverAsync(1, s_longEnough, Cancel)).ShouldBe("ended with IOException ConnectionReset");
        await Should.ThrowAsync<TimeoutException>(() => server.LeftAsync(s_aMoment, Cancel));
    }
}
