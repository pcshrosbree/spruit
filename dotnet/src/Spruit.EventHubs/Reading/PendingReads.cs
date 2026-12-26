namespace Spruit.EventHubs.Reading;

/// <summary>
/// Counts the loops over a path that have ended while a step of theirs has not come back from the system, or their file is not
/// closed. While there are too many, no new loop may begin.
/// </summary>
/// <remarks>Each of them holds a thread, a buffer and mostly an open file, for as long as the system takes.</remarks>
internal sealed class PendingReads
{
    /// <summary>With this many, a new loop is refused. A loop that runs already goes on, so there can be more.</summary>
    public const int Most = 16;

    private int _count;

    /// <summary>The one for the whole process. Tests have their own.</summary>
    public static PendingReads OfProcess { get; } = new();

    /// <summary>How many there are now.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>A loop has ended and left something behind.</summary>
    public void Add() => Interlocked.Increment(ref _count);

    /// <summary>What it left behind has come back, and its file is closed.</summary>
    public void Remove() => Interlocked.Decrement(ref _count);

    /// <summary>Refuses a new loop if too many have left something behind.</summary>
    /// <exception cref="TooManyPendingReadsException">There are too many.</exception>
    public void ThrowIfTooMany()
    {
        int count = Count;
        if (count >= Most)
        {
            throw new TooManyPendingReadsException(
                $"{count} earlier reads of files have not come back from the system, or their files are not closed yet. Spruit starts no new one until fewer than {Most} are left."
            );
        }
    }
}
