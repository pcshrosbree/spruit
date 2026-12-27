using System.Buffers;
using System.Globalization;
using Azure.Core;

namespace Spruit.EventHubs.Storage;

/// <summary>How long storage asks to wait before the next try.</summary>
internal static class RequestedWait
{
    private static readonly SearchValues<char> s_digits = SearchValues.Create("0123456789");

    /// <summary>
    /// Reads the headers, in the order in which the library does. The first one that makes sense counts, also if it says zero. One that
    /// makes no sense counts as if it were not there.
    /// </summary>
    /// <param name="headers">Of an answer that allows another try.</param>
    /// <param name="now">The time of day. A header can name the moment instead of a wait.</param>
    /// <returns>Null if there is no wait, or none that is still to come.</returns>
    public static TimeSpan? Of(ResponseHeaders headers, DateTimeOffset now)
    {
        TimeSpan? wait = Counted(headers, "retry-after-ms", TimeSpan.TicksPerMillisecond)
            ?? Counted(headers, "x-ms-retry-after-ms", TimeSpan.TicksPerMillisecond)
            ?? Counted(headers, "Retry-After", TimeSpan.TicksPerSecond)
            ?? Until(headers, now);
        return wait > TimeSpan.Zero ? wait : null;
    }

    private static TimeSpan? Counted(ResponseHeaders headers, string name, long unit)
    {
        if (
            !headers.TryGetValue(name, out string? text)
            || text.Length == 0
            || text.AsSpan().ContainsAnyExcept(s_digits)
        )
        {
            return null;
        }
        // These are digits. If they are too many for a number, storage asks for longer than any clock runs.
        long count = long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long read)
            ? read
            : long.MaxValue;
        return TimeSpan.FromTicks(Math.Min(count, long.MaxValue / unit) * unit);
    }

    private static TimeSpan? Until(ResponseHeaders headers, DateTimeOffset now) =>
        headers.TryGetValue("Retry-After", out string? text)
        && DateTimeOffset.TryParseExact(
            text,
            "r",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateTimeOffset until
        )
        // .NET takes the names of days and months in small letters too, and HTTP does not.
        && string.Equals(string.Create(CultureInfo.InvariantCulture, $"{until:r}"), text, StringComparison.Ordinal)
            ? until - now
            : null;
}
