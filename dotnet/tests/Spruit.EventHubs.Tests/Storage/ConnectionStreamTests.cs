using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What the stream around a connection tells a try, and which requests it lets through.</summary>
public sealed class ConnectionStreamTests
{
    private static readonly byte[] s_request = [1, 2, 3];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadAsync_PiecesOfAnAnswer_EachBeginsTheSilenceAnew()
    {
        SilenceCount silence = new();
        StorageTry current = new(RequestKind.ListFiles, silence);
        await using MemoryStream inner = new();
        await using ConnectionStream stream = new(inner);
        current.GoesOut();
        await stream.WriteAsync(s_request, Cancel);
        inner.Position = 0;
        silence.Count.ShouldBe(1);

        (await stream.ReadAsync(new byte[2], Cancel)).ShouldBe(2);
        silence.Count.ShouldBe(2);
#pragma warning disable CA1835 // The older form has to go the same way.
        (await stream.ReadAsync(new byte[2], 0, 2, Cancel)).ShouldBe(1);
#pragma warning restore CA1835
        silence.Count.ShouldBe(3);

        // The end is no byte, and neither is a read that only waits for one.
        (await stream.ReadAsync(new byte[2], Cancel)).ShouldBe(0);
        silence.Count.ShouldBe(3);
    }

    [Fact]
    public async Task WriteAsync_SecondConnectionForOneRequest_IsRefused()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        await using MemoryStream inner = new();
        await using MemoryStream otherInner = new();
        await using ConnectionStream stream = new(inner);
        await using ConnectionStream other = new(otherInner);
        current.GoesOut();

        // One request can come in pieces.
        await stream.WriteAsync(s_request, Cancel);
#pragma warning disable CA1835 // The older form has to go the same way.
        await stream.WriteAsync(s_request, 0, 3, Cancel);
#pragma warning restore CA1835
        await Should.ThrowAsync<IOException>(async () => await other.WriteAsync(s_request, Cancel));
        (inner.Length, otherInner.Length).ShouldBe((6, 0));

        // The next one that Spruit lets out may use it.
        current.GoesOut();
        await other.WriteAsync(s_request, Cancel);
        otherInner.Length.ShouldBe(3);
    }

    [Fact]
    public async Task ReadAsync_TwoRequestsAtATime_EachHearsItsOwnAnswer()
    {
        SilenceCount one = new();
        SilenceCount other = new();
        await using MemoryStream oneInner = new();
        await using MemoryStream otherInner = new();
        await using ConnectionStream oneStream = new(oneInner);
        await using ConnectionStream otherStream = new(otherInner);
        new StorageTry(RequestKind.ListFiles, one).GoesOut();
        await oneStream.WriteAsync(s_request, Cancel);
        new StorageTry(RequestKind.ListFiles, other).GoesOut();
        await otherStream.WriteAsync(s_request, Cancel);
        oneInner.Position = 0;

        (await oneStream.ReadAsync(new byte[3], Cancel)).ShouldBe(3);

        (one.Count, other.Count).ShouldBe((2, 1));
    }

    [Fact]
    public async Task ReadAsync_ConnectionUsedAgain_TellsTheLaterTry()
    {
        SilenceCount earlier = new();
        SilenceCount later = new();
        await using MemoryStream inner = new();
        await using ConnectionStream stream = new(inner);
        new StorageTry(RequestKind.ListFiles, earlier).GoesOut();
        await stream.WriteAsync(s_request, Cancel);
        new StorageTry(RequestKind.ListFiles, later).GoesOut();
        await stream.WriteAsync(s_request, Cancel);
        inner.Position = 0;

        (await stream.ReadAsync(new byte[3], Cancel)).ShouldBe(3);

        (earlier.Count, later.Count).ShouldBe((1, 2));
    }

    [Fact]
    public async Task WriteAsync_RequestOfNoTry_IsRefused()
    {
        await using MemoryStream inner = new();
        await using ConnectionStream stream = new(inner);

        await Should.ThrowAsync<IOException>(async () => await stream.WriteAsync(s_request, Cancel));

        inner.Length.ShouldBe(0);
    }

    [Fact]
    public async Task Dispose_ConnectionBehindIt_IsFreedToo()
    {
        await using MemoryStream inner = new();
        await using ConnectionStream stream = new(inner);

        await stream.DisposeAsync();

        inner.CanRead.ShouldBeFalse();
    }

    [Fact]
    public async Task Stream_CallsThatBlockOrGoBack_AreNotSupported()
    {
        await using MemoryStream inner = new([1]);
        await using ConnectionStream stream = new(inner);

        (stream.CanRead, stream.CanSeek, stream.CanWrite).ShouldBe((true, false, true));
        Should.Throw<NotSupportedException>(() => stream.Length);
        Should.Throw<NotSupportedException>(() => stream.Position);
        Should.Throw<NotSupportedException>(() => stream.Position = 0);
        Should.Throw<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
        Should.Throw<NotSupportedException>(() => stream.SetLength(0));
        Should.Throw<NotSupportedException>(() => stream.Write([1], 0, 1));
        Should.Throw<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
        Should.Throw<NotSupportedException>(stream.Flush);
        await stream.FlushAsync(Cancel);
    }
}
