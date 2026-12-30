namespace Spruit.Envelopes.Counting;

/// <summary>Whose turn it is on the object that counts (COUNT-12): one mark, which is changed in single atomic steps.</summary>
/// <remarks>
/// <para>
/// The mark is null if no batch is open and no call runs. Otherwise it is <see cref="Short"/>, or an object that belongs to one batch or one
/// closing event alone: a batch has one for being open, one for an event that is being added, and one for being sent. So a call finds
/// its own batch's mark, or none that it could take for it. That holds for an old send too, however late it ends.
/// </para>
/// <para>
/// It is no lock. To enter a lock can fail while another thread holds it, and then an event that the program has added would not be
/// noted. These steps can't fail.
/// </para>
/// </remarks>
internal sealed class Turn
{
    private const int PauseRounds = 20;

    private object? _mark;

    /// <summary>The mark of a call that is about to change the mark again, after a few steps and none of the program's code.</summary>
    internal static object Short { get; } = new();

    /// <summary>Changes the mark if it is the first one. Of several calls that try it at the same moment, one succeeds.</summary>
    internal bool TryChange(object? from, object? to) => TryChange(from, to, out _);

    /// <summary>The same, and says which mark it found.</summary>
    internal bool TryChange(object? from, object? to, out object? found)
    {
        found = Interlocked.CompareExchange(ref _mark, to, from);
        return ReferenceEquals(found, from);
    }

    /// <summary>Changes the mark. Only the call whose mark it is may do that.</summary>
    internal void Change(object? to) => Volatile.Write(ref _mark, to);

    /// <summary>
    /// Lets another thread do a few steps. It never sleeps, as <see cref="SpinWait"/> does after a while, since a thread that sleeps can be
    /// interrupted, and whoever waits here must not fail.
    /// </summary>
    internal static void Pause()
    {
        if (!Thread.Yield())
        {
            Thread.SpinWait(PauseRounds);
        }
    }
}
