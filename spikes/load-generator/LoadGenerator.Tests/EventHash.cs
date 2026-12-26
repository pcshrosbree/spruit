using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Spruit.Spikes.LoadGenerator.Tests;

/// <summary>SHA-256 over generated events: each body, then each property's name, type and value, in order.</summary>
internal sealed class EventHash : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public void Add(byte[] body, IReadOnlyList<KeyValuePair<string, object>> properties)
    {
        AddBytes(body);
        foreach (KeyValuePair<string, object> property in properties)
        {
            AddBytes(Encoding.UTF8.GetBytes(property.Key));
            AddBytes(Encoding.UTF8.GetBytes(property.Value.GetType().Name));
            AddBytes(Value(property.Value));
        }
    }

    public string Finish() => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public void Dispose() => _hash.Dispose();

    // The length first, so that no two lists of values give the same bytes.
    private void AddBytes(byte[] bytes)
    {
        _hash.AppendData(Number(bytes.Length));
        _hash.AppendData(bytes);
    }

    private static byte[] Value(object value) =>
        value switch
        {
            string s => Encoding.UTF8.GetBytes(s),
            int i => Number(i),
            long l => Number(l),
            double d => Number(BitConverter.DoubleToInt64Bits(d)),
            bool b => Number(b ? 1 : 0),
            Guid g => g.ToByteArray(),
            // Its ticks and its kind.
            DateTime t => Number(t.ToBinary()),
            byte[] bytes => bytes,
            _ => throw new ArgumentException("not a type the generator makes: " + value.GetType(), nameof(value)),
        };

    private static byte[] Number(long value)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }
}
