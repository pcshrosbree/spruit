using System.Buffers.Binary;

namespace Spruit.Spikes.Amqp.Memory;

// Reads sizes out of encoded AMQP 1.0, without decoding values and without allocating.
internal static class Encoded
{
    private const byte Data = 0x75;

    // Where the message starts in AMQP Lite's delivery buffer, which holds the first transfer frame
    // whole, header and performative before the payload, and then the later frames' payloads.
    public static int Payload(ReadOnlySpan<byte> buffer)
    {
        int performative = buffer[4] * 4; // the frame header's data offset, in words of four bytes
        (byte code, int value) = Descriptor(buffer, performative);
        return code == 0x14 ? value + Length(buffer, value) : throw new InvalidDataException("not a transfer frame");
    }

    // The bytes of the message's data sections, or -1 if it has another kind of body, or none.
    public static long Body(ReadOnlySpan<byte> message)
    {
        long body = -1;
        for (int at = 0; at < message.Length; )
        {
            (byte code, int value) = Descriptor(message, at);
            int length = Length(message, value);
            if (code == Data)
            {
                body = Math.Max(body, 0) + length - (message[value] == 0xa0 ? 2 : 5); // vbin8, else vbin32
            }
            else if (code is 0x76 or 0x77)
            {
                return -1; // a sequence or a single value
            }

            at = value + length;
        }

        return body;
    }

    // A descriptor in the form that every section of a hub has: 0x00, smallulong, code.
    private static (byte Code, int Value) Descriptor(ReadOnlySpan<byte> bytes, int at) =>
        bytes[at] == 0 && bytes[at + 1] == 0x53
            ? (bytes[at + 2], at + 3)
            : throw new InvalidDataException("not a section with a short descriptor");

    // The whole length of the value at a place, by the type's class: AMQP 1.0, part 1, section 1.2.
    private static int Length(ReadOnlySpan<byte> bytes, int at) =>
        (bytes[at] >> 4) switch
        {
            4 => 1,
            5 => 2,
            6 => 3,
            7 => 5,
            8 => 9,
            9 => 17,
            0xa or 0xc or 0xe => 2 + bytes[at + 1],
            0xb or 0xd or 0xf => checked(5 + (int)BinaryPrimitives.ReadUInt32BigEndian(bytes[(at + 1)..])),
            _ => throw new InvalidDataException("not a value with a length"),
        };
}
