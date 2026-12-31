using System.Buffers.Binary;
using System.Text.Unicode;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>Takes the form of an event as bytes, piece by piece. A struct implements it, so that a call costs no dispatch.</summary>
internal interface IFormSink
{
    /// <summary>Takes the next bytes. They are only lent for the call.</summary>
    /// <exception cref="ObjectDisposedException">What takes the bytes has been disposed of.</exception>
    public void Append(ReadOnlySpan<byte> bytes);
}

/// <summary>
/// Writes numbers, texts and bytes as CHECK-14 has them. It gathers small ones, since each call of the hash costs more than a few bytes do.
/// </summary>
/// <param name="sink">Gets the bytes.</param>
/// <param name="room">Where the bytes are gathered. It has to have <see cref="Size"/> bytes.</param>
internal ref struct FormPieces<TSink>(TSink sink, Span<byte> room)
    where TSink : struct, IFormSink
{
    internal const int Size = 512;

    private readonly TSink _sink = sink;
    private readonly Span<byte> _room = room;
    private int _used;

    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal void AddByte(byte one)
    {
        MakeRoom(1);
        _room[_used++] = one;
    }

    /// <summary>Adds a number in eight bytes, the highest first, and in two's complement.</summary>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal void AddNumber(long number)
    {
        MakeRoom(sizeof(long));
        BinaryPrimitives.WriteInt64BigEndian(_room[_used..], number);
        _used += sizeof(long);
    }

    /// <summary>Adds the 16 bytes of a run's name, in the order of its digits.</summary>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal void AddRun(RunName run)
    {
        AddNumber((long)(ulong)(run.Bits >> 64));
        AddNumber((long)(ulong)run.Bits);
    }

    /// <summary>Adds the length and then the bytes.</summary>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal void AddBytes(ReadOnlySpan<byte> bytes)
    {
        AddNumber(bytes.Length);
        if (bytes.Length > _room.Length)
        {
            Flush();
            _sink.Append(bytes);
            return;
        }
        MakeRoom(bytes.Length);
        bytes.CopyTo(_room[_used..]);
        _used += bytes.Length;
    }

    /// <summary>Adds the length in UTF-8 and then the text.</summary>
    /// <returns>False if the text has half of a surrogate pair. It is never mended, since two different texts would then look the same.</returns>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal bool TryAddText(string text)
    {
        if (!new FieldText(text).TryCountBytes(out long length))
        {
            return false;
        }
        AddNumber(length);
        ReadOnlySpan<char> rest = text;
        while (!rest.IsEmpty)
        {
            _ = Utf8.FromUtf16(rest, _room[_used..], out int read, out int written);
            _used += written;
            rest = rest[read..];
            if (!rest.IsEmpty)
            {
                // The next character doesn't fit any more. An empty room has space for each, so this ends.
                Flush();
            }
        }
        return true;
    }

    /// <summary>Hands on what has been gathered. Without this at the end, bytes are missing.</summary>
    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    internal void Flush()
    {
        _sink.Append(_room[.._used]);
        _used = 0;
    }

    /// <exception cref="ObjectDisposedException">The sink has been disposed of.</exception>
    private void MakeRoom(int length)
    {
        if (length > _room.Length - _used)
        {
            Flush();
        }
    }
}
