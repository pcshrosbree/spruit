namespace Spruit.EventHubs.Tests.Reading;

/// <summary>A clock that stands still until a test moves it. Its timers run on the thread that does so.</summary>
internal sealed class SetClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<SetTimer> _timers = [];
    private TimeSpan _now;
    private int _looks;
    private volatile string? _lookFailsIn;
    private Exception? _nextLookFailsWith;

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

    /// <summary>So long it is until the next timer runs. Null if none waits.</summary>
    public TimeSpan? Next
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count > 0 ? _timers.Min(static timer => timer.Due) - _now : null;
            }
        }
    }

    /// <summary>So long it is until the last timer runs. Null if none waits.</summary>
    public TimeSpan? Last
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count > 0 ? _timers.Max(static timer => timer.Due) - _now : null;
            }
        }
    }

    /// <summary>Whether a timer waits for this moment.</summary>
    public bool WaitsFor(TimeSpan moment) => TimersFor(moment) > 0;

    /// <summary>Whether a timer runs at this moment or before it.</summary>
    public bool WaitsAtMostUntil(TimeSpan moment)
    {
        lock (_gate)
        {
            return _timers.Exists(timer => timer.Due <= moment);
        }
    }

    /// <summary>How many timers run at this moment or before it.</summary>
    public int TimersUntil(TimeSpan moment)
    {
        lock (_gate)
        {
            return _timers.Count(timer => timer.Due <= moment);
        }
    }

    /// <summary>Whether a timer runs at this moment or before it that was made after the first so many.</summary>
    public bool HasNewUntil(TimeSpan moment, int made)
    {
        lock (_gate)
        {
            return _timers.Exists(timer => timer.Number > made && timer.Due <= moment);
        }
    }

    /// <summary>How many timers wait for this moment.</summary>
    public int TimersFor(TimeSpan moment)
    {
        lock (_gate)
        {
            return _timers.Count(timer => timer.Due == moment);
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

    /// <summary>Runs just before that, on the same thread.</summary>
    public Action? OnFails { get; set; }

    /// <summary>Runs when somebody disposes of a timer.</summary>
    public Action? OnDispose { get; set; }

    /// <summary>No timer can be set anew.</summary>
    public bool FailsToSet { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now.Ticks;

    /// <summary>So far ahead somebody has set the time of day. No timer hears of that.</summary>
    public TimeSpan DayIsAhead { get; set; }

    /// <summary>
    /// The next look at the time of day in the method with this name fails, also if that has called another one to look. All other looks go on as ever. If the method
    /// can be called twice, the test has to know which call comes first. Null once it has happened, so a test can check that.
    /// </summary>
    public string? LookFailsIn
    {
        get => _lookFailsIn;
        set => _lookFailsIn = value;
    }

    /// <summary>The next look at the time of day fails with this, whoever looks. Null once it has happened, so a test can check that.</summary>
    public Exception? NextLookFailsWith
    {
        get => _nextLookFailsWith;
        set => _nextLookFailsWith = value;
    }

    /// <summary>So often somebody has asked for the time of day.</summary>
    public int Looks => Volatile.Read(ref _looks);

    public override DateTimeOffset GetUtcNow()
    {
        Interlocked.Increment(ref _looks);
        if (Interlocked.Exchange(ref _nextLookFailsWith, null) is { } failure)
        {
            throw failure;
        }
        if (
            _lookFailsIn is { } method
            && IsIn(method)
            && ReferenceEquals(Interlocked.CompareExchange(ref _lookFailsIn, null, method), method)
        )
        {
            throw new InvalidOperationException(NoTimer);
        }
        return DateTimeOffset.UnixEpoch + _now + DayIsAhead;
    }

    /// <summary>Whether this thread is in a method with this name just now.</summary>
    public static bool IsIn(string method) => Environment.StackTrace.Contains($".{method}(", StringComparison.Ordinal);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        bool fails;
        int number;
        lock (_gate)
        {
            number = ++Made;
            Limits.Add(dueTime);
            fails = Made == FailsAt;
        }
        if (fails)
        {
            OnFails?.Invoke();
            throw new InvalidOperationException(NoTimer);
        }
        SetTimer timer = new(this, number, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves on, and runs what is due by then.</summary>
    public void Advance(TimeSpan by) => Run(Move(by));

    /// <summary>
    /// The same, for code that looks at the clock and sets a timer in one step under this lock. The clock does not move within such a step, or the timer would be
    /// late by as much. What is due runs without the lock.
    /// </summary>
    public void Advance(TimeSpan by, Lock between)
    {
        SetTimer[] due;
        lock (between)
        {
            due = Move(by);
        }
        Run(due);
    }

    private SetTimer[] Move(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
            SetTimer[] due = [.. _timers.Where(timer => timer.Due <= _now)];
            _timers.RemoveAll(due.Contains);
            return due;
        }
    }

    private static void Run(SetTimer[] due)
    {
        foreach (SetTimer timer in due)
        {
            timer.Run();
        }
    }

    private sealed class SetTimer(SetClock clock, int number, Action run) : ITimer
    {
        public int Number => number;

        public TimeSpan Due { get; private set; }

        public void Run() => run();

        /// <summary>Each timer runs once: the reader has no other.</summary>
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (clock.FailsToSet && dueTime != Timeout.InfiniteTimeSpan)
                {
                    throw new InvalidOperationException(NoTimer);
                }
                clock._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = clock._now + dueTime;
                    clock._timers.Add(this);
                }
            }
            return true;
        }

        public void Dispose()
        {
            Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            clock.OnDispose?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
