namespace Spruit.EventHubs.Live;

/// <summary>What Spruit itself looks for in a frame that carries a message or a part of one (AMQP 1.0, part 2, "Transfer").</summary>
internal static class TransferFrame
{
    /// <summary>The descriptor of such a frame.</summary>
    public const ulong Code = 0x14;

    /// <summary>The bytes of a usual frame header: the frame's length, the place where its content begins, its type and its channel.</summary>
    private const int Header = 8;

    /// <summary>The place of the byte in the header that says where the content begins, counted in units of four bytes.</summary>
    private const int ContentAt = 4;

    /// <summary>The index of the field <c>aborted</c> in a transfer. It is the tenth.</summary>
    private const int Aborted = 9;

    /// <summary>
    /// Whether the hub takes back the message that it is sending. What has come of it is then no message, even if it can be read as one.
    /// </summary>
    /// <remarks>It allocates nothing, unless it has to refuse the frame. Most frames have fewer fields, and then it reads none of them.</remarks>
    /// <param name="frame">A whole frame with this descriptor.</param>
    /// <exception cref="MessageFormatException">It can't be told where a field ends.</exception>
    public static bool IsAborted(ReadOnlySpan<byte> frame)
    {
        AmqpCursor content = new(frame[Math.Max(Header, frame[ContentAt] * 4)..]);
        if (!content.TryReadDescriptor())
        {
            return false;
        }
        _ = content.Read();
        AmqpValue fields = content.Read();
        if (fields.Kind is not AmqpKind.List || fields.Count <= Aborted)
        {
            return false;
        }
        AmqpCursor each = new(fields.Bytes);
        for (int before = 0; before < Aborted; before++)
        {
            _ = each.Read();
        }
        AmqpValue mark = each.Read();
        return mark.Kind is AmqpKind.Boolean && mark.Bits != 0;
    }
}
