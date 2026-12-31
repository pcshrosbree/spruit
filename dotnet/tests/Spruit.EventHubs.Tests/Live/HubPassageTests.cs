using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Transport;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

#pragma warning disable VSTHRD003 // The test starts these tasks itself.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The library hears that a read or a write is over only if it is. What a test can bring about is a stream that fails at a certain step, and not a
/// real lack of memory.
/// </summary>
public sealed class HubPassageTests : IDisposable
{
    private readonly SetClock _clock = new();
    private readonly StepStream _stream = new();
    private readonly HubSilence _silence;
    private readonly HubTransport _transport;
    private readonly TransportAsyncCallbackArgs _args = new();
    private int _broken;
    private Exception? _reason;
    private bool _lacksMemory;
    private int _called;

    /// <summary>What ending the connection throws, or null.</summary>
    private Exception? _breaksWith;

    public HubPassageTests()
    {
        _silence = new HubSilence(_clock, () => { });
        _transport = new HubTransport(_stream, _silence, (failure, lacksMemory) =>
        {
            _broken++;
            _reason = failure;
            _lacksMemory = lacksMemory;
            if (_breaksWith is not null)
            {
                throw _breaksWith;
            }
        });
        _args.CompletedCallback = _ => _called++;
        _args.BytesTransfered = 7;
    }

#pragma warning disable CA2201 // The test stands in for .NET, which throws it.
    private static OutOfMemoryException Lack() => new();

    /// <summary>One, or another exception with one inside. That shows as little whether the stream still uses the memory.</summary>
    private static Exception Lack(bool isInside) => isInside ? new IOException("made up", Lack()) : Lack();
#pragma warning restore CA2201

    public void Dispose()
    {
        _silence.Dispose();
        _stream.Dispose();
    }

    private bool Begin(bool writes)
    {
        if (writes)
        {
            _args.SetBuffer([new ByteBuffer([1, 2], 0, 2), new ByteBuffer([3], 0, 1)]);
            return _transport.WriteAsync(_args);
        }
        _args.SetBuffer(new byte[4], 1, 3);
        return _transport.ReadAsync(_args);
    }

    /// <summary>The library has heard nothing, by a call or in its arguments, and the connection has been ended.</summary>
    private void ShouldHaveBrokenInSilence() =>
        (_broken, _called, _args.BytesTransfered, _args.Exception).ShouldBe((1, 0, 7, null));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Begin_NobodyCanBeCalledWhenItIsDone_EndsTheConnectionAndTellsTheLibraryNothing(
        bool writes,
        bool lacksMemory
    )
    {
        _stream.Work.RegisteringFailsWith = lacksMemory ? Lack() : new InvalidOperationException();

        Begin(writes).ShouldBeTrue();

        ShouldHaveBrokenInSilence();
        (_reason, _lacksMemory).ShouldBe((_stream.Work.RegisteringFailsWith, lacksMemory));
    }

    /// <summary>The write can still read from the array, so nobody else may get it.</summary>
    [Fact]
    public void Write_NobodyCanBeCalledWhenItIsDone_KeepsTheArrayAsItIs()
    {
        _stream.Work.RegisteringFailsWith = Lack();

        Begin(writes: true).ShouldBeTrue();

        _stream.Array.ShouldNotBeNull()[..3].ShouldBe([1, 2, 3]);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void Begin_ItEndsWithALackOfMemory_EndsTheConnectionAndTellsTheLibraryNothing(
        bool writes,
        bool comesLater,
        bool isInside
    )
    {
        Exception failure = Lack(isInside);
        if (!comesLater)
        {
            _stream.Work.Fail(failure);
        }

        Begin(writes).ShouldBeTrue();
        if (comesLater)
        {
            _broken.ShouldBe(0);
            _stream.Work.Fail(failure);
        }

        ShouldHaveBrokenInSilence();
        (_reason, _lacksMemory).ShouldBe((failure, true));
        if (writes)
        {
            // Whether the write has ended, nobody knows. So nobody else may get its array.
            _stream.Array.ShouldNotBeNull()[..3].ShouldBe([1, 2, 3]);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Begin_MemoryIsLackingInTheCallOfTheStream_EndsTheConnectionAndTellsTheLibraryNothing(
        bool writes,
        bool isInside
    )
    {
        _stream.BeginsWith = Lack(isInside);

        Begin(writes).ShouldBeTrue();

        ShouldHaveBrokenInSilence();
        (_reason, _lacksMemory).ShouldBe((_stream.BeginsWith, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Begin_TheStreamRefuses_IsAFailureForTheLibrary(bool writes)
    {
        ObjectDisposedException failure = new("stream");
        _stream.BeginsWith = failure;

        Begin(writes).ShouldBeFalse();

        (_broken, _called, _args.BytesTransfered, _args.CompletedSynchronously).ShouldBe((0, 0, 0, true));
        _args.Exception.ShouldBe(failure);
    }

    /// <summary>The array was the write's alone, and the write has not begun.</summary>
    [Fact]
    public void Write_TheStreamRefuses_LeavesNothingInTheArray()
    {
        _stream.BeginsWith = new ObjectDisposedException("stream");

        Begin(writes: true).ShouldBeFalse();

        _stream.Array.ShouldNotBeNull().ShouldAllBe(left => left == 0);
    }

    /// <summary>It gets the same arguments, so an answer to the second would be one to the first.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Begin_AnotherIsUnderWay_EndsTheConnectionAndLeavesTheFirstAlone(bool writes)
    {
        Begin(writes).ShouldBeTrue();
        int begun = _stream.Begun;

        (writes ? _transport.WriteAsync(_args) : _transport.ReadAsync(_args)).ShouldBeTrue();

        ShouldHaveBrokenInSilence();
        (_reason, _lacksMemory).ShouldBe((null, false));
        _stream.Begun.ShouldBe(begun);
        _stream.Work.Succeed(3);
        (_called, _args.BytesTransfered, _args.Exception).ShouldBe((1, 3, null));
    }

    /// <summary>
    /// The read ends, and the library begins the next one with the same arguments, before the first call is back. That call must not touch them any more.
    /// </summary>
    [Fact]
    public void Begin_NextOneIsDoneBeforeTheCallIsBack_LeavesItsArgumentsAlone()
    {
        StepWork first = _stream.Work;
        StepWork second = new();
        second.Succeed(2);
        bool? isUnderWay = null;
        _args.CompletedCallback = _ =>
        {
            _stream.Work = second;
            isUnderWay = Begin(writes: false);
        };
        first.AfterRegistering = () => first.Succeed(1);

        Begin(writes: false).ShouldBeTrue();

        (isUnderWay, _args.CompletedSynchronously, _args.BytesTransfered).ShouldBe((false, true, 2));
    }

    [Fact]
    public void Begin_AReadAndAWrite_AreUnderWayTogether()
    {
        StepWork read = _stream.Work;
        StepWork write = new();
        Begin(writes: false).ShouldBeTrue();
        _stream.Work = write;
        TransportAsyncCallbackArgs others = new() { CompletedCallback = _ => _called++ };
        others.SetBuffer([1], 0, 1);

        _transport.WriteAsync(others).ShouldBeTrue();

        (_broken, _called, _stream.Begun).ShouldBe((0, 0, 2));
        write.Succeed(1);
        (_called, others.BytesTransfered, _args.BytesTransfered).ShouldBe((1, 1, 7));
        read.Succeed(2);
        (_broken, _called, _args.BytesTransfered).ShouldBe((0, 2, 2));
    }

    /// <summary>An exception must not get to the library: it would take what it has given for free.</summary>
    [Fact]
    public void Begin_EndingTheConnectionFails_DoesNotFail()
    {
        _breaksWith = Lack();
        _stream.Work.RegisteringFailsWith = Lack();

        Begin(writes: false).ShouldBeTrue();

        ShouldHaveBrokenInSilence();
    }

    /// <summary>The library begins the next one from its callback. It must find room, and its own arguments.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Begin_FromTheCallback_IsTheNextOne(bool writes)
    {
        StepWork first = _stream.Work;
        StepWork second = new();
        bool isUnderWay = false;
        _args.CompletedCallback = _ =>
        {
            if (++_called == 1)
            {
                _stream.Work = second;
                isUnderWay = Begin(writes);
            }
        };
        Begin(writes).ShouldBeTrue();

        first.Succeed(1);

        (isUnderWay, _broken, _called).ShouldBe((true, 0, 1));
        second.Succeed(2);
        (_broken, _called, _args.BytesTransfered).ShouldBe((0, 2, writes ? 3 : 2));
    }

    /// <summary>
    /// This is Spruit's own part, and one piece of bytes. What the stream of a real connection needs is not in it. The runtime can take memory for itself on this thread, so the
    /// least of several rounds counts. Each round covers 1,000 calls, so an allocation in every 200th call shows in every round.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Begin_OnceWarm_TakesNoMemory(bool writes)
    {
        byte[] bytes = new byte[4];
        long least = long.MaxValue;
        // The first round makes it warm.
        for (int round = 0; round <= 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                _stream.Work.Renew();
                _args.SetBuffer(bytes, 0, 4);
                _ = writes ? _transport.WriteAsync(_args) : _transport.ReadAsync(_args);
                _stream.Work.Succeed(1);
            }
            long taken = GC.GetAllocatedBytesForCurrentThread() - before;
            least = round == 0 ? least : Math.Min(least, taken);
        }

        (_called, _broken, least).ShouldBe((6000, 0, 0));
    }

    /// <summary>
    /// Whoever opens a connection waits for its end, and not for the library alone. If memory was lacking, they hear of that and not of a broken connection.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Open_NobodyCanBeCalledWhenAReadIsDone_SaysWhyAndCloses(bool lacksMemory, bool isInside)
    {
        using StepStream stream = new() { WritesAtOnce = true };
        Exception failure = lacksMemory ? Lack(isInside) : new InvalidOperationException();
        stream.Work.RegisteringFailsWith = failure;

        Task<HubConnectionOpening> opening = HubConnection
            .OpenAsync(stream, "hub.example", 1, _clock, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);

        if (lacksMemory)
        {
            OutOfMemoryException heard = await Should.ThrowAsync<OutOfMemoryException>(() => opening);
            // Of one inside another exception, nothing travels on.
            heard.ShouldNotBe(failure.InnerException);
            ReferenceEquals(heard, failure).ShouldBe(!isInside);
        }
        else
        {
            (await opening).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
        }
        stream.IsClosed.ShouldBeTrue();
    }

    /// <summary>A read or a write that ends when the test says so, on the test's thread.</summary>
    private sealed class StepWork : IValueTaskSource<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<int> _core;

        /// <summary>What it throws if somebody wants to be called at its end, or null.</summary>
        public Exception? RegisteringFailsWith { get; set; }

        /// <summary>Runs before the call that registers is back.</summary>
        public Action? AfterRegistering { get; set; }

        public short Version => _core.Version;

        public void Renew() => _core.Reset();

        public void Succeed(int count) => _core.SetResult(count);

        public void Fail(Exception failure) => _core.SetException(failure);

        public int GetResult(short token) => _core.GetResult(token);

        void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags
        )
        {
            if (RegisteringFailsWith is not null)
            {
                throw RegisteringFailsWith;
            }
            _core.OnCompleted(continuation, state, token, flags);
            AfterRegistering?.Invoke();
        }
    }

    /// <summary>A stream of which each step can fail.</summary>
    private sealed class StepStream : MemoryStream
    {
        /// <summary>What the next read or write is.</summary>
        public StepWork Work { get; set; } = new();

        /// <summary>What the call that begins one throws, or null.</summary>
        public Exception? BeginsWith { get; set; }

        /// <summary>Whether a write is done as soon as it begins.</summary>
        public bool WritesAtOnce { get; init; }

        public int Begun { get; private set; }

        /// <summary>The array itself that the last write came from.</summary>
        public byte[]? Array { get; private set; }

        public bool IsClosed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Begin();
            return new ValueTask<int>(Work, Work.Version);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Array = MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> whole) ? whole.Array : null;
            Begin();
            return WritesAtOnce ? default : new ValueTask(Work, Work.Version);
        }

        private void Begin()
        {
            Begun++;
            if (BeginsWith is not null)
            {
                throw BeginsWith;
            }
        }

        protected override void Dispose(bool disposing)
        {
            IsClosed = true;
            base.Dispose(disposing);
        }
    }
}
