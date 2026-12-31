using System.Numerics;

namespace Spruit.Envelopes.Reading;

/// <summary>
/// Reads what an event says of how earlier runs ended (ENV-4), and checks its form. The two are one, so that they can't differ. It goes over
/// each part of the text a fixed number of times, and stops at the first thing that is wrong. It never works through the numbers in a range.
/// </summary>
internal static class EndedRuns
{
    /// <summary>The bytes of the longest text of a right form.</summary>
    internal const int MaxBytes = 5708;

    /// <summary>So many uncertain ranges one run has at most.</summary>
    internal const int MaxRanges = 16;

    /// <summary>So many runs are named at most.</summary>
    private const int MaxRuns = 8;

    internal static bool IsRight<T>(ReadOnlySpan<T> text, UInt128 ownRun)
        where T : unmanaged, IBinaryInteger<T>
    {
        if (!TryReadStart(text, out _, out int position))
        {
            return false;
        }
        RunName own = new(ownRun);
        Span<RunName> named = stackalloc RunName[MaxRuns];
        Span<NumberRange> uncertain = stackalloc NumberRange[MaxRanges];
        for (int count = 0; count == 0 || HasPart(text, position); count++)
        {
            if (
                count == MaxRuns
                || !TryReadRun(text, ref position, uncertain, out NamedRun run)
                || run.Run == own
                || named[..count].Contains(run.Run)
            )
            {
                return false;
            }
            named[count] = run.Run;
        }
        return true;
    }

    /// <summary>Reads the first part, and gives the place of the one behind it.</summary>
    internal static bool TryReadStart<T>(ReadOnlySpan<T> text, out bool wereMore, out int position)
        where T : unmanaged, IBinaryInteger<T>
    {
        position = 0;
        ReadOnlySpan<T> first = NextPart(text, ref position);
        wereMore = IsWord(first, "more");
        return wereMore || IsWord(first, "all");
    }

    /// <summary>
    /// Reads one run: its name, the number up to which it was confirmed, its last number, and the ranges whose fate is not known.
    /// </summary>
    internal static bool TryReadRun<T>(
        ReadOnlySpan<T> text,
        ref int position,
        Span<NumberRange> uncertain,
        out NamedRun run
    )
        where T : unmanaged, IBinaryInteger<T>
    {
        run = default;
        if (!HasPart(text, position))
        {
            return false;
        }
        ReadOnlySpan<T> rest = NextPart(text, ref position);
        if (
            !Forms.TryReadHex(Next(ref rest, ',', out bool more), Forms.RunBytes, out UInt128 name)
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
        int count = 0;
        for (; more; count++)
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
            uncertain[count] = new NumberRange(from, to);
            end = to;
        }
        run = new NamedRun(new RunName(name), confirmed, last, count);
        return true;
    }

    /// <summary>
    /// Whether a part begins here. Behind a separator one does, even if nothing stands there. Behind the last part, the position is one more than the
    /// text's length.
    /// </summary>
    private static bool HasPart<T>(ReadOnlySpan<T> text, int position)
        where T : unmanaged, IBinaryInteger<T> => position <= text.Length;

    /// <summary>The part that begins here. The position moves behind the separator after it.</summary>
    private static ReadOnlySpan<T> NextPart<T>(ReadOnlySpan<T> text, ref int position)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> rest = text[position..];
        ReadOnlySpan<T> part = Next(ref rest, ';', out _);
        position += part.Length + 1;
        return part;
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
    private static ReadOnlySpan<T> Next<T>(scoped ref ReadOnlySpan<T> rest, char separator, out bool more)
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
