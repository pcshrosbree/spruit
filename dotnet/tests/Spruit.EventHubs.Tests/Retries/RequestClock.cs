using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// A clock for one request. It stands still until a test moves it. The request makes one timer for each of its waits, as the last
/// thing before it waits. So a new timer says that it does.
/// </summary>
internal sealed class RequestClock : TimeProvider, IDisposable
{
    private readonly SemaphoreSlim _made = new(0);
    private Action? _run;
    private RequestTimer? _timer;

    /// <summary>The time now.</summary>
    public TimeSpan Now { get; set; }

    /// <summary>When the timer of the present wait is due. Null for never.</summary>
    public TimeSpan? Due { get; private set; }

    /// <summary>The times for which a timer was set, in order.</summary>
    public List<TimeSpan> Set { get; } = [];

    /// <summary>The time of day at the beginning.</summary>
    public static DateTimeOffset Start { get; } = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    /// <summary>By how much somebody has set the time of day anew. No wait is longer or shorter for it.</summary>
    public TimeSpan SetAnewBy { get; set; }

    /// <summary>What happens before a timer is made.</summary>
    public Action? OnTimer { get; set; }

    /// <summary>What happens when a timer is no longer needed.</summary>
    public Action? OnTimerOver { get; set; }

    /// <summary>What happens at each look at the time of day, before whoever looks goes on.</summary>
    public Action? OnTimeOfDay { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        DateTimeOffset now = Start + Now + SetAnewBy;
        OnTimeOfDay?.Invoke();
        return now;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>What happens right after the next look at this clock, before whoever looks goes on. Once.</summary>
    public Action? AfterNextLook { get; set; }

    public override long GetTimestamp()
    {
        long now = Now.Ticks;
        Action? then = AfterNextLook;
        AfterNextLook = null;
        then?.Invoke();
        return now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        OnTimer?.Invoke();
        _run = () => callback(state);
        RequestTimer timer = new(this);
        _timer = timer;
        timer.Change(dueTime, period);
        _made.Release();
        return timer;
    }

    /// <summary>Comes back when the request waits anew or is over. If it does neither, the test fails after two minutes of real time.</summary>
    /// <returns>False if it is over.</returns>
    public async Task<bool> WaitsAnewAsync(Task run)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        Task<bool> made = _made.WaitAsync(TimeSpan.FromMinutes(2), stop.Token);
#pragma warning disable VSTHRD003 // The request needs no thread of the test's.
        if (await Task.WhenAny(run, made) == run)
#pragma warning restore VSTHRD003
        {
            await stop.CancelAsync();
            return false;
        }
        (await made).ShouldBeTrue("the request neither waits anew nor ends");
        return true;
    }

    /// <summary>Forgets the waits until now, also those that nobody has asked about.</summary>
    public void ForgetWaits()
    {
        while (_made.Wait(0)) { }
    }

    /// <summary>The timer that was made last, for a test in which another request makes one of its own meanwhile.</summary>
    /// <returns>Runs it.</returns>
    public Action TimerOfNow() => _run.ShouldNotBeNull();

    /// <summary>Runs the timer.</summary>
    /// <returns>False if it was set again, so that the wait goes on.</returns>
    public bool Fire()
    {
        // The next wait can make a timer of its own meanwhile, on another thread.
        RequestTimer timer = _timer.ShouldNotBeNull();
        int before = timer.Changes;
        _run.ShouldNotBeNull()();
        return timer.Changes == before;
    }

    public void Dispose() => _made.Dispose();

    private sealed class RequestTimer(RequestClock clock) : ITimer
    {
        public int Changes { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Changes++;
            clock.Set.Add(dueTime);
            clock.Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.Now + dueTime;
            return true;
        }

        public void Dispose()
        {
            clock.Due = null;
            clock.OnTimerOver?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
