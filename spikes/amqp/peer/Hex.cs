namespace Spruit.Spikes.Amqp.Peer;

// Hand-encoded AMQP, written as hex with spaces for reading.
internal static class Hex
{
    public static byte[] B(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    public static string S(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes);

    // A map8 around the given encoded keys and values (count is keys plus values).
    public static string Map8(int count, string itemsHex)
    {
        byte[] items = B(itemsHex);
        return "c1 " + (items.Length + 1).ToString("x2") + " " + count.ToString("x2") + " " + S(items);
    }

    // A sym8.
    public static string Sym8(string s) =>
        "a3 " + s.Length.ToString("x2") + " " + S(System.Text.Encoding.ASCII.GetBytes(s));
}
