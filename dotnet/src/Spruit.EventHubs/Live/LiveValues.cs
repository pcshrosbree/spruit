using System.Globalization;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Live;

/// <summary>Turns the values of a live message into the five types that a Capture file can hold (EVENT-9, EVENT-11).</summary>
internal static class LiveValues
{
    /// <summary>What a time before the year 1 becomes, but for an application property.</summary>
    private const string EarliestUtc = "0001-01-01T00:00:00.0000000Z";

    // The parts of a floating-point number.
    private const uint FloatSign = 0x8000_0000;
    private const uint FloatFraction = 0x007F_FFFF;
    private const ulong DoubleExponent = 0x7FF0_0000_0000_0000;
    private const int MoreFractionBits = 29;
    private const int MoreBits = 32;

    /// <summary>
    /// An entry with this key and the value as Capture would store it. One that is marked as unusable, if there is no such value, or if the
    /// contents are wrong.
    /// </summary>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">The value in the message.</param>
    /// <param name="isProperty">Whether it is an application property. Its times before the year 1 are lost.</param>
    public static StoredProperty Convert(string key, in AmqpValue value, bool isProperty) =>
        value.Kind switch
        {
            AmqpKind.Null => new(key, BorrowedValue.Null),
            AmqpKind.Boolean or AmqpKind.Signed or AmqpKind.Long or AmqpKind.Unsigned => new(
                key,
                BorrowedValue.OfLong(value.Bits)
            ),
            // One from 2^63 on would become a negative number (EVENT-13).
            AmqpKind.ULong when value.Bits >= 0 => new(key, BorrowedValue.OfLong(value.Bits)),
            AmqpKind.Float => new(key, BorrowedValue.OfDouble(Widen((uint)value.Bits))),
            AmqpKind.Double => new(key, BorrowedValue.OfDouble(BitConverter.Int64BitsToDouble(value.Bits))),
            AmqpKind.Char => OfText(key, TextOfChar(value.Bits)),
            AmqpKind.Timestamp => OfText(key, TextOfTime(value.Bits, isProperty)),
            AmqpKind.Uuid => OfText(key, TextOfUuid(value.Bytes)),
            AmqpKind.Binary => new(key, BorrowedValue.OfBytes(value.Bytes)),
            AmqpKind.String or AmqpKind.Symbol => new(key, BorrowedValue.OfText(value.Bytes)),
            _ => StoredProperty.Unusable(key),
        };

    /// <summary>The message id or the correlation id from the message's own section, which is a string whatever was sent (EVENT-11).</summary>
    public static StoredProperty ConvertId(string key, in AmqpValue value) =>
        value.Kind switch
        {
            AmqpKind.Signed or AmqpKind.Long or AmqpKind.Unsigned => OfText(
                key,
                value.Bits.ToString(CultureInfo.InvariantCulture)
            ),
            AmqpKind.ULong => OfText(key, ((ulong)value.Bits).ToString(CultureInfo.InvariantCulture)),
            AmqpKind.Binary => OfText(key, System.Convert.ToHexString(value.Bytes)),
            _ => Convert(key, value, isProperty: false),
        };

    private static StoredProperty OfText(string key, string? text) =>
        text is null ? StoredProperty.Unusable(key) : StoredProperty.OfText(key, text);

    /// <summary>
    /// The same number with 64 bits. A NaN is widened by its bits: an arithmetic conversion can set one in it, so that two implementations
    /// could differ.
    /// </summary>
    private static double Widen(uint bits)
    {
        float number = BitConverter.UInt32BitsToSingle(bits);
        if (!float.IsNaN(number))
        {
            return number;
        }
        ulong sign = (ulong)(bits & FloatSign) << MoreBits;
        ulong fraction = (ulong)(bits & FloatFraction) << MoreFractionBits;
        return BitConverter.UInt64BitsToDouble(sign | DoubleExponent | fraction);
    }

    /// <summary>The character's text, or null if it is half a character or lies above U+FFFF.</summary>
    private static string? TextOfChar(long number) =>
        number is >= 0 and <= char.MaxValue && !char.IsSurrogate((char)number) ? ((char)number).ToString() : null;

    private static string? TextOfTime(long milliseconds, bool isProperty)
    {
        if (UtcTime.FromMilliseconds(milliseconds) is DateTimeOffset time)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{time:yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'}");
        }
        return milliseconds < 0 && !isProperty ? EarliestUtc : null;
    }

    private static string TextOfUuid(ReadOnlySpan<byte> bytes) => new Guid(bytes, bigEndian: true).ToString();
}
