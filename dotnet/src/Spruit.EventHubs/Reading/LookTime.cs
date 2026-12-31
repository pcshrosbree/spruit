using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The time of a look into the files. It is up once the look has made no progress for the limit, however long it has taken in all.
/// </summary>
/// <remarks>
/// The files' reader keeps <see cref="Token"/> also behind the look, for as long as the read is in the files. So this is disposed of only once that reader is done. The timer, a request's thread and the
/// read itself can come at the same moment, and what comes first counts.
/// </remarks>
internal sealed class LookTime : IDisposable
{
    private readonly TimeSpan _limit;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _both;
    private readonly Lock _gate = new();
    private readonly ITimer _timer;

    /// <summary>When the look has made progress last, on the clock's own count.</summary>
    private long _since;

    /// <summary>The time no longer counts: it is up, or the look is over.</summary>
    private bool _isOver;

    private bool _isUp;

    /// <summary>The time begins.</summary>
    /// <param name="limit">So long the look may go without progress.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="stop">The program's. It cancels the token too.</param>
    public LookTime(TimeSpan limit, TimeProvider clock, CancellationToken stop)
    {
        _limit = limit;
        _clock = clock;
        _both = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Token = _both.Token;
        _since = clock.GetTimestamp();
        lock (_gate)
        {
            // It can fire before this line has set the field, and then waits for the lock.
            _timer = clock.CreateTimer(_ => Look(), null, RequestWait.DueIn(limit), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Fires when the time is up, or when the program cancels.</summary>
    public CancellationToken Token { get; }

    /// <summary>So long the look can still go without progress. The timer can be late, so whoever comes before it looks at the clock.</summary>
    private TimeSpan Left => TimeSpan.FromTicks(_limit.Ticks - _clock.GetElapsedTime(_since).Ticks);

    /// <summary>A request of the look has brought what was asked for, or new bytes of a file have come. The time begins anew. Afterwards, and once it is up, this does nothing.</summary>
    public void Progressed()
    {
        lock (_gate)
        {
            if (!_isOver && Left > TimeSpan.Zero)
            {
                _since = _clock.GetTimestamp();
                _ = _timer.Change(RequestWait.DueIn(_limit), Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>The look is over. From now on, only the program's cancellation counts.</summary>
    /// <returns>False if the time was up first.</returns>
    public bool TryFinish()
    {
        lock (_gate)
        {
            bool isInTime = Left > TimeSpan.Zero;
            _isOver = true;
            return isInTime;
        }
    }

    /// <summary>Nobody needs the token any more.</summary>
    public void Dispose()
    {
        bool isUp;
        lock (_gate)
        {
            _isOver = true;
            isUp = _isUp;
        }
        _timer.Dispose();
        if (!isUp)
        {
            // Otherwise the timer's thread lets go of it, once it has told everybody.
            _both.Dispose();
        }
    }

    /// <summary>The timer has fired. It can have been set anew just then.</summary>
    private void Look()
    {
        lock (_gate)
        {
            if (_isOver)
            {
                return;
            }
            TimeSpan left = Left;
            if (left > TimeSpan.Zero)
            {
                _ = _timer.Change(RequestWait.DueIn(left), Timeout.InfiniteTimeSpan);
                return;
            }
            (_isOver, _isUp) = (true, true);
        }
        HubSignIn.StopAndLetGo(_both);
    }
}
