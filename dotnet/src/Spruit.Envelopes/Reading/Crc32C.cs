using System.Buffers.Binary;
using System.Numerics;

namespace Spruit.Envelopes.Reading;

/// <summary>A CRC-32C that is taken piece by piece.</summary>
internal struct Crc32C()
{
    /// <summary>The size of a piece of a long text on its way into a check value. It lies on the stack.</summary>
    internal const int PieceSize = 256;

    private uint _state = uint.MaxValue;

    /// <summary>The CRC of all bytes so far.</summary>
    internal readonly uint Value => ~_state;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        uint state = _state;
        while (bytes.Length >= sizeof(ulong))
        {
            state = BitOperations.Crc32C(state, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[sizeof(ulong)..];
        }
        foreach (byte one in bytes)
        {
            state = BitOperations.Crc32C(state, one);
        }
        _state = state;
    }
}
