using System.Runtime.InteropServices;

namespace Spruit.Envelopes.Checking;

/// <summary>The kind of a value. Each number is the byte that stands for the kind in the form of an event (CHECK-14).</summary>
internal enum ContentKind : byte
{
    Null = 0,
    Text = 1,
    Long = 2,
    Double = 3,
    Bytes = 4,

    /// <summary>Only the creation time and the expiry time have it.</summary>
    Time = 5,
}

/// <summary>The value of a field, a property or an annotation. It borrows a text or bytes. The default is the value null.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly struct ContentValue
{
    private ContentValue(ContentKind kind, long number, string text, ReadOnlyMemory<byte> bytes)
    {
        Kind = kind;
        Number = number;
        Text = text;
        Bytes = bytes;
    }

    internal ContentKind Kind { get; }

    /// <summary>A whole number, the 64 bits of a double, or the ticks of a time in UTC since the beginning of the year 1.</summary>
    internal long Number { get; }

    /// <summary>The text, if the kind is that.</summary>
    internal string? Text { get; }

    /// <summary>The bytes, if the kind is that.</summary>
    internal ReadOnlyMemory<byte> Bytes { get; }

    internal static ContentValue FromText(string value) => new(ContentKind.Text, 0, value, default);

    internal static ContentValue FromLong(long value) => new(ContentKind.Long, value, "", default);

    internal static ContentValue FromDouble(double value) =>
        new(ContentKind.Double, BitConverter.DoubleToInt64Bits(value), "", default);

    internal static ContentValue FromBytes(ReadOnlyMemory<byte> value) => new(ContentKind.Bytes, 0, "", value);

    internal static ContentValue FromTime(DateTimeOffset value) => new(ContentKind.Time, value.UtcTicks, "", default);
}

/// <summary>A name with its value, as an event has them.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly struct NamedValue(string name, ContentValue value)
{
    internal string Name => name;

    internal ContentValue Value => value;
}
