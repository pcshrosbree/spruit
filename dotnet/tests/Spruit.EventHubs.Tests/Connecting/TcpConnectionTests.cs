using System.Net;
using System.Net.Sockets;
using Shouldly;
using Spruit.EventHubs.Connecting;
using Xunit;

namespace Spruit.EventHubs.Tests.Connecting;

/// <summary>What storage and a hub rely on. Which address is tried when is among the tests of storage.</summary>
public sealed class TcpConnectionTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A small message must not wait for the answer to the one before.</summary>
    [Fact]
    public async Task Connect_Connection_HoldsNoSmallPacketsBack()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        await using Stream connection = await TcpConnection.ConnectAsync(
            [IPAddress.Loopback],
            PortOf(listener),
            Cancel
        );

        connection.ShouldBeOfType<NetworkStream>().Socket.NoDelay.ShouldBeTrue();
    }

    /// <summary>Somebody listens, so without the token it would connect.</summary>
    [Fact]
    public async Task Connect_CallerHasGivenUp_DoesNotConnect()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        await GiveUpAsync(PortOf(listener));

        while (listener.Pending())
        {
            using Socket caller = await listener.AcceptSocketAsync(Cancel);
            // Another program on the machine can call any port, and then it says what it wants. The one under test never writes.
            int heard = await caller
                .ReceiveAsync(new byte[1], Cancel)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), Cancel);
            heard.ShouldBe(1, "it has connected");
        }
    }

    /// <summary>
    /// Counts what the process has open, since nothing else shows a socket that was forgotten. Other tests run beside it, so it makes many more
    /// attempts than they have sockets. Half of them are given up, and half are refused. The garbage collector also closes forgotten sockets, so
    /// a fault can be missed. And it would fail without one if the other tests opened hundreds of files meanwhile.
    /// </summary>
    [Fact]
    public async Task Connect_AttemptsThatFail_LeaveNoSocketOpen()
    {
#pragma warning disable RS0030 // Only there is a list of what the process has open.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "This counts the open files of the process, which Linux lists.");
#pragma warning restore RS0030
        const int Attempts = 1_000;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = PortOf(listener);
        // A port that refuses: its socket is connected to somewhere else, so it does not listen, and nobody else can take it.
        // It is bound first: Linux can give a port that was only connected to the client too, which then connects to itself.
        using Socket holder = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        holder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await holder.ConnectAsync(listener.LocalEndpoint, Cancel);
        int refusing = ((IPEndPoint)holder.LocalEndPoint!).Port; // It is connected, so it has one.
        int before = OpenFiles();
        for (int i = 0; i < Attempts; i++)
        {
            await GiveUpAsync(port);
            await Should.ThrowAsync<SocketException>(async () =>
            {
                await using Stream _ = await TcpConnection.ConnectAsync([IPAddress.Loopback], refusing, Cancel);
            });
        }
        (OpenFiles() - before).ShouldBeLessThan(Attempts / 4);
    }

    private static async Task GiveUpAsync(int port)
    {
        CancellationToken fired = new(canceled: true);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await using Stream _ = await TcpConnection.ConnectAsync([IPAddress.Loopback], port, fired);
        });
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static int OpenFiles() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
}
