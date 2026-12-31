using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Spruit.Envelopes.Checking;

/// <summary>
/// The hashes of one check, all with one secret key (CHECK-14). Nothing gives the key back: it is wiped once the hash has taken it in, and the hash's own
/// object is hidden from a debugger's view.
/// </summary>
internal sealed class EventHasher : IDisposable
{
    internal const int KeySize = 32;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly IncrementalHash _hmac;

    private readonly EventForm _form = new();

    /// <summary>Draws the key.</summary>
    /// <param name="fillWithRandomBits">Fills what it is given with secret random bits, or throws. What it throws comes out unchanged.</param>
    /// <exception cref="CryptographicException">The system's library can't make the hash.</exception>
    internal EventHasher(Action<Span<byte>> fillWithRandomBits)
    {
        Span<byte> key = stackalloc byte[KeySize];
        try
        {
            fillWithRandomBits(key);
            _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Gives the 16 bytes by which the list knows the event. If it ends with an exception, such as for a lack of memory, the object can't be used any more.
    /// </summary>
    /// <returns>Whether the event can be compared. If not, there is no hash.</returns>
    /// <exception cref="ObjectDisposedException">The object has been disposed of, or an earlier call has ended with an exception.</exception>
    internal bool TryHash(RunName run, long number, in EventContent content, out UInt128 hash)
    {
        bool isDone = false;
        try
        {
            bool isComparable = _form.TryWrite(run, number, content, new HashSink(_hmac));
            // It is taken in any case: an event that turned out not to be comparable has left bytes behind, and they mustn't get into the next hash.
            UInt128 taken = TakeHash();
            hash = isComparable ? taken : default;
            isDone = true;
            return isComparable;
        }
        finally
        {
            EndUnless(isDone);
        }
    }

    /// <summary>Gives a value for a table whose keys are a run and a number.</summary>
    /// <remarks>
    /// Strangers choose both. Without the key, they can't tell which of them get the same value or the same place in the table, and the check never shows it.
    /// The value is made of 24 bytes, and the form of an event has 50 at least, so it says nothing about the hash of an event.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The object has been disposed of, or an earlier call has ended with an exception.</exception>
    internal uint HashNumber(RunName run, long number)
    {
        Span<byte> key = stackalloc byte[24];
        BinaryPrimitives.WriteUInt128BigEndian(key, run.Bits);
        BinaryPrimitives.WriteInt64BigEndian(key[16..], number);
        bool isDone = false;
        try
        {
            _hmac.AppendData(key);
            uint hash = (uint)TakeHash();
            isDone = true;
            return hash;
        }
        finally
        {
            EndUnless(isDone);
        }
    }

    public void Dispose() => _hmac.Dispose();

    /// <summary>
    /// After an exception, bytes can be left in the hash. With them, somebody could make the next event look like another one, which would then be left out.
    /// So nothing is hashed any more.
    /// </summary>
    private void EndUnless(bool isDone)
    {
        if (!isDone)
        {
            _hmac.Dispose();
        }
    }

    /// <summary>Gives the first 16 bytes of the hash over all that was appended, and begins a new one.</summary>
    /// <exception cref="ObjectDisposedException">The object has been disposed of.</exception>
    private UInt128 TakeHash()
    {
        Span<byte> all = stackalloc byte[HMACSHA256.HashSizeInBytes];
        _ = _hmac.GetHashAndReset(all);
        return BinaryPrimitives.ReadUInt128BigEndian(all);
    }

    private readonly struct HashSink(IncrementalHash hmac) : IFormSink
    {
        /// <inheritdoc/>
        public void Append(ReadOnlySpan<byte> bytes) => hmac.AppendData(bytes);
    }
}
