using System.Numerics;

namespace Spruit.Envelopes.Reading;

/// <summary>
/// Checks what an event says of how earlier runs ended (ENV-4). It goes over each part of the text a fixed number of times,
/// and stops at the first thing that is wrong. It keeps the names of eight runs, and never works through the numbers in a range.
/// </summary>
internal static class EndedRuns
{
    /// <summary>The bytes of the longest text of a right form.</summary>
    internal const int MaxBytes = 5708;

    private const int MaxRuns = 8;
    private const int MaxRanges = 16;

    internal static bool IsRight<T>(ReadOnlySpan<T> text, UInt128 ownRun)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> rest = text;
        ReadOnlySpan<T> first = Next(ref rest, ';', out bool more);
        if (!more || !(IsWord(first, "all") || IsWord(first, "more")))
        {
            return false;
        }
        Span<UInt128> named = stackalloc UInt128[MaxRuns];
        for (int count = 0; more; count++)
        {
            ReadOnlySpan<T> part = Next(ref rest, ';', out more);
            if (count == MaxRuns || !IsRightRun(part, out UInt128 run) || run == ownRun || named[..count].Contains(run))
            {
                return false;
            }
            named[count] = run;
        }
        return true;
    }

    /// <summary>One run: its name, the number up to which it was confirmed, its last number, and the ranges whose fate is not known.</summary>
    private static bool IsRightRun<T>(ReadOnlySpan<T> part, out UInt128 run)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> rest = part;
        if (
            !Forms.TryReadHex(Next(ref rest, ',', out bool more), Forms.RunBytes, out run)
            || !more
            || !TryReadNumber(Next(ref rest, ',', out more), out long confirmed)
            || !more
            || !TryReadNumber(Next(ref rest, ',', out more), out long last)
            || last < 1
            // With ranges, the first one begins after the confirmed number, and none reaches above the last one. So that is not above it.
            || more == (confirmed == last)
        )
        {
            return false;
        }
        long end = confirmed;
        for (int count = 0; more; count++)
        {
            ReadOnlySpan<T> range = Next(ref rest, ',', out more);
            if (
                count == MaxRanges
                || !TryReadNumber(Next(ref range, '-', out _), out long from)
                || !TryReadNumber(range, out long to)
                || from > to
                || to > last
                // The first range begins right after the confirmed number. Before each other one, a number lies between.
                || (count == 0 ? from - 1 != end : from - end < 2)
            )
            {
                return false;
            }
            end = to;
        }
        return true;
    }

    /// <summary>A number without a leading zero.</summary>
    private static bool TryReadNumber<T>(ReadOnlySpan<T> text, out long number)
        where T : unmanaged, IBinaryInteger<T>
    {
        number = 0;
        return (text.Length == 1 || (!text.IsEmpty && Forms.Digit(text[0]) != 0))
            && Forms.TryReadDigits(text, out number);
    }

    /// <summary>Takes what stands before the next separator off the text, or all of it if there is none.</summary>
    private static ReadOnlySpan<T> Next<T>(ref ReadOnlySpan<T> rest, char separator, out bool more)
        where T : unmanaged, IBinaryInteger<T>
    {
        int end = 0;
        while (end < rest.Length && uint.CreateTruncating(rest[end]) != separator)
        {
            end++;
        }
        more = end < rest.Length;
        ReadOnlySpan<T> next = more ? rest[..end] : rest;
        rest = more ? rest[(end + 1)..] : [];
        return next;
    }

    private static bool IsWord<T>(ReadOnlySpan<T> text, string word)
        where T : unmanaged, IBinaryInteger<T>
    {
        if (text.Length != word.Length)
        {
            return false;
        }
        for (int i = 0; i < word.Length; i++)
        {
            if (uint.CreateTruncating(text[i]) != word[i])
            {
                return false;
            }
        }
        return true;
    }
}
