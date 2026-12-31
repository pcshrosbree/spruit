using System.Buffers;
using System.Text;

namespace Spruit.Envelopes.Writing;

/// <summary>
/// The order of names by their bytes in UTF-8 (ENV-8), so that every language names the same one. The library's order goes by 16-bit units:
/// it has the characters above U+FFFF before those from U+E000 on.
/// </summary>
internal static class NameOrder
{
    /// <summary>Whether one whole name comes before another whole one. It goes no further than the shorter one is long.</summary>
    internal static bool IsBefore(ReadOnlySpan<char> one, ReadOnlySpan<char> other) => Compare(one, other) < 0;

    /// <summary>
    /// Compares two whole names: below 0 if the first one comes before the other, and 0 if they are the same. Names with half of a surrogate pair have an
    /// order too, so that they can be sorted, but it means nothing.
    /// </summary>
    internal static int Compare(ReadOnlySpan<char> one, ReadOnlySpan<char> other)
    {
        int same = one.CommonPrefixLength(other);
        if (same == one.Length || same == other.Length)
        {
            return one.Length - other.Length;
        }
        return Rank(one[same]) - Rank(other[same]);
    }

    /// <summary>Puts the halves of pairs behind all other characters. Two halves keep their order, which is that of what they stand for.</summary>
    private static int Rank(char one) => char.IsSurrogate(one) ? one + char.MaxValue : one;

    /// <summary>
    /// Whether a name has no half of a surrogate pair. One with a half has no bytes in UTF-8, and comes before all whole ones.
    /// </summary>
    internal static bool IsWhole(ReadOnlySpan<char> name)
    {
        while (!name.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(name, out _, out int length) is not OperationStatus.Done)
            {
                return false;
            }
            name = name[length..];
        }
        return true;
    }
}
