namespace Spruit.EventHubs.Retries;

/// <summary>
/// The waits between the tries of a request, as decisions 0093 (points 5 to 7) and 0094 (points 4 to 9) have them. Each way to make
/// one gives a ceiling. The wait is first drawn at random, between half of the ceiling and the whole. What storage asks for, and the
/// time that is left, can then change it.
/// </summary>
/// <remarks>
/// It keeps nothing of a request, so any number of threads can use one object at once. A function of the program's own has to allow
/// that too.
/// </remarks>
internal sealed class Backoff : IRetryStrategy
{
    /// <summary>What a last try should have before the limit. All of this counts in ticks, since a calculation with times can throw.</summary>
    private const long ForLastTry = 10 * TimeSpan.TicksPerSecond;

    /// <summary>With less than this for the wait itself, a wait is not shortened: tries would follow each other at once.</summary>
    private const long LeastWhenShortened = TimeSpan.TicksPerSecond / 2;

    /// <summary>So many steps take a tick to the longest time, by doubling and by adding the two before. More change nothing.</summary>
    private const int MostSteps = 100;

    private readonly Func<RetryContext, TimeSpan> _ceiling;
    private readonly TimeSpan _longest;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="longest"/> is below zero.</exception>
    private Backoff(Func<RetryContext, TimeSpan> ceiling, TimeSpan longest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(longest, TimeSpan.Zero);
        _ceiling = ceiling;
        _longest = longest;
    }

    /// <summary>The one that Spruit uses if the program gives no other: 1 second at first, and 30 at most.</summary>
    public static Backoff Default { get; } = Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));

    /// <summary>The ceiling doubles with each failed try.</summary>
    /// <param name="first">The ceiling after the first one.</param>
    /// <param name="longest">No ceiling is longer.</param>
    /// <exception cref="ArgumentOutOfRangeException">One of the two is below zero.</exception>
    public static Backoff Exponential(TimeSpan first, TimeSpan longest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(first, TimeSpan.Zero);
        return new Backoff(next => Doubled(first, next.FailedTries), longest);
    }

    /// <summary>The ceilings are multiples of a unit: 1, 1, 2, 3, 5 and so on, each the sum of the two before it.</summary>
    /// <param name="unit">The ceiling after the first failed try, and after the second.</param>
    /// <param name="longest">No ceiling is longer.</param>
    /// <exception cref="ArgumentOutOfRangeException">One of the two is below zero.</exception>
    public static Backoff Fibonacci(TimeSpan unit, TimeSpan longest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(unit, TimeSpan.Zero);
        return new Backoff(next => Summed(unit, next.FailedTries), longest);
    }

    /// <summary>The program's function gives the ceilings.</summary>
    /// <param name="ceiling">It is asked once for each wait. A time below zero counts as zero.</param>
    /// <param name="longest">A longer time from the function is cut to this.</param>
    /// <exception cref="ArgumentNullException">There is no function.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="longest"/> is below zero.</exception>
    public static Backoff From(Func<RetryContext, TimeSpan> ceiling, TimeSpan longest)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        return new Backoff(ceiling, longest);
    }

    /// <summary>
    /// How long to wait before the next try. It can be too long for the time that is left. Then the request has failed, which is for
    /// the caller to see.
    /// </summary>
    public TimeSpan WaitBefore(RetryContext next) => WaitBefore(next, Draw(), Draw());

    /// <summary>It never gives up: the limit ends a request.</summary>
    TimeSpan? IRetryStrategy.WaitBefore(RetryContext next) => WaitBefore(next);

    /// <summary>The same with given random numbers, each from the whole range of its type.</summary>
    /// <param name="next">What the wait depends on.</param>
    /// <param name="less">How much shorter than the ceiling the wait is. With 0, it is the ceiling.</param>
    /// <param name="more">How much longer than storage's own wait it is, if that one counts. With 0, it is that wait.</param>
    internal TimeSpan WaitBefore(RetryContext next, uint less, uint more)
    {
        if (next.FailedTries <= 0)
        {
            return TimeSpan.Zero;
        }
        long ceiling = Math.Clamp(_ceiling(next).Ticks, 0, _longest.Ticks);
        long wait = ceiling - PartOf(ceiling / 2, less);
        long requested = next.RequestedWait?.Ticks ?? 0;
        // How long a wait can be so that the last try has its time. Null if there is no limit.
        long? room = next.TimeLeft is { } left ? Math.Max(left.Ticks, ForLastTry) - ForLastTry : null;
        if (requested > wait)
        {
            long fifth = requested / 5;
            long most = room is { } free ? Math.Min(fifth, Math.Max(free, requested) - requested) : fifth;
            wait = Sum(requested, PartOf(most, more));
        }
        return TimeSpan.FromTicks(
            room is { } longest && longest >= LeastWhenShortened && wait > longest ? Math.Max(longest, requested) : wait
        );
    }

    /// <summary>From nothing to <paramref name="whole"/>, which is half of the longest time at most.</summary>
    private static long PartOf(long whole, uint draw) => (long)(((UInt128)(whole + 1) * draw) >> 32);

#pragma warning disable CA5394 // Nothing secret depends on it. It only keeps requests from coming at the same moment.
    private static uint Draw() => (uint)Random.Shared.NextInt64(1L << 32);
#pragma warning restore CA5394

    /// <summary>The first time, doubled after each failed try but the first one. It stops at the longest time that there is.</summary>
    private static TimeSpan Doubled(TimeSpan first, long failedTries)
    {
        long now = first.Ticks;
        for (int step = 1; step < Math.Min(failedTries, MostSteps); step++)
        {
            now = Sum(now, now);
        }
        return TimeSpan.FromTicks(now);
    }

    /// <summary>The unit times the Fibonacci number with this place. It stops at the longest time that there is.</summary>
    private static TimeSpan Summed(TimeSpan unit, long place)
    {
        (long before, long now) = (0, unit.Ticks);
        for (int step = 1; step < Math.Min(place, MostSteps); step++)
        {
            (before, now) = (now, Sum(before, now));
        }
        return TimeSpan.FromTicks(now);
    }

    /// <summary>Compared before it is added, so that nothing overflows.</summary>
    private static long Sum(long one, long other) => one > long.MaxValue - other ? long.MaxValue : one + other;
}
