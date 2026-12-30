using System.Globalization;
using System.Text;

namespace Spruit.Envelopes.Tests;

/// <summary>An event for tests: its application properties, and how often somebody has asked for one.</summary>
internal sealed class Properties
{
    internal const string Run = "0f8c1b6e5d2a47939e10c4b7a6f3d852";
    internal const string OtherRun = "b7e4419d02c85f6aa3317c0e9bd64f28";

    private static readonly string[] s_covered =
    [
        "source",
        "id",
        "spruitnumber",
        "partitionkey",
        "spruitrun",
        "spruitconfirmed",
        "spruitended",
        "spruitclosing",
    ];

    private readonly Dictionary<string, EnvelopeProperty> _values = new(StringComparer.Ordinal);

    internal int Asked { get; private set; }

    internal EnvelopeProperty this[string name]
    {
        set => _values[name] = value;
    }

    internal static string Padded(long number) => number.ToString("D20", CultureInfo.InvariantCulture);

    internal static EnvelopeProperty Find(Properties source, string name)
    {
        source.Asked++;
        return source._values.TryGetValue(name, out EnvelopeProperty value) ? value : EnvelopeProperty.Absent;
    }

    internal Envelope Read(string? contentType = null) => Envelope.Read(this, contentType, Find);

    /// <summary>The fields of a right event, whose check value is still missing.</summary>
    internal static SortedDictionary<string, string> Fields(long number = 7) =>
        new(StringComparer.Ordinal)
        {
            ["specversion"] = "1.0",
            ["type"] = "com.example.reading",
            ["source"] = "/plant-7/line-2",
            ["id"] = $"{Run}-{Padded(number)}",
            ["spruitnumber"] = Padded(number),
            ["spruitrun"] = Run,
            ["spruitconfirmed"] = Padded(number - 1),
        };

    /// <summary>An event with these fields and the check value that they need, all as texts or all as bytes.</summary>
    internal static Properties Of(IReadOnlyDictionary<string, string> fields, bool asBytes = false)
    {
        Properties made = new();
        foreach ((string name, string value) in fields.Append(new("spruitcheck", CheckValue(fields))))
        {
            made["cloudEvents:" + name] = asBytes
                ? EnvelopeProperty.FromBytes(Encoding.UTF8.GetBytes(value))
                : EnvelopeProperty.FromText(value);
        }
        return made;
    }

    /// <summary>ENV-5 worked out in another way than in the library: all bytes at once, and the CRC bit by bit.</summary>
    internal static string CheckValue(IReadOnlyDictionary<string, string> fields)
    {
        StringBuilder text = new("1\n");
        foreach (string name in s_covered)
        {
            if (fields.TryGetValue(name, out string? value))
            {
                text.Append(CultureInfo.InvariantCulture, $"{name}:{Encoding.UTF8.GetByteCount(value)}:{value}\n");
            }
        }
        return string.Create(CultureInfo.InvariantCulture, $"1-{BitByBit(Encoding.UTF8.GetBytes(text.ToString())):x8}");
    }

    internal static uint BitByBit(byte[] bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte one in bytes)
        {
            crc ^= one;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0x82F63B78;
            }
        }
        return ~crc;
    }
}
