using System.Buffers.Binary;
using System.Text;
using Shouldly;
using Spruit.EventHubs.Live;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Writes values and sections of AMQP 1.0, from the tables of the standard and with nothing of the code under test.</summary>
internal static class AmqpBytes
{
    public static readonly byte[] Null = [0x40];

    public static byte[] Hex(string digits) => Convert.FromHexString(digits.Replace(" ", "", StringComparison.Ordinal));

    /// <summary>A string with a length of one byte.</summary>
    public static byte[] Text(string text) => Short(0xA1, Encoding.UTF8.GetBytes(text));

    /// <summary>A symbol with a length of one byte.</summary>
    public static byte[] Symbol(string name) => Short(0xA3, Encoding.ASCII.GetBytes(name));

    /// <summary>Bytes with a length of one byte.</summary>
    public static byte[] Binary(params byte[] bytes) => Short(0xA0, bytes);

    /// <summary>A map whose size and count have one byte each.</summary>
    public static byte[] Map(params byte[][] keysAndValues) => ShortCompound(0xC1, keysAndValues);

    /// <summary>A list whose size and count have one byte each.</summary>
    public static byte[] List(params byte[][] values) => ShortCompound(0xC0, values);

    /// <summary>A map whose size and count have four bytes each.</summary>
    public static byte[] LongMap(params byte[][] keysAndValues) => LongCompound(0xD1, keysAndValues);

    /// <summary>A list whose size and count have four bytes each.</summary>
    public static byte[] LongList(params byte[][] values) => LongCompound(0xD0, values);

    /// <summary>A section whose descriptor is a number of one byte.</summary>
    public static byte[] Section(byte code, byte[] value) => [0x00, 0x53, code, .. value];

    /// <summary>What a four-byte length or count looks like.</summary>
    public static byte[] Four(int number)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, number);
        return bytes;
    }

    /// <summary>Runs <paramref name="read"/>, which has to refuse with this error at this place.</summary>
    public static void ShouldRefuse(Action read, MessageError error, int position)
    {
        MessageFormatException refused = Should.Throw<MessageFormatException>(read);
        refused.Error.ShouldBe(error);
        refused.Position.ShouldBe(position);
    }

    private static byte[] Short(byte code, byte[] bytes) => [code, checked((byte)bytes.Length), .. bytes];

    private static byte[] ShortCompound(byte code, byte[][] values)
    {
        byte[] inside = [.. values.SelectMany(value => value)];
        return [code, checked((byte)(inside.Length + 1)), checked((byte)values.Length), .. inside];
    }

    private static byte[] LongCompound(byte code, byte[][] values)
    {
        byte[] inside = [.. values.SelectMany(value => value)];
        return [code, .. Four(inside.Length + 4), .. Four(values.Length), .. inside];
    }
}
