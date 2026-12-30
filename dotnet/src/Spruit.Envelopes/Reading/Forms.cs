using System.Numerics;

namespace Spruit.Envelopes.Reading;

/// <summary>
/// The forms of the short fields (ENV-1). Each works on the characters of a string and on bytes alike, without a copy. All that they take is
/// ASCII, in which the two have the same values.
/// </summary>
internal static class Forms
{
    /// <summary>The bytes of a number with leading zeros.</summary>
    internal const int NumberBytes = 20;

    /// <summary>The bytes of a run's name.</summary>
    internal const int RunBytes = 32;

    /// <summary>The bytes of a check value: the version, a hyphen and eight digits.</summary>
    internal const int CheckBytes = 10;

    /// <summary>What a check value of this version begins with.</summary>
    internal const string CheckVersion = "1-";

    /// <summary>The version of CloudEvents.</summary>
    internal const string Version1 = "1.0";

    /// <summary>What <c>spruitclosing</c> says. It has no other value.</summary>
    internal const string Closing = "true";

    private static ReadOnlySpan<byte> StructuredMode => "application/cloudevents"u8;

    /// <summary>One digit of a number, or a value above 9 if it is none.</summary>
    internal static uint Digit<T>(T one)
        where T : unmanaged, IBinaryInteger<T> => uint.CreateTruncating(one) - '0';

    /// <summary>Reads digits, one or more, whose number a signed 64-bit integer can hold.</summary>
    internal static bool TryReadDigits<T>(ReadOnlySpan<T> text, out long number)
        where T : unmanaged, IBinaryInteger<T>
    {
        number = 0;
        long sum = 0;
        foreach (T one in text)
        {
            uint digit = Digit(one);
            if (digit > 9 || sum > (long.MaxValue - digit) / 10)
            {
                return false;
            }
            sum = (sum * 10) + digit;
        }
        number = sum;
        return !text.IsEmpty;
    }

    /// <summary>Reads exactly this many hexadecimal digits, in small letters.</summary>
    internal static bool TryReadHex<T>(ReadOnlySpan<T> text, int digits, out UInt128 value)
        where T : unmanaged, IBinaryInteger<T>
    {
        value = default;
        if (text.Length != digits)
        {
            return false;
        }
        UInt128 sum = default;
        foreach (T one in text)
        {
            uint digit = Digit(one);
            if (digit > 9)
            {
                uint letter = uint.CreateTruncating(one) - 'a';
                if (letter > 5)
                {
                    return false;
                }
                digit = letter + 10;
            }
            sum = (sum << 4) | digit;
        }
        value = sum;
        return true;
    }

    /// <summary>Whether a content type names the structured mode, after spaces and tabs, in small or capital letters.</summary>
    internal static bool IsStructuredMode<T>(ReadOnlySpan<T> contentType)
        where T : unmanaged, IBinaryInteger<T>
    {
        int start = 0;
        while (start < contentType.Length && uint.CreateTruncating(contentType[start]) is ' ' or '\t')
        {
            start++;
        }
        ReadOnlySpan<T> rest = contentType[start..];
        if (rest.Length < StructuredMode.Length)
        {
            return false;
        }
        for (int i = 0; i < StructuredMode.Length; i++)
        {
            uint one = uint.CreateTruncating(rest[i]);
            uint small = one - 'A' <= 'Z' - 'A' ? one + ('a' - 'A') : one;
            if (small != StructuredMode[i])
            {
                return false;
            }
        }
        return true;
    }
}
