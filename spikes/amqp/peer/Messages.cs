namespace Spruit.Spikes.Amqp.Peer;

// Events as the hub delivers them, encoded by hand.
internal static class Messages
{
    // An event as the hub delivers one: message annotations with its sequence number, and a data
    // body of bodySize bytes.
    public static byte[] Event(long sequenceNumber, int bodySize = 16)
    {
        string annotations =
            "005372 " + Hex.Map8(2, Hex.Sym8("x-opt-sequence-number") + " 81 " + sequenceNumber.ToString("x16"));
        byte[] head = Hex.B(annotations + " 005375 b0 " + bodySize.ToString("x8"));
        byte[] body = new byte[bodySize];
        body.AsSpan().Fill((byte)sequenceNumber);
        return [.. head, .. body];
    }

    public static IEnumerable<byte[]> Events(int count, int bodySize = 16) =>
        Enumerable.Range(0, count).Select(i => Event(i, bodySize));
}
