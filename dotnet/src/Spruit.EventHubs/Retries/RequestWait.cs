namespace Spruit.EventHubs.Retries;

/// <summary>What has ended a wait.</summary>
internal enum WaitEnd
{
    /// <summary>What was waited for has come.</summary>
    Came,

    /// <summary>The time that was given is over.</summary>
    TimeIsOver,

    /// <summary>Nothing has come from storage for too long.</summary>
    Silence,

    /// <summary>The program has cancelled.</summary>
    Cancelled,
}

/// <summary>
/// One wait of a request. What comes first settles it, and all else is too late: so an answer that is there counts, also if the time is
/// up before the request goes on.
/// </summary>
internal sealed class RequestWait : ITryReport, IDisposable, IAsyncDisposable
{
    /// <summary>So long nothing may come from storage.</summary>
    public static readonly TimeSpan LongestSilence = TimeSpan.FromSeconds(30);

    /// <summary>.NET's timers take no longer time. A longer wait goes in pieces.</summary>
    public static readonly TimeSpan LongestTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>The request goes on elsewhere, and not on the thread that settles the wait: that can be one of the program's.</summary>
    private readonly TaskCompletionSource<WaitEnd> _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _clock;
    private readonly long _began;
    private readonly TimeSpan? _until;
    private readonly bool _countsSilence;
    private readonly Lock _gate = new();
    private readonly CancellationTokenRegistration _registration;
    private ITimer? _timer;

    /// <summary>When the silence is too long, on the same count as the end of the wait. Null if none is counted now.</summary>
    private TimeSpan? _silentUntil;
    private bool _isDisposed;

    /// <summary>When what was waited for came, in ticks since the request began. Negative until then.</summary>
    private long _cameAt = -1;

    /// <summary>A silence begins here.</summary>
    /// <param name="clock">The clock.</param>
    /// <param name="began">When the request began. All times count from there, so that its limit stays the same moment for each wait.</param>
    /// <param name="until">When the wait is over. Null for no end.</param>
    /// <param name="countsSilence">Whether <see cref="LongestSilence"/> ends it too.</param>
    /// <param name="cancellationToken">The program's.</param>
    public RequestWait(
        TimeProvider clock,
        long began,
        TimeSpan? until,
        bool countsSilence,
        CancellationToken cancellationToken
    )
    {
        _clock = clock;
        _began = began;
        _until = until;
        _countsSilence = countsSilence;
        _silentUntil = countsSilence ? SilentFrom(Now) : null;
        _registration = cancellationToken.UnsafeRegister(_ => _settled.TrySetResult(WaitEnd.Cancelled), null);
    }

    private TimeSpan Now => _clock.GetElapsedTime(_began);

    /// <summary>Begins to wait, with a timer if nothing has settled it so far. To be called once.</summary>
    /// <returns>What ended it. The task never fails. The call itself can: it needs the clock and a timer.</returns>
    public Task<WaitEnd> SettledAsync()
    {
        lock (_gate)
        {
            if (!_settled.Task.IsCompleted)
            {
                // It can fire before this line has set the field, and then waits for the lock.
                TimeSpan due = Next(Now);
                _timer ??= _clock.CreateTimer(_ => Look(), null, due, Timeout.InfiniteTimeSpan);
            }
        }
#pragma warning disable VSTHRD003 // No work stands behind this task that could need the caller's thread.
        return _settled.Task;
#pragma warning restore VSTHRD003
    }

    /// <summary>
    /// Whether what was waited for came after this moment. The timer can be late, and so can whoever looks at this. Only for something that
    /// is there: if it has not been told here yet, it has come just now.
    /// </summary>
    /// <param name="moment">Counted as the end of the wait. Null for one that never comes.</param>
    public bool CameAfter(TimeSpan? moment)
    {
        if (moment is not { } last)
        {
            return false;
        }
        // The clock goes first. If the other way round it is told in between, it would seem to have come later than it did.
        long now = Now.Ticks;
        long at = Interlocked.Read(ref _cameAt);
        return (at < 0 ? now : at) > last.Ticks;
    }

    /// <summary>Waits for this work. It counts as there when it is over, in whichever way.</summary>
    public void ComesWith(Task work)
    {
        if (work.IsCompleted)
        {
            Came();
        }
        else
        {
            work.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(Came);
        }
    }

    /// <summary>What was waited for is there. This is told once, and can come after the wait has ended.</summary>
    public void Came()
    {
        Interlocked.Exchange(ref _cameAt, Now.Ticks);
        _settled.TrySetResult(WaitEnd.Came);
    }

    /// <inheritdoc/>
    public void BeginAnew() => CountSilence(_countsSilence);

    /// <inheritdoc/>
    public void StandStill() => CountSilence(false);

    /// <summary>Nothing to do: only work that keeps a part of an answer needs this, and hears of it first.</summary>
    public void Holds(int bytes) { }

    /// <summary>A late byte can still come after this. It changes nothing.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _isDisposed = true;
        }
        _registration.Dispose();
        _timer?.Dispose();
    }

    /// <summary>
    /// The same, in the form in which a request lets go of it: that holds also if the request can't even begin to wait. Otherwise the program's token would keep
    /// this wait for as long as it lives.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static TimeSpan SilentFrom(TimeSpan now) => TimeSpan.FromTicks(now.Ticks + LongestSilence.Ticks);

    private void CountSilence(bool counts)
    {
        lock (_gate)
        {
            TimeSpan now = Now;
            // The timer can be late. A byte does not bring back a try whose time is over.
            if (!_isDisposed && !IsOver(now))
            {
                _silentUntil = counts ? SilentFrom(now) : null;
                _timer?.Change(Next(now), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>The timer has fired. That can be a little early, or for a piece of a long wait.</summary>
    private void Look()
    {
        lock (_gate)
        {
            TimeSpan now = Now;
            if (!IsOver(now) && !_isDisposed)
            {
                _timer?.Change(Next(now), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Settles the wait if a time is up: with the one that was up first, and with the limit if both were at once.</summary>
    private bool IsOver(TimeSpan now)
    {
        bool isSilent = now >= _silentUntil;
        if (!isSilent && !(now >= _until))
        {
            return false;
        }
        _settled.TrySetResult(isSilent && !(_until <= _silentUntil) ? WaitEnd.Silence : WaitEnd.TimeIsOver);
        return true;
    }

    /// <summary>How long the timer has to wait now, in whole milliseconds, since .NET drops the rest.</summary>
    private TimeSpan Next(TimeSpan now)
    {
        TimeSpan? due = _silentUntil < (_until ?? TimeSpan.MaxValue) ? _silentUntil : _until;
        if (due is not { } until)
        {
            return Timeout.InfiniteTimeSpan;
        }
        return DueIn(TimeSpan.FromTicks(until.Ticks - now.Ticks));
    }

    /// <summary>How long a timer has to wait for this time to pass, or for a piece of it: in whole milliseconds, since .NET drops the rest.</summary>
    public static TimeSpan DueIn(TimeSpan time)
    {
        const long Whole = TimeSpan.TicksPerMillisecond;
        long left = Math.Clamp(time.Ticks, 0, LongestTimer.Ticks);
        return TimeSpan.FromTicks((left + Whole - 1) / Whole * Whole);
    }
}
