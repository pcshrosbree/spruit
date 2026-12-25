using Microsoft.Win32.SafeHandles;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Brings a file's bytes from a local disk as the decoder asks for them. It has the bytes of one loop that have been read and
/// are still needed.
/// </summary>
internal sealed class DiskSource<TDisk> : IDisposable
    where TDisk : struct, IDisk
{
    /// <summary>How much one read asks for, if no more is needed and nothing sets a lower bound. So small blocks do not need a call to the system each.</summary>
    private const int ReadBytes = 64 * 1024;

    private readonly TDisk _disk;
    private readonly CaptureLimits _limits;
    private readonly SafeFileHandle _file;

    /// <summary>How long the file was when it was opened. Nothing is read beyond it (CAP-37).</summary>
    private readonly long _length;

    /// <summary>How far it reads ahead at most. 0 once a read that asked for bytes ahead has failed.</summary>
    private long _mostAhead;

    /// <summary>It is longer than what it holds.</summary>
    private byte[] _buffer = [];

    /// <summary>Where the buffer starts in the file.</summary>
    private long _start;

    /// <summary>How much of the buffer holds bytes of the file.</summary>
    private int _filled;

    /// <summary>Opens the file and asks for its length.</summary>
    /// <exception cref="IOException">It cannot be opened, or is no regular file.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    public DiskSource(TDisk disk, CaptureLimits limits)
    {
        _disk = disk;
        _limits = limits;
        _mostAhead = limits.MaxBlockBytes;
        _file = disk.Open();
        bool open = false;
        try
        {
            _length = disk.GetLength(_file);
            open = true;
        }
        finally
        {
            if (!open)
            {
                _file.Dispose();
            }
        }
    }

    private CaptureWindow Window => new(new ReadOnlyMemory<byte>(_buffer)[.._filled], _start, _length);

    /// <summary>Where the bytes that are there end.</summary>
    private long End => _start + _filled;

    /// <summary>Whether the file still has the length that it had when it was opened.</summary>
    /// <exception cref="IOException">The length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, for want of a right.</exception>
    public bool HasSameLength() => _disk.GetLength(_file) == _length;

    /// <summary>Reads until the header is there. The window is valid until the next call.</summary>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    public CaptureWindow BringHeader()
    {
        CaptureHeaderNeeds needs = new(_limits);
        while (needs.Next(Window) is long needed)
        {
            ReadUpTo(needed, from: 0);
        }
        return Window;
    }

    /// <summary>Reads until the next block is there. The window is valid until the next call.</summary>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    public CaptureWindow BringBlock(CaptureBlocks blocks)
    {
        while (blocks.Needs(Window) is long needed)
        {
            ReadUpTo(needed, blocks.Offset);
        }
        return Window;
    }

    /// <summary>The error for a file whose bytes or length are not what they were.</summary>
    public static IOException Changed() => new("The file has changed since it was opened.");

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    /// <summary>
    /// Reads the bytes up to <paramref name="needed"/>, a place in the file behind those that are there, and some ahead of it.
    /// Those before <paramref name="from"/> are not needed any more.
    /// </summary>
    /// <remarks>
    /// If a read that also asks for bytes ahead fails, it asks once more for the needed ones alone: a failure in reading ahead
    /// waits until its bytes are needed (CAP-36). It reads nothing ahead from then on. Otherwise each small block before the
    /// bad place would ask for that place again, and a failing disk can take seconds each time.
    /// </remarks>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    private void ReadUpTo(long needed, long from)
    {
        long ahead = Math.Min(Math.Min(End + ReadBytes, needed + _mostAhead), _length);
        long target = Math.Max(needed, ahead);
        MakeRoom(target, from);
        while (End < needed)
        {
            int read;
            try
            {
                read = _disk.Read(_file, _buffer.AsSpan(_filled, (int)(target - End)), End); // Within the buffer.
            }
            catch (Exception fault) when (target > needed && fault is IOException or UnauthorizedAccessException)
            {
                _mostAhead = 0;
                target = needed;
                continue;
            }
            if (read == 0)
            {
                throw Changed();
            }
            _filled += read;
        }
    }

    /// <summary>
    /// Makes the buffer long enough to hold the file up to <paramref name="target"/>. Bytes are moved to its front only if they
    /// are in the way, so many small blocks from one read are moved once and not each time.
    /// </summary>
    private void MakeRoom(long target, long from)
    {
        if (target - _start <= _buffer.Length)
        {
            return;
        }
        int passed = (int)Math.Min(from - _start, _filled); // At most what the buffer holds.
        Span<byte> kept = _buffer.AsSpan(passed, _filled - passed);
        // The decoder has checked the length of what it asks for against the file and its limits.
        long length = target - _start - passed;
        byte[] buffer = length > _buffer.Length ? new byte[length] : _buffer;
        kept.CopyTo(buffer);
        _buffer = buffer;
        _start += passed;
        _filled -= passed;
    }
}
