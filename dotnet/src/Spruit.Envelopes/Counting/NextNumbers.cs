using System.Buffers.Binary;
using System.Security.Cryptography;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Counting;

/// <summary>The numbers that the next batch, or the closing event, is about to use. As long as it isn't sent, the memory knows nothing of them (COUNT-5).</summary>
/// <remarks>
/// It makes the texts that all its events share, each once: the run's name, the confirmed number, and how the earlier runs ended. Nothing of
/// that changes as long as the batch is open.
/// </remarks>
internal sealed class NextNumbers(RunMemory memory)
{
    private const int NameBytes = 16;

    private string? _run;
    private string? _confirmed;
    private string? _ended;

    /// <summary>How many events have a number.</summary>
    internal long Count { get; private set; }

    /// <summary>The <c>source</c> of the last event that has a number.</summary>
    private string? _source;

    /// <summary>Whether there is a number for another event.</summary>
    internal bool HasNext => memory.HasNumberAfter(Count);

    /// <summary>The place of the next event. It stays the same until an event is noted.</summary>
    /// <exception cref="CryptographicException">The system gives no random bits for a run's name.</exception>
    internal RunPlace Next(bool isClosing = false)
    {
        _run ??= memory.OpenRun ?? DrawName();
        _confirmed ??= EnvelopeWriter.Padded(memory.Confirmed);
        long number = memory.Confirmed + Count + 1;
        return new RunPlace
        {
            Run = _run,
            Number = number,
            Confirmed = _confirmed,
            Ended = number == 1 ? _ended ??= memory.DescribeEarlier() : null,
            IsClosing = isClosing,
        };
    }

    /// <summary>Notes that the event at the next place is in the program's batch. It can't fail: the program has added the event already.</summary>
    internal void Note(string source)
    {
        Count++;
        _source = source;
    }

    /// <summary>Notes how the send of the batch ended. There must be an event in it. It can't fail.</summary>
    internal void NoteBatchSent(bool isConfirmed)
    {
        // Both are there with the first event.
        memory.NoteBatch(_run!, Count, _source!, isConfirmed);
    }

    /// <summary>Notes how the send of the closing event ended. Its place must have been asked for. It can't fail.</summary>
    internal void NoteClosingSent(bool isConfirmed)
    {
        // It is there with the place.
        memory.NoteClosing(_run!, isConfirmed);
    }

    /// <summary>A run's name: 128 bits of the system's source for cryptography. If that fails, its exception comes out, and no weaker source takes its place.</summary>
    /// <exception cref="CryptographicException">The system gives no random bits.</exception>
    private static string DrawName()
    {
        Span<byte> bits = stackalloc byte[NameBytes];
        RandomNumberGenerator.Fill(bits);
        return new RunName(BinaryPrimitives.ReadUInt128BigEndian(bits)).ToString();
    }
}
