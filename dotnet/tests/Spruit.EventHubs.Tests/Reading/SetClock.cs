namespace Spruit.EventHubs.Tests.Reading;

/// <summary>A clock that stands still until a test moves it. Its timers run on the thread that does so.</summary>
internal sealed class SetClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SetTimer> _timers = [];
    private TimeSpan _now;

    /// <summary>How many timers wait for their time now.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>How many timers were made.</summary>
    public int Made { get; private set; }

    /// <summary>The time that each of them was to wait.</summary>
    public List<TimeSpan> Limits { get; } = [];

    /// <summary>It stands for a lack of memory. That exception is for the runtime alone to throw.</summary>
    public const string NoTimer = "There is no timer.";

    /// <summary>The timer with this number cannot be made. The first one has the number 1.</summary>
    public int FailsAt { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now.Ticks;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Made++;
        Limits.Add(dueTime);
        if (Made == FailsAt)
        {
            throw new InvalidOperationException(NoTimer);
        }
        SetTimer timer = new(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves on, and runs what is due by then.</summary>
    public void Advance(TimeSpan by)
    {
        SetTimer[] due;
        lock (_gate)
        {
            _now += by;
            due = [.. _timers.Where(timer => timer.Due <= _now)];
            _timers.RemoveAll(due.Contains);
        }
        foreach (SetTimer timer in due)
        {
            timer.Run();
        }
    }

    private sealed class SetTimer(SetClock clock, Action run) : ITimer
    {
        public TimeSpan Due { get; private set; }

        public void Run() => run();

        /// <summary>Each timer runs once: the reader has no other.</summary>
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = clock._now + dueTime;
                    clock._timers.Add(this);
                }
            }
            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
