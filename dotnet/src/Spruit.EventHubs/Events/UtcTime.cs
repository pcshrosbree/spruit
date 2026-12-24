namespace Spruit.EventHubs.Events;

/// <summary>Times in whole milliseconds, in the years 1 to 9999.</summary>
internal static class UtcTime
{
    /// <summary>0001-01-01T00:00:00.000Z, in milliseconds since 1970.</summary>
    private const long First = -62_135_596_800_000;

    /// <summary>9999-12-31T23:59:59.999Z, in milliseconds since 1970.</summary>
    private const long Last = 253_402_300_799_999;

    /// <summary>What a field's time looks like. A digit stands for any digit, but the last four zeros for themselves.</summary>
    private const string Form = "dddd-dd-ddTdd:dd:dd.ddd0000Z";

    private const int MonthsInAYear = 12;
    private const int HoursInADay = 24;
    private const int MinutesInAnHour = 60;
    private const int SecondsInAMinute = 60;

    /// <summary>The time that lies this many milliseconds after 1970-01-01T00:00:00Z, or null if it is out of range.</summary>
    public static DateTimeOffset? FromMilliseconds(long milliseconds) =>
        milliseconds is >= First and <= Last ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;

    /// <summary>
    /// The time that a text such as <c>2026-12-20T10:00:00.1230000Z</c> gives. The form is exact: seven digits after the
    /// second, of which the last four are zeros (EVENT-10). Null for any other text, and for a date or time that does not
    /// exist.
    /// </summary>
    public static DateTimeOffset? Parse(ReadOnlySpan<char> text)
    {
        if (!HasTheForm(text))
        {
            return null;
        }
        int year = Number(text[..4]);
        int month = Number(text[5..7]);
        int day = Number(text[8..10]);
        int hour = Number(text[11..13]);
        int minute = Number(text[14..16]);
        int second = Number(text[17..19]);
        bool exists =
            year > 0
            && month is >= 1 and <= MonthsInAYear
            && day >= 1
            && day <= DateTime.DaysInMonth(year, month)
            && hour < HoursInADay
            && minute < MinutesInAnHour
            && second < SecondsInAMinute;
        return exists
            ? new DateTimeOffset(year, month, day, hour, minute, second, Number(text[20..23]), TimeSpan.Zero)
            : null;
    }

    private static bool HasTheForm(ReadOnlySpan<char> text)
    {
        if (text.Length != Form.Length)
        {
            return false;
        }
        for (int i = 0; i < text.Length; i++)
        {
            bool fits = Form[i] == 'd' ? char.IsAsciiDigit(text[i]) : text[i] == Form[i];
            if (!fits)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The number that at most four digits write.</summary>
    private static int Number(ReadOnlySpan<char> digits)
    {
        int value = 0;
        foreach (char digit in digits)
        {
            value = (value * 10) + (digit - '0');
        }
        return value;
    }
}
