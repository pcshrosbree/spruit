using System.Globalization;

namespace Spruit.Envelopes.Reading;

/// <summary>The checksum of an event's fields (ENV-5). Reader and writer take it from here, so that the two can't differ.</summary>
internal static class CheckValue
{
    /// <summary>Enough for every number of 64 bits.</summary>
    private const int MaxNumberBytes = 20;

    /// <summary>The CRC over a line for each covered field that is there. Every one of these has to be a text.</summary>
    internal static uint Of(ref FoundFields fields)
    {
        Crc32C crc = new();
        crc.Append("1\n"u8);
        AppendLine(ref crc, "source:"u8, fields[(int)Field.Source]);
        AppendLine(ref crc, "id:"u8, fields[(int)Field.Id]);
        AppendLine(ref crc, "spruitnumber:"u8, fields[(int)Field.Number]);
        AppendLine(ref crc, "partitionkey:"u8, fields[(int)Field.PartitionKey]);
        AppendLine(ref crc, "spruitrun:"u8, fields[(int)Field.Run]);
        AppendLine(ref crc, "spruitconfirmed:"u8, fields[(int)Field.Confirmed]);
        AppendLine(ref crc, "spruitended:"u8, fields[(int)Field.Ended]);
        AppendLine(ref crc, "spruitclosing:"u8, fields[(int)Field.Closing]);
        return crc.Value;
    }

    private static void AppendLine(ref Crc32C crc, ReadOnlySpan<byte> nameAndColon, in FoundField field)
    {
        if (!field.IsThere)
        {
            return;
        }
        crc.Append(nameAndColon);
        Span<byte> length = stackalloc byte[MaxNumberBytes];
        _ = field.Bytes.TryFormat(length, out int written, provider: CultureInfo.InvariantCulture);
        crc.Append(length[..written]);
        crc.Append(":"u8);
        field.Value.AppendTo(ref crc);
        crc.Append("\n"u8);
    }
}
