namespace Spruit.EventHubs.Live;

/// <summary>Watches a connection for silence (decision 0110, point 5). It goes by the clock that Spruit is given, and by nothing else.</summary>
/// <remarks>
/// A timer and whoever reads can come to a decision at the same moment. Both change one value, and only if it still is what they have looked at.
/// So either the bytes were in time or the connection was silent, and never both.
/// </remarks>
internal sealed class HubSilence : IDisposable
{
    /// <summary>A connection that has brought no byte for this long counts as broken.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <summary>In the place of a time: nobody watches any more.</summary>
    private const long Over = long.MinValue;

    private readonly TimeProvider _clock;
    private readonly Action _isSilent;
    private readonly ITimer _timer;

    /// <summary>When the last bytes came, on the clock's own count, or <see cref="Over"/>.</summary>
    private long _heard;

    /// <summary>Begins to watch.</summary>
    /// <param name="clock">The clock.</param>
    /// <param name="isSilent">What to do when the connection has been silent for too long. It runs once at most, and must not fail.</param>
    public HubSilence(TimeProvider clock, Action isSilent)
    {
        _clock = clock;
        _isSilent = isSilent;
        _heard = clock.GetTimestamp();
        // It is set only once the field is there: a clock can run a timer at once.
        _timer = clock.CreateTimer(
            static state => ((HubSilence)state!).Look(), // It gets the object that is named below.
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );
        _timer.Change(Limit, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Bytes have come.</summary>
    /// <returns>
    /// False if they come too late: the connection counts as broken, also if the timer is late and has not said so yet. Nobody may use them.
    /// </returns>
    public bool Heard()
    {
        long before = Volatile.Read(ref _heard);
        long now = _clock.GetTimestamp();
        if (before == Over)
        {
            return false;
        }
        if (_clock.GetElapsedTime(before, now) < Limit)
        {
            return Interlocked.CompareExchange(ref _heard, now, before) == before;
        }
        IsUp(before);
        return false;
    }

    /// <summary>
    /// The time may be up. Bytes do not touch the timer, since they come far more often than it runs. So it can run early, and then waits for
    /// the rest.
    /// </summary>
    private void Look()
    {
        long before;
        do
        {
            before = Volatile.Read(ref _heard);
            if (before == Over)
            {
                return;
            }
            long left = Limit.Ticks - _clock.GetElapsedTime(before).Ticks;
            if (left > 0)
            {
                _timer.Change(TimeSpan.FromTicks(left), Timeout.InfiniteTimeSpan);
                return;
            }
        } while (!IsUp(before));
    }

    /// <summary>Says that the connection was silent.</summary>
    /// <param name="before">When the last bytes had come.</param>
    /// <returns>False if others have come meanwhile, or somebody else has said it.</returns>
    private bool IsUp(long before)
    {
        if (Interlocked.CompareExchange(ref _heard, Over, before) != before)
        {
            return false;
        }
        _isSilent();
        return true;
    }

    /// <summary>Stops watching.</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref _heard, Over);
        _timer.Dispose();
    }
}
