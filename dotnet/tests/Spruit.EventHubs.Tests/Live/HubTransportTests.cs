using System.Runtime.InteropServices;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Transport;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

#pragma warning disable VSTHRD003 // The test completes these tasks itself.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>How the AMQP library reads and writes over a stream of ours.</summary>
public sealed class HubTransportTests : IDisposable
{
    private readonly SetClock _clock = new();
    private readonly ToldStream _stream = new();
    private readonly HubSilence _silence;
    private readonly HubTransport _transport;
    private readonly TransportAsyncCallbackArgs _args = new();
    private readonly SemaphoreSlim _called = new(0);
    private int _silent;
    private int _broken;

    /// <summary>The thread that is in a call for a read, or 0.</summary>
    private int _reads;
    private bool _isCalledInTheCall;

    public HubTransportTests()
    {
        _silence = new HubSilence(_clock, () => _silent++);
        _transport = new HubTransport(_stream, _silence, (_, _) => _broken++);
        _args.CompletedCallback = _ =>
        {
            _isCalledInTheCall |= _reads == Environment.CurrentManagedThreadId;
            _called.Release();
        };
        // The library uses its arguments again, so it can be left from the last time.
        _args.CompletedSynchronously = true;
        _args.BytesTransfered = 7;
    }

    public void Dispose()
    {
        _broken.ShouldBe(0);
        _silence.Dispose();
        _stream.Dispose();
        _called.Dispose();
    }

    /// <summary>Waits for the callback, and fails if it has come twice by then.</summary>
    private async Task CalledAsync()
    {
        (await _called.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken)).ShouldBeTrue();
        _called.CurrentCount.ShouldBe(0);
    }

    /// <summary>Whether bytes count as a sign of life: 119 seconds later, the two minutes are over only if they do not.</summary>
    private bool WasHeard()
    {
        _clock.Advance(TimeSpan.FromSeconds(119));
        return _silent == 0;
    }

    private bool Read()
    {
        _args.SetBuffer(new byte[4], 1, 3);
        _reads = Environment.CurrentManagedThreadId;
        bool isUnderWay = _transport.ReadAsync(_args);
        _reads = 0;
        return isUnderWay;
    }

    [Fact]
    public void Read_BytesThatAreThere_AreGivenAtOnceAndCountAsASignOfLife()
    {
        _args.CompletedSynchronously = false;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _stream.Reading.SetResult(2);

        Read().ShouldBeFalse();

        (_args.BytesTransfered, _args.CompletedSynchronously, _args.Exception, _called.CurrentCount).ShouldBe(
            (2, true, null, 0)
        );
        _args.Buffer.ShouldBe([0, 1, 2, 0]);
        _stream.Room.ShouldBe(3);
        WasHeard().ShouldBeTrue();
    }

    [Fact]
    public async Task Read_BytesThatComeLater_AreToldByTheCallback()
    {
        Read().ShouldBeTrue();
        _called.CurrentCount.ShouldBe(0);
        _clock.Advance(TimeSpan.FromSeconds(1));

        _stream.Reading.SetResult(3);

        await CalledAsync();
        (_args.BytesTransfered, _args.CompletedSynchronously, _args.Exception).ShouldBe((3, false, null));
        _args.Buffer.ShouldBe([0, 1, 2, 3]);
        WasHeard().ShouldBeTrue();
    }

    /// <summary>The timer is late. The bytes could hold the hub's own end of the connection, and must not count any more.</summary>
    [Fact]
    public void Read_BytesAfterTheTimeWasUp_AreAFailure()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        clock.Now = HubSilence.Limit;
        _stream.Reading.SetResult(2);
        _args.SetBuffer(new byte[4], 1, 3);

        new HubTransport(_stream, silence, (_, _) => _broken++).ReadAsync(_args).ShouldBeFalse();

        (_args.BytesTransfered, _silent).ShouldBe((0, 1));
        _args.Exception.ShouldBeOfType<IOException>();
    }

    [Fact]
    public void Read_End_IsNoSignOfLife()
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        _stream.Reading.SetResult(0);

        Read().ShouldBeFalse();

        _args.BytesTransfered.ShouldBe(0);
        WasHeard().ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_Failure_IsGivenToTheLibraryAndIsNoSignOfLife(bool comesLater)
    {
        IOException failure = new("broken");
        _clock.Advance(TimeSpan.FromSeconds(1));
        if (!comesLater)
        {
            _stream.Reading.SetException(failure);
        }

        Read().ShouldBe(comesLater);
        if (comesLater)
        {
            _stream.Reading.SetException(failure);
            await CalledAsync();
        }

        (_args.BytesTransfered, _args.Exception, _called.CurrentCount).ShouldBe((0, failure, 0));
        WasHeard().ShouldBeFalse();
    }

    [Fact]
    public void Write_OnePiece_IsWrittenAsItIs()
    {
        _args.SetBuffer([9, 1, 2, 9], 1, 2);

        _transport.WriteAsync(_args).ShouldBeFalse();

        _stream.Written.ShouldHaveSingleItem().ShouldBe([1, 2]);
        _args.BytesTransfered.ShouldBe(2);
    }

    [Fact]
    public void Write_SeveralPieces_AreWrittenAtOnceAndInOrder()
    {
        _args.SetBuffer([new ByteBuffer([1, 2], 0, 2), new ByteBuffer([9, 3, 9], 1, 1), new ByteBuffer([4, 5], 0, 2)]);

        _transport.WriteAsync(_args).ShouldBeFalse();

        _stream.Written.ShouldHaveSingleItem().ShouldBe([1, 2, 3, 4, 5]);
        _args.BytesTransfered.ShouldBe(5);
    }

    /// <summary>A token can be among the pieces, and the array goes back to a pool that the whole program shares.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Write_SeveralPieces_LeavesNothingInTheArray(bool fails)
    {
        _stream.Writing = fails ? Task.FromException(new IOException("broken")) : Task.CompletedTask;
        _args.SetBuffer([new ByteBuffer([1, 2], 0, 2), new ByteBuffer([3], 0, 1)]);

        _transport.WriteAsync(_args).ShouldBeFalse();

        _stream.Written.ShouldHaveSingleItem().ShouldBe([1, 2, 3]);
        _stream.Array.ShouldNotBeNull().ShouldAllBe(left => left == 0);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task Write_ThatTakesTime_IsToldByTheCallback(bool fails, int pieces)
    {
        TaskCompletionSource writing = new();
        IOException failure = new("broken");
        _stream.Writing = writing.Task;
        if (pieces == 1)
        {
            _args.SetBuffer([1, 2], 0, 2);
        }
        else
        {
            _args.SetBuffer([new ByteBuffer([1], 0, 1), new ByteBuffer([2], 0, 1)]);
        }

        _transport.WriteAsync(_args).ShouldBeTrue();
        _called.CurrentCount.ShouldBe(0);
        if (fails)
        {
            writing.SetException(failure);
        }
        else
        {
            writing.SetResult();
        }

        await CalledAsync();
        _args.CompletedSynchronously.ShouldBeFalse();
        _stream.Written.ShouldHaveSingleItem().ShouldBe([1, 2]);
        _args.BytesTransfered.ShouldBe(fails ? 0 : 2);
        _args.Exception.ShouldBe(fails ? failure : null);
    }

    [Fact]
    public void Write_Failure_IsGivenToTheLibrary()
    {
        IOException failure = new("broken");
        _stream.Writing = Task.FromException(failure);
        _args.SetBuffer([1], 0, 1);

        _transport.WriteAsync(_args).ShouldBeFalse();

        (_args.BytesTransfered, _args.Exception).ShouldBe((0, failure));
    }

    /// <summary>Otherwise the library would keep the thread that it has for as long as bytes are there.</summary>
    [Fact]
    public async Task Read_ManyThatDoNotWait_AreInterruptedByOneThatIsToldLater()
    {
        _stream.Reading.SetResult(1);

        for (int turn = 0; turn < 2; turn++)
        {
            for (int i = 0; i < HubTransport.MostAtOnce; i++)
            {
                Read().ShouldBeFalse();
            }
            Read().ShouldBeTrue();
            await CalledAsync();
            (_args.BytesTransfered, _args.CompletedSynchronously).ShouldBe((1, false));
        }
        // Otherwise it would be the same thread again.
        _isCalledInTheCall.ShouldBeFalse();
    }

    /// <summary>A read that has to wait gives the thread back too, so the count starts anew.</summary>
    [Fact]
    public async Task Read_OneThatWaitsAmongMany_BeginsTheCountAnew()
    {
        TaskCompletionSource<int> atOnce = new();
        atOnce.SetResult(1);
        _stream.Reading = atOnce;
        for (int i = 0; i < HubTransport.MostAtOnce - 1; i++)
        {
            Read().ShouldBeFalse();
        }
        _stream.Reading = new TaskCompletionSource<int>();
        Read().ShouldBeTrue();
        _stream.Reading.SetResult(1);
        await CalledAsync();

        _stream.Reading = atOnce;
        for (int i = 0; i < HubTransport.MostAtOnce; i++)
        {
            Read().ShouldBeFalse();
        }
        Read().ShouldBeTrue();
        await CalledAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CloseOrAbort_Transport_ClosesTheStream(bool aborts)
    {
        _transport.Open();

        if (aborts)
        {
            _transport.Abort();
        }
        else
        {
            _transport.Close();
        }

        _stream.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public void CreateListener_Settings_AreForOneSideOnly() =>
        Should.Throw<NotSupportedException>(() => new HubTransportSettings(_transport).CreateListener());

    /// <summary>A stream that does what the test tells it.</summary>
    private sealed class ToldStream : MemoryStream
    {
        /// <summary>How many bytes the next read gives: 1, 2, 3 and so on.</summary>
        public TaskCompletionSource<int> Reading { get; set; } = new();

        /// <summary>For how many bytes the reader had room.</summary>
        public int Room { get; private set; }

        public List<byte[]> Written { get; } = [];

        /// <summary>The array itself that the last write came from.</summary>
        public byte[]? Array { get; private set; }

        /// <summary>What becomes of a write.</summary>
        public Task Writing { get; set; } = Task.CompletedTask;

        public bool IsClosed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Room = buffer.Length;
            return new ValueTask<int>(GiveAsync(buffer));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Written.Add(buffer.ToArray());
            Array = MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> whole) ? whole.Array : null;
            return new ValueTask(Writing);
        }

        private async Task<int> GiveAsync(Memory<byte> buffer)
        {
            int count = await Reading.Task;
            for (int i = 0; i < count; i++)
            {
                buffer.Span[i] = (byte)(i + 1);
            }
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            base.Dispose(disposing);
        }
    }
}
