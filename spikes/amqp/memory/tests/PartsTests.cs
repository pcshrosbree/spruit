using System.Net;
using System.Net.Sockets;
using Shouldly;
using Spruit.Spikes.Amqp.Peer;
using Xunit;

namespace Spruit.Spikes.Amqp.Memory.Tests;

// The relay and the log by themselves.
public class PartsTests
{
    private static async Task<(TcpListener Hub, Relay Relay, Socket Client, Socket Server)> JoinAsync(
        CancellationToken ct
    )
    {
        var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        var relay = new Relay("127.0.0.1", ((IPEndPoint)hub.LocalEndpoint).Port);
        var client = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync("127.0.0.1", relay.Port, ct);
        Socket server = await hub.AcceptSocketAsync(ct);
        await PassesAsync(client, server, ct);
        await PassesAsync(server, client, ct);
        return (hub, relay, client, server);
    }

    private static async Task PassesAsync(Socket from, Socket to, CancellationToken ct)
    {
        await from.SendAsync(new byte[] { 1, 2, 3 }, ct);
        byte[] got = new byte[3];
        int n = 0;
        while (n < 3)
        {
            n += await to.ReceiveAsync(got.AsMemory(n), ct);
        }

        got.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task Relay_Silent_PassesNothingEitherWay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (TcpListener hub, Relay relay, Socket client, Socket server) = await JoinAsync(ct);
        using (hub)
        using (client)
        using (server)
        await using (relay)
        {
            (await relay.SilenceAsync()).ShouldBeNull();
            await client.SendAsync(new byte[] { 4 }, ct);
            await server.SendAsync(new byte[] { 5 }, ct);
            foreach (Socket s in new[] { client, server })
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromMilliseconds(500));
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await s.ReceiveAsync(new byte[1], wait.Token)
                );
            }

            relay.PassedWhenSilent.ShouldBe(0);
        }
    }

    // The hub hangs up on a silent connection: the receiver must not learn of it from the relay.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Relay_SilentAndTheHubEnds_KeepsTheClientsSideOpen(bool reset)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (TcpListener hub, Relay relay, Socket client, Socket server) = await JoinAsync(ct);
        using (hub)
        using (client)
        await using (relay)
        {
            relay.Connections.ShouldBe(1);
            (await relay.SilenceAsync()).ShouldBeNull();
            relay.Passed.ShouldBe(6); // read now: bytes are counted after they are sent, and Silence waits for that
            server.LingerState = new LingerOption(reset, 0);
            server.Close();
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(1));
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await client.ReceiveAsync(new byte[1], wait.Token)
            );
            relay.EndedClient.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Relay_End_IsAnOrdinaryEndAndReset_IsNot()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (TcpListener hub, Relay relay, Socket client, Socket server) = await JoinAsync(ct);
        using (hub)
        using (client)
        using (server)
        await using (relay)
        {
            (await relay.EndAsync()).ShouldBeNull();
            (await client.ReceiveAsync(new byte[1], ct)).ShouldBe(0);
            relay.EndedClient.ShouldBeTrue();
        }

        (hub, relay, client, server) = await JoinAsync(ct);
        using (hub)
        using (client)
        using (server)
        await using (relay)
        {
            relay.Reset().ShouldBeNull();
            SocketException e = await Should.ThrowAsync<SocketException>(async () =>
                await client.ReceiveAsync(new byte[1], ct)
            );
            e.SocketErrorCode.ShouldBe(SocketError.ConnectionReset);
        }
    }

    // A delivery that arrives before a grant stands before it, however long its number takes to read.
    [Fact]
    public void Log_APlaceTakenFirst_IsWrittenFirst()
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        var sink = new CountingSink(ordinal =>
        {
            Place place = log.Reserve("delivery");
            return n => log.Complete(place, w => w.WriteNumber("sequence", n));
        });
        Action<long> arrived = sink.Arriving();
        log.Record("grant-start");
        output.ToString().ShouldBeEmpty();
        arrived(7);
        log.End(null);
        string[] lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].ShouldContain("\"event\":\"delivery\",\"n\":1");
        lines[1].ShouldContain("\"event\":\"grant-start\",\"n\":2");
        lines[2].ShouldContain("evidence recorded");
    }

    [Fact]
    public void Log_APlaceNeverCompleted_MakesTheRunInconclusive()
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        _ = log.Reserve("delivery");
        log.Record("grant-start");
        log.End(null);
        output.ToString().ShouldContain("inconclusive");
        output.ToString().ShouldNotContain("grant-start");
    }

    [Fact]
    public void Log_APlaceCompletedAfterTheEnd_IsNotWritten()
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        Place late = log.Reserve("delivery");
        log.End(null);
        string ended = output.ToString();
        log.Complete(late, null);
        output.ToString().ShouldBe(ended);
    }

    // The server takes the connection, sees the client begin, and never answers. Connecting has to end
    // at the caller's limit all the same.
    [Theory]
    [InlineData("azure", false)]
    [InlineData("azure", true)]
    [InlineData("lite", false)]
    [InlineData("lite", true)]
    public async Task Connect_ToASilentServer_EndsAtItsLimit(string library, bool tls)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = new Target(
            new Endpoint("name.example", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, tls),
            "hub",
            "$Default",
            new SasTokenSource("k", "k", TimeSpan.FromHours(1), TimeProvider.System)
        );
        await using IClient client = Clients.Make(library);
        using var limit = new CancellationTokenSource();
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(TimeSpan.FromSeconds(60));
        Task connect = Task.Run(() => client.ConnectAsync(target, (_, _) => { }, limit.Token), ct);
        using Socket silent = await listener.AcceptSocketAsync(watch.Token);
        (await silent.ReceiveAsync(new byte[1], watch.Token)).ShouldBe(1);
        connect.IsCompleted.ShouldBeFalse();
        await limit.CancelAsync();
        await Task.WhenAny(connect).WaitAsync(TimeSpan.FromSeconds(20), ct);
        connect.IsCanceled.ShouldBeTrue();
    }

    [Fact]
    public void Condition_Unknown_StaysApartAndUnread()
    {
        Clients.Condition(null).ShouldBeNull();
        Clients.Condition("amqp:link:stolen").ShouldBe("amqp:link:stolen");
        string a = Clients.Condition("com.example:one").ShouldNotBeNull();
        a.ShouldBe(Clients.Condition("com.example:one"));
        a.ShouldNotBe(Clients.Condition("com.example:two"));
        a.ShouldNotContain("example");
    }

    [Fact]
    public void Allocator_OfThisProcess_IsGlibcs() => MallInfo2.Serves().ShouldBeTrue();

    [Theory]
    [InlineData("005372 c1 01 00 005375 a0 03 010203 005375 b0 00000002 0405", 5)]
    [InlineData("005370 45 005375 a0 00 005378 c1 01 00", 0)]
    [InlineData("005373 d0 00000005 00000001 40 005375 a0 01 09", 1)]
    [InlineData("005377 a1 02 6869", -1)]
    [InlineData("005375 a0 01 09 005377 a1 02 6869", -1)]
    [InlineData("005372 c1 01 00", -1)]
    public void Body_OfAMessage_IsItsDataSections(string hex, long expected) =>
        Encoded.Body(Hex.B(hex)).ShouldBe(expected);

    [Fact]
    public void Log_ARecordAfterTheEnd_IsDropped()
    {
        var output = new StringWriter();
        var log = new RunLog(output);
        log.Record("window-start");
        log.End(null);
        log.Record("window-end");
        string[] lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        lines[1].ShouldContain("\"evidenceRecords\":1");
    }
}
