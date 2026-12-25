using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Says when a buffer that is used again for each block has become far too large for what the blocks put into it now. Without
/// it, one unusually large block would hold its memory until the read ends. For one buffer, and one caller at a time.
/// </summary>
/// <remarks>
/// It waits for several blocks in a row that use little, so that a large one now and then does not cost new memory each time.
/// </remarks>
/// <param name="alwaysKept">A buffer that never held more than this is always kept.</param>
[StructLayout(LayoutKind.Auto)]
internal struct SpareRoom(long alwaysKept)
{
    /// <summary>How many blocks in a row that use little it waits for.</summary>
    public const int Blocks = 16;

    /// <summary>A block uses little if it puts less into the buffer than one part in so many of the most.</summary>
    private const int Parts = 4;

    private readonly long _alwaysKept = alwaysKept;

    /// <summary>The most that a block has put into the buffer since that was new.</summary>
    private long _most;
    private int _blocks;

    /// <summary>
    /// Counts a block that put so much into the buffer. True if the buffer is to be given back before the next one: then
    /// <see cref="StartAgain"/> is to be called.
    /// </summary>
    public bool IsTooMuchAfter(long used)
    {
        _most = Math.Max(_most, used);
        // The division rounds down, so it is of one less: a use just below a quarter is little too.
        bool little = _most > _alwaysKept && used <= (_most - 1) / Parts;
        _blocks = little ? _blocks + 1 : 0;
        return _blocks >= Blocks;
    }

    /// <summary>To be called when the buffer has been given back. What came before does not count for a new one.</summary>
    public void StartAgain() =>
        // The first block after this is the most so far, and so sets the count back.
        _most = 0;
}
