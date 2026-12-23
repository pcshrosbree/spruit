using System.IO.Compression;
using System.Text;
using Shouldly;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>Writes Avro's basic values, for the tests' input.</summary>
internal static class AvroBytes
{
    public const string Marker = "spruit-sync-mark";
    public const string SchemaKey = "avro.schema";
    public const string CodecKey = "avro.codec";

    /// <summary>The end of a map: a block of no entries.</summary>
    public const byte End = 0;

    /// <summary>The bit of a number's byte that says that another byte follows.</summary>
    public const byte More = 0x80;

    /// <summary>The bits of value in each byte of a number, and how many they are.</summary>
    private const ulong Value = 0x7F;
    private const int ValueBits = 7;

    public static byte[] Magic => [.. "Obj\u0001"u8];

    /// <summary>A <c>long</c> in as few bytes as it takes.</summary>
    public static byte[] Long(long value)
    {
        long sign = value >> 63;
        ulong rest = (ulong)((value << 1) ^ sign);
        List<byte> bytes = [];
        while (rest > Value)
        {
            bytes.Add((byte)((rest & Value) | More));
            rest >>= ValueBits;
        }
        bytes.Add((byte)rest);
        return [.. bytes];
    }

    /// <summary>A length and the bytes: a string or a byte string.</summary>
    public static byte[] Sized(byte[] bytes) => [.. Long(bytes.Length), .. bytes];

    public static byte[] Entry(string key, byte[] value) => [.. Sized(Encoding.UTF8.GetBytes(key)), .. Sized(value)];

    public static byte[] Entry(string key, string value) => Entry(key, Encoding.UTF8.GetBytes(value));

    /// <summary>A map block that gives its size, which may be a wrong one.</summary>
    public static byte[] BlockOfSize(int count, int size, byte[] entries) =>
        [.. Long(-count), .. Long(size), .. entries];

    /// <summary>A header with these metadata entries in one map block, or in none if there are none.</summary>
    public static byte[] Header(params byte[][] entries)
    {
        byte[] block = entries.Length == 0 ? [] : [.. Long(entries.Length), .. entries.SelectMany(entry => entry)];
        return [.. Magic, .. block, End, .. Encoding.ASCII.GetBytes(Marker)];
    }

    /// <summary>The data as one raw deflate stream.</summary>
    public static byte[] Deflate(byte[] data)
    {
        // DeflateStream writes nothing at all for no data. The shortest whole stream is an empty last block.
        if (data.Length == 0)
        {
            return [3, 0];
        }
        using MemoryStream packed = new();
        using (DeflateStream stream = new(packed, CompressionLevel.Optimal))
        {
            stream.Write(data);
        }
        return packed.ToArray();
    }

    /// <summary>A block that claims this many records, with <paramref name="data"/> as it is stored.</summary>
    public static byte[] Block(long records, byte[] data) =>
        [.. Long(records), .. Sized(data), .. Encoding.ASCII.GetBytes(Marker)];

    /// <summary>A header with this codec, then the blocks. The schema is not looked at.</summary>
    public static byte[] CaptureFile(string codec, params byte[][] blocks) =>
        [.. Header(Entry(SchemaKey, "{}"), Entry(CodecKey, codec)), .. blocks.SelectMany(block => block)];

    /// <summary>Runs <paramref name="read"/>, which has to be refused with this error at this place.</summary>
    public static CaptureFormatException ShouldRefuse(Action read, CaptureError error, long? offset)
    {
        CaptureFormatException refusal = Should.Throw<CaptureFormatException>(read);
        refusal.Error.ShouldBe(error);
        refusal.Offset.ShouldBe(offset);
        return refusal;
    }

    /// <summary>Runs <paramref name="read"/>, which has to go over this limit at this place.</summary>
    public static void ShouldExceed(Action read, CaptureLimitName limit, long value, long offset)
    {
        CaptureFormatException refusal = ShouldRefuse(read, CaptureError.LimitExceeded, offset);
        (refusal.Limit, refusal.LimitValue).ShouldBe((limit, value));
    }
}
