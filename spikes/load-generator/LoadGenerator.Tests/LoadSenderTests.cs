using Shouldly;
using Xunit;

namespace Spruit.Spikes.LoadGenerator.Tests;

public sealed class LoadSenderTests
{
    private readonly FakeClock _clock = new();

    [Fact]
    public async Task SendAsync_NoExpiry_SendsEveryEventInBatches()
    {
        var sink = new FakeSink(capacity: 4);

        LoadOutcome outcome = await SendLoadAsync(sink, start: 10, count: 10, expires: null);

        outcome.Accepted.ShouldBe(10);
        outcome.Stop.ShouldBe(LoadStop.None);
        sink.Sent.ShouldBe([10, 11, 12, 13, 14, 15, 16, 17, 18, 19]);
        sink.Batches.ShouldBe(3);
    }

    [Fact]
    public async Task SendAsync_BatchEventsGiven_LimitsEachBatch()
    {
        var sink = new FakeSink(capacity: 4);

        LoadOutcome outcome = await LoadSender.SendAsync(sink, 1, 0, 8, 2, null, _clock);

        outcome.Accepted.ShouldBe(8);
        sink.Batches.ShouldBe(4);
    }

    [Fact]
    public async Task SendAsync_ExpiresWhileABatchIsMade_DoesNotSendIt()
    {
        DateTimeOffset expires = _clock.Now.AddSeconds(1);
        // The clock passes the expiry while the second batch is being filled.
        var sink = new FakeSink(capacity: 4) { OnAdd = index => _clock.Now = index == 6 ? expires : _clock.Now };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: expires);

        outcome.Accepted.ShouldBe(4);
        outcome.InDoubtFirst.ShouldBeNull();
        outcome.Stop.ShouldBe(LoadStop.ExpiredWhileMaking);
        sink.Sent.ShouldBe([0, 1, 2, 3]);
    }

    [Fact]
    public async Task SendAsync_ExpiryTimerFiredWhileUtcIsEarlier_DoesNotDispatch()
    {
        DateTimeOffset expires = _clock.Now.AddHours(1);
        // The timer fires while the second batch is filled; UTC stays before the expiry, as after a
        // clock adjustment.
        var sink = new FakeSink(capacity: 4) { OnAdd = index => FireAt(index, 6) };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: expires);

        sink.Sent.ShouldBe([0, 1, 2, 3]);
        outcome.Accepted.ShouldBe(4);
        outcome.Stop.ShouldBe(LoadStop.TimerFiredWhileMaking);
    }

    [Fact]
    public async Task SendAsync_SendCancelledAtTheExpiry_InDoubtAndTold()
    {
        DateTimeOffset expires = _clock.Now.AddHours(1);
        var sink = new FakeSink(capacity: 4) { CancelOnBatch = 2 };
        sink.OnSend = () => FireAt(sink.Batches, 2);

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: expires);

        outcome.Accepted.ShouldBe(4);
        outcome.Stop.ShouldBe(LoadStop.SendCancelledAtExpiry);
        outcome.InDoubtFirst.ShouldBe(4);
        outcome.InDoubtLast.ShouldBe(7);
    }

    [Fact]
    public async Task SendAsync_ExpiredBeforeABatch_StopsBeforeMakingIt()
    {
        var sink = new FakeSink(capacity: 4);

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: _clock.Now);

        outcome.Accepted.ShouldBe(0);
        sink.Batches.ShouldBe(0);
        outcome.Stop.ShouldBe(LoadStop.ExpiredBeforeBatch);
    }

    [Fact]
    public async Task SendAsync_ExpiryBeyondTheLongestTimer_SendsEveryEvent()
    {
        var sink = new FakeSink(capacity: 4);

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 4, expires: _clock.Now.AddDays(365));

        outcome.ShouldBe(new LoadOutcome(4, null, null, LoadStop.None));
        _clock.Delays.ShouldBe([TimeSpan.FromDays(49)]);
    }

    [Fact]
    public async Task SendAsync_NearExpiry_EachBatchsTimerRunsUntilIt()
    {
        // Ten minutes pass while the first batch is filled.
        var sink = new FakeSink(capacity: 4)
        {
            OnAdd = index => _clock.Now = index == 0 ? _clock.Now.AddMinutes(10) : _clock.Now,
        };

        await SendLoadAsync(sink, start: 0, count: 8, expires: _clock.Now.AddHours(1));

        _clock.Delays.ShouldBe([TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(50)]);
    }

    [Theory]
    [InlineData(12, LoadStop.ExpiredBeforeBatch)]
    [InlineData(4, LoadStop.None)]
    public async Task SendAsync_TimerFiresDuringASendThatSucceeds_CountsItAndStopsIfEventsAreLeft(
        long count,
        object stop
    )
    {
        // UTC stays before the expiry, as after a clock adjustment.
        var sink = new FakeSink(capacity: 4) { OnSend = () => _clock.FireTimers() };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count, expires: _clock.Now.AddHours(1));

        outcome.ShouldBe(new LoadOutcome(4, null, null, (LoadStop)stop));
        sink.Sent.ShouldBe([0, 1, 2, 3]);
    }

    [Fact]
    public async Task SendAsync_SendFails_RecordsTheBatchInDoubt()
    {
        var sink = new FakeSink(capacity: 4) { FailOnBatch = 2 };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: null);

        outcome.Accepted.ShouldBe(4);
        outcome.InDoubtFirst.ShouldBe(4);
        outcome.InDoubtLast.ShouldBe(7);
        outcome.Stop.ShouldBe(LoadStop.SendFailed);
        outcome.Error.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task SendAsync_CreateFailsAfterASend_KeepsTheProgress()
    {
        var sink = new FakeSink(capacity: 4) { FailCreateOnBatch = 2 };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: null);

        outcome.Accepted.ShouldBe(4);
        outcome.InDoubtFirst.ShouldBeNull();
        outcome.Stop.ShouldBe(LoadStop.MakeFailed);
        outcome.Error.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task SendAsync_FillFailsAfterASend_KeepsTheProgress()
    {
        var sink = new FakeSink(capacity: 4) { OnAdd = index => ThrowAt(index, 5) };

        LoadOutcome outcome = await SendLoadAsync(sink, start: 0, count: 12, expires: null);

        outcome.Accepted.ShouldBe(4);
        outcome.Stop.ShouldBe(LoadStop.MakeFailed);
        sink.Disposed.ShouldBe(2);
    }

    [Fact]
    public void End_Overflow_RefusedBeforeSending() =>
        Should.Throw<UsageException>(() => LoadSender.End(long.MaxValue - 1, 10, 1));

    [Fact]
    public void End_EndingAtTheLargestValue_Accepted() =>
        LoadSender.End(long.MaxValue - 10, 10, 1).ShouldBe(long.MaxValue);

    [Theory]
    [InlineData(-1L, 1L, 1)]
    [InlineData(0L, 0L, 1)]
    [InlineData(0L, 1L, 0)]
    public void End_ValueBelowTheLeast_Refused(long start, long count, int batchEvents) =>
        Should.Throw<UsageException>(() => LoadSender.End(start, count, batchEvents));

    [Fact]
    public void End_IsStartPlusCount() => LoadSender.End(10, 5, 1).ShouldBe(15);

    [Theory]
    [InlineData(100L, 110L, 10L, 10L, false, "sent")]
    [InlineData(-1L, 9L, 10L, 10L, false, "sent")]
    [InlineData(100L, 112L, 10L, 10L, false, "sent")]
    [InlineData(100L, 109L, 10L, 10L, false, "mismatch")]
    [InlineData(100L, 106L, 6L, 10L, false, "incomplete")]
    [InlineData(null, 110L, 10L, 10L, false, "unverifiable")]
    [InlineData(100L, null, 10L, 10L, false, "unverifiable")]
    [InlineData(100L, 110L, 10L, 10L, true, "unverifiable")]
    public void Verification_ChecksTheGrowth(
        long? before,
        long? after,
        long accepted,
        long requested,
        bool inDoubt,
        string status
    ) => LoadVerification.Check(before, after, accepted, requested, inDoubt).Status.ShouldBe(status);

    [Fact]
    public void Verification_FullLoadAcrossASequenceHole_IsNotAMismatch() =>
        LoadVerification.Check(100, 112, 10, 10, false).Status.ShouldNotBe("mismatch", StringComparer.Ordinal);

    [Fact]
    public void Verification_ExpiredPartialLoad_IsNeverSent() =>
        LoadVerification.Check(100, 106, 6, 10, false).Status.ShouldBe(LoadVerification.Incomplete);

    [Fact]
    public void Verification_Sent_GivesTheSequenceRange() =>
        LoadVerification.Check(100, 110, 10, 10, false).ShouldBe(("sent", 101L, 110L));

    [Fact]
    public async Task Run_ReservesTheManifestBeforeAnythingElse()
    {
        var log = new List<string>();
        var target = new FakeTarget(capacity: 4, log);

        await RunAsync(target, log, count: 8);

        log[0].ShouldBe("reserve");
        log.ShouldBe(["reserve", "lookup", "create", "send", "create", "send", "lookup", "write"]);
    }

    [Fact]
    public async Task Run_FinalLookupFails_KeepsTheOutcomeAndWritesTheManifest()
    {
        var log = new List<string>();
        var target = new FakeTarget(capacity: 4, log) { FailLookup = 2 };

        LoadRunResult result = await RunAsync(target, log, count: 8);

        result.Outcome.Accepted.ShouldBe(8);
        result.After.ShouldBeNull();
        result.LookupFailure.ShouldNotBeNull().ShouldContain("TimeoutException");
        result.Verification.ShouldBe(LoadVerification.Unverifiable);
        log.Count(entry => string.Equals(entry, "write", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task Run_FirstLookupFails_StillSendsAndRecordsIt()
    {
        var log = new List<string>();
        var target = new FakeTarget(capacity: 4, log) { FailLookup = 1 };

        LoadRunResult result = await RunAsync(target, log, count: 8);

        result.Outcome.Accepted.ShouldBe(8);
        result.Before.ShouldBeNull();
        result.Verification.ShouldBe(LoadVerification.Unverifiable);
    }

    [Fact]
    public async Task Run_CreateFailsAfterASend_ManifestKeepsTheProgress()
    {
        var log = new List<string>();
        var target = new FakeTarget(capacity: 4, log) { FailCreateOnBatch = 2 };

        LoadRunResult result = await RunAsync(target, log, count: 12);

        result.Outcome.Accepted.ShouldBe(4);
        result.Outcome.Stop.ShouldBe(LoadStop.MakeFailed);
        result.Verification.ShouldBe(LoadVerification.Incomplete);
        target.Written.ShouldNotBeNull().ShouldContain("accepted 4");
    }

    [Fact]
    public async Task Run_FullLoad_IsSentWithItsRange()
    {
        var log = new List<string>();
        var target = new FakeTarget(capacity: 4, log);

        LoadRunResult result = await RunAsync(target, log, count: 8);

        result.Verification.ShouldBe(LoadVerification.Sent);
        result.ExpectedFirst.ShouldBe(101);
        result.ExpectedLast.ShouldBe(108);
    }

    private Task<LoadRunResult> RunAsync(FakeTarget target, List<string> log, long count) =>
        LoadRun.RunAsync(
            target,
            () =>
            {
                log.Add("reserve");
                return new FakeManifest(target, log);
            },
            1,
            0,
            count,
            int.MaxValue,
            null,
            _clock,
            r => $"accepted {r.Outcome.Accepted}"
        );

    private void FireAt(long index, long at)
    {
        if (index == at)
        {
            _clock.FireTimers();
        }
    }

    private static void ThrowAt(long index, long at)
    {
        if (index == at)
        {
            throw new InvalidOperationException("the event could not be added");
        }
    }

    private Task<LoadOutcome> SendLoadAsync(FakeSink sink, long start, long count, DateTimeOffset? expires) =>
        LoadSender.SendAsync(sink, 1, start, count, int.MaxValue, expires, _clock);

    private class FakeSink(int capacity) : ILoadSink
    {
        public List<long> Sent { get; } = [];

        public int Batches { get; private set; }

        public int Disposed { get; private set; }

        public int FailOnBatch { get; init; }

        public int FailCreateOnBatch { get; init; }

        public int CancelOnBatch { get; init; }

        public Action<long>? OnAdd { get; init; }

        public Action? OnSend { get; set; }

        public virtual Task<ILoadBatch> CreateBatchAsync(CancellationToken cancellationToken)
        {
            Batches++;
            if (Batches == FailCreateOnBatch)
            {
                throw new InvalidOperationException("the batch could not be made");
            }
            return Task.FromResult<ILoadBatch>(new FakeBatch(this, capacity, Batches));
        }

        protected virtual void Log(string entry) { }

        private sealed class FakeBatch(FakeSink sink, int capacity, int number) : ILoadBatch
        {
            private readonly List<long> _events = [];

            public int Count => _events.Count;

            public bool TryAdd(GeneratedEvent generated)
            {
                if (_events.Count == capacity)
                {
                    return false;
                }
                sink.OnAdd?.Invoke(generated.Index);
                _events.Add(generated.Index);
                return true;
            }

            public Task SendAsync(CancellationToken cancellationToken)
            {
                sink.Log("send");
                if (number == sink.FailOnBatch)
                {
                    throw new TimeoutException("no answer");
                }
                // Where a test fires the expiry timer while the send is in flight.
                sink.OnSend?.Invoke();
                if (number == sink.CancelOnBatch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                sink.Sent.AddRange(_events);
                return Task.CompletedTask;
            }

            public void Dispose() => sink.Disposed++;
        }
    }

    /// <summary>A sink that also answers lookups: from sequence number 100, growing as events are sent.</summary>
    private sealed class FakeTarget(int capacity, List<string> log) : FakeSink(capacity), ILoadTarget
    {
        private int _lookups;

        public int FailLookup { get; init; }

        public string? Written { get; set; }

        public override Task<ILoadBatch> CreateBatchAsync(CancellationToken cancellationToken)
        {
            log.Add("create");
            return base.CreateBatchAsync(cancellationToken);
        }

        public Task<long> LastSequenceAsync(CancellationToken cancellationToken)
        {
            log.Add("lookup");
            _lookups++;
            return _lookups == FailLookup
                ? throw new TimeoutException("no answer")
                : Task.FromResult(100L + Sent.Count);
        }

        protected override void Log(string entry) => log.Add(entry);
    }

    /// <summary>The manifest: logs its write and keeps the text on the target.</summary>
    private sealed class FakeManifest(FakeTarget target, List<string> log) : IManifestWriter
    {
        public void Write(string text)
        {
            log.Add("write");
            target.Written = text;
        }

        public void Dispose() { }
    }
}

/// <summary>A clock that moves, and whose timers fire, only when a test says so.</summary>
internal sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public List<FakeTimer> Timers { get; } = [];

    /// <summary>The delay asked of each timer.</summary>
    public List<TimeSpan> Delays { get; } = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(callback, state);
        Timers.Add(timer);
        Delays.Add(dueTime);
        return timer;
    }

    /// <summary>Fires every timer created so far, as if its time had come.</summary>
    public void FireTimers()
    {
        foreach (FakeTimer timer in Timers.ToArray())
        {
            timer.Fire();
        }
    }

    internal sealed class FakeTimer(TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;

        public void Fire()
        {
            if (!_disposed)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
