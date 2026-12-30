namespace Spruit.EventHubs.Storage;

/// <summary>
/// The time that the requests of a search for a start share, once one of them has failed for good (decision 0130, points 8 to 10). While it doesn't run, each request has a
/// limit of its own, which is as long. For one loop.
/// </summary>
/// <param name="limit">The limit of one request. Null for none. Then the search has none either.</param>
/// <param name="clock">The clock.</param>
internal sealed class SearchTime(TimeSpan? limit, TimeProvider clock)
{
    private long? _began;

    /// <summary>The limit for the next request. It is zero or less if the shared time is over. Such a request ends before it sends anything.</summary>
    public TimeSpan? Left =>
        limit is { } all && _began is { } began
            ? TimeSpan.FromTicks(all.Ticks - clock.GetElapsedTime(began).Ticks)
            : limit;

    /// <summary>The shared time is over.</summary>
    public bool IsUp => _began is not null && Left <= TimeSpan.Zero;

    /// <summary>A request of the search has failed for good. The first one starts the time, and a later one doesn't start it anew.</summary>
    public void Begin() => _began ??= clock.GetTimestamp();

    /// <summary>The search is over.</summary>
    public void End() => _began = null;
}
