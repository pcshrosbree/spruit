using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The bytes of a file that have been read and are still needed, and all that is to be decided about reading more: which come
/// next, how far ahead, and what a failure means. For one loop.
/// </summary>
/// <remarks>
/// It reads nothing itself, and has no clock and no thread. Whoever drives it asks <see cref="NeedsHeader"/> until the answer is
/// no, and then <see cref="NeedsBlock"/> for one block after another. After each yes it makes one read into <see cref="Room"/>
/// and says what came of it, with <see cref="Add"/> or <see cref="ReadNothingAhead"/>. After any other failure of a disk, the window
/// is not used again. If a request to storage has failed, <see cref="PlanNoMore"/> comes next.
/// </remarks>
/// <param name="length">How long the file was when it was opened. Nothing is read beyond it (CAP-37).</param>
/// <param name="limits">One for a stored block bounds how far it reads ahead (CAP-35).</param>
/// <param name="part">
/// The most that one read asks for, if each is a request to storage. The window then takes whole parts, as far as it may. Null for a disk.
/// </param>
internal sealed class FileWindow(long length, CaptureLimits limits, int? part = null)
{
    /// <summary>How much one read asks for if it may, so that small blocks do not need a call to the system each.</summary>
    private const int ReadBytes = 64 * 1024;

    private readonly CaptureHeaderNeeds _header = new(limits);

    /// <summary>How far it reads ahead at most. 0 once a read that asked for bytes ahead has failed.</summary>
    private long _mostAhead = limits.MaxBlockBytes;

    /// <summary>It can be longer than what it holds.</summary>
    private byte[] _buffer = [];

    /// <summary>Where the buffer starts in the file.</summary>
    private long _start;

    /// <summary>How much of the buffer holds bytes of the file.</summary>
    private int _filled;

    /// <summary>The place in the file up to which the decoder needs the bytes.</summary>
    private long _needed;

    /// <summary>The place up to which the next read asks for them. The buffer has room for that.</summary>
    private long _target;

    /// <summary>How long the file was when it was opened.</summary>
    public long FileLength => length;

    /// <summary>Set once nothing more comes.</summary>
    private bool _isOver;

    /// <summary>What is there. It is valid until the next question.</summary>
    public CaptureWindow Bytes => new(new ReadOnlyMemory<byte>(_buffer)[.._filled], _start, length);

    /// <summary>Where the next read starts in the file: behind the bytes that are there.</summary>
    public long Place => _start + _filled;

    /// <summary>Where the next read puts its bytes, after a yes. It is as long as what the read asks for.</summary>
    public Memory<byte> Room => _buffer.AsMemory(_filled, (int)Math.Min(_target - Place, part ?? int.MaxValue)); // Within the buffer.

    /// <summary>Whether the next read, after a yes, also asks for bytes that nobody needs yet.</summary>
    public bool IsAhead => _target > _needed;

    /// <summary>The error for a file whose bytes or length are not what they were.</summary>
    public static IOException Changed() => new("The file has changed since it was opened.");

    /// <summary>Whether the header needs another read. If not, <see cref="Bytes"/> is enough to read it or to refuse it.</summary>
    public bool NeedsHeader()
    {
        if (Place < _needed)
        {
            return true;
        }
        if (_header.Next(Bytes) is not long needed)
        {
            return false;
        }
        // It arrives in many small steps, and all of it stays. So the buffer at least doubles, and a long header is not copied
        // for each of them.
        Plan(needed, from: 0, atLeast: Math.Min(2L * _buffer.Length, length));
        return true;
    }

    /// <summary>
    /// Whether the next block needs another read. If not, <see cref="Bytes"/> is enough to read it, to refuse it or to see the end of
    /// the file. The bytes before it are not needed any more.
    /// </summary>
    public bool NeedsBlock(CaptureBlocks blocks)
    {
        if (Place < _needed)
        {
            return true;
        }
        if (blocks.Needs(Bytes) is not long needed)
        {
            return false;
        }
        Plan(needed, blocks.Offset, atLeast: 0);
        return true;
    }

    /// <summary>Counts the bytes that a read has put into <see cref="Room"/>. They can be fewer than it asked for.</summary>
    /// <exception cref="IOException">There were none, so the file has got shorter.</exception>
    public void Add(int read)
    {
        if (read == 0)
        {
            throw Changed();
        }
        _filled += read;
    }

    /// <summary>
    /// To be called if a read has failed that also asked for bytes ahead (<see cref="IsAhead"/>). The next one asks for the needed ones alone: a
    /// failure in reading ahead waits until its bytes are needed (CAP-36).
    /// </summary>
    /// <remarks>
    /// It reads nothing ahead from then on. Otherwise each small block before the bad place would ask for that place again, and
    /// a failing disk can take seconds each time.
    /// </remarks>
    public void ReadNothingAhead()
    {
        _mostAhead = 0;
        _target = _needed;
    }

    /// <summary>
    /// To be called if a request has failed for good. What is there can still be enough for the decoder. A yes from then on means that needed
    /// bytes are missing. No room is made for them, and nothing is read.
    /// </summary>
    public void PlanNoMore() => _isOver = true;

    /// <summary>How many bytes behind the needed ones a plan takes in.</summary>
    /// <param name="wanted">So many if they may be. Below zero for none.</param>
    /// <param name="most">Never more than this.</param>
    /// <param name="needed">Where the needed bytes end in the file.</param>
    /// <param name="from">Where the bytes start that have to stay.</param>
    /// <param name="length">How long the file is.</param>
    /// <remarks>
    /// No sum here can overflow, however long the file is. All that stays has to fit into one array: a block that does would otherwise
    /// fail for the bytes behind it.
    /// </remarks>
    public static long Ahead(long wanted, long most, long needed, long from, long length) =>
        Math.Max(0, Math.Min(Math.Min(wanted, most), Math.Min(length - needed, Array.MaxLength - (needed - from))));

    /// <summary>
    /// Plans to read the bytes up to <paramref name="needed"/>, a place in the file behind those that are there, and some ahead of
    /// it. Those before <paramref name="from"/> are not needed any more.
    /// </summary>
    private void Plan(long needed, long from, long atLeast)
    {
        if (_isOver)
        {
            return;
        }
        long missing = needed - Place;
        long wanted = part is int whole ? (whole - (missing % whole)) % whole : ReadBytes - missing;
        long target = needed + Ahead(wanted, _mostAhead, needed, from, length);
        MakeRoom(target, from, atLeast);
        _needed = needed;
        _target = target;
    }

    /// <summary>
    /// Makes the buffer long enough to hold the file up to <paramref name="target"/>. Bytes are moved to its front only if they are in the way, so many small
    /// blocks from one read are moved once and not each time.
    /// </summary>
    private void MakeRoom(long target, long from, long atLeast)
    {
        if (target - _start <= _buffer.Length)
        {
            return;
        }
        int passed = (int)Math.Min(from - _start, _filled); // At most what the buffer holds.
        Span<byte> kept = _buffer.AsSpan(passed, _filled - passed);
        // The decoder has checked the length of what it asks for against the file and its limits.
        long room = target - _start - passed;
        byte[] buffer = room > _buffer.Length ? new byte[Math.Max(room, atLeast)] : _buffer;
        kept.CopyTo(buffer);
        _buffer = buffer;
        _start += passed;
        _filled -= passed;
    }
}
