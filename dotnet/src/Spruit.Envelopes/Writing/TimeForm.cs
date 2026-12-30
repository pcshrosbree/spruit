namespace Spruit.Envelopes.Writing;

/// <summary>
/// The form of a time by RFC 3339, section 5.6. The library's own parsers read times that the RFC
/// doesn't allow.
/// </summary>
internal static class TimeForm
{
    /// <summary>The digits stand as zeros here, and the letter <c>T</c> in capitals.</summary>
    private const string Shape = "0000-00-00T00:00:00";

    private const string OffsetShape = "+00:00";

    /// <summary>Whether a text is such a time. The second 60 is refused (decision 0143).</summary>
    internal static bool IsRight(ReadOnlySpan<char> text)
    {
        if (text.Length <= Shape.Length || !HasShape(text[..Shape.Length], Shape))
        {
            return false;
        }
        int year = (TwoDigits(text, 0) * 100) + TwoDigits(text, 2);
        int month = TwoDigits(text, 5);
        int day = TwoDigits(text, 8);
        return month is >= 1 and <= 12
            && day >= 1
            && day <= DaysIn(year, month)
            && IsHourAndMinute(TwoDigits(text, 11), TwoDigits(text, 14))
            && TwoDigits(text, 17) <= 59
            && TryPassFraction(ref text)
            && IsOffset(text);
    }

    /// <summary>Goes past the seconds, and past a point with digits behind it, if there is one.</summary>
    private static bool TryPassFraction(ref ReadOnlySpan<char> text)
    {
        text = text[Shape.Length..];
        if (text[0] != '.')
        {
            return true;
        }
        text = text[1..];
        int digits = text.IndexOfAnyExceptInRange('0', '9');
        if (digits <= 0)
        {
            return false;
        }
        text = text[digits..];
        return true;
    }

    private static bool IsOffset(ReadOnlySpan<char> text) =>
        text is "Z" or "z"
        || (
            text.Length == OffsetShape.Length
            && text[0] is '+' or '-'
            && HasShape(text[1..], OffsetShape.AsSpan(1))
            && IsHourAndMinute(TwoDigits(text, 1), TwoDigits(text, 4))
        );

    private static bool IsHourAndMinute(int hour, int minute) => hour <= 23 && minute <= 59;

    private static bool HasShape(ReadOnlySpan<char> text, ReadOnlySpan<char> shape)
    {
        for (int i = 0; i < shape.Length; i++)
        {
            bool fits = shape[i] switch
            {
                '0' => char.IsAsciiDigit(text[i]),
                'T' => text[i] is 'T' or 't',
                char other => text[i] == other,
            };
            if (!fits)
            {
                return false;
            }
        }
        return true;
    }

    private static int TwoDigits(ReadOnlySpan<char> text, int at) => ((text[at] - '0') * 10) + (text[at + 1] - '0');

    /// <summary>The year 0 is one in RFC 3339, and a leap year. The library's own method begins with the year 1.</summary>
    private static int DaysIn(int year, int month) =>
        month switch
        {
            2 => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28,
            4 or 6 or 9 or 11 => 30,
            _ => 31,
        };
}
