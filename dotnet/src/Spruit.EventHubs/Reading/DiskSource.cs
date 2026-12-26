using Microsoft.Win32.SafeHandles;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Brings a file's bytes from a local disk as the decoder asks for them. It opens the file, reads and closes it. What to read
/// is for the <see cref="FileWindow"/> to say. For one loop.
/// </summary>
internal sealed class DiskSource<TDisk> : IDisposable
    where TDisk : struct, IDisk
{
    private readonly TDisk _disk;
    private readonly SafeFileHandle _file;
    private readonly FileWindow _window;

    /// <summary>Opens the file and asks for its length.</summary>
    /// <exception cref="IOException">It cannot be opened, or is no regular file.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    public DiskSource(TDisk disk, CaptureLimits limits)
    {
        _disk = disk;
        _file = disk.Open();
        bool open = false;
        try
        {
            _window = new FileWindow(disk.GetLength(_file), limits);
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

    /// <summary>Whether the file still has the length that it had when it was opened.</summary>
    /// <exception cref="IOException">The length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, for want of a right.</exception>
    public bool HasSameLength() => _disk.GetLength(_file) == _window.FileLength;

    /// <summary>Reads until the header is there. The window is valid until the next call.</summary>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    public CaptureWindow BringHeader()
    {
        while (_window.NeedsHeader())
        {
            ReadOnce();
        }
        return _window.Bytes;
    }

    /// <summary>Reads until the next block is there. The window is valid until the next call.</summary>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    public CaptureWindow BringBlock(CaptureBlocks blocks)
    {
        while (_window.NeedsBlock(blocks))
        {
            ReadOnce();
        }
        return _window.Bytes;
    }

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();

    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    private void ReadOnce()
    {
        int read;
        try
        {
            read = _disk.Read(_file, _window.Room.Span, _window.Place);
        }
        catch (Exception fault) when (_window.IsAhead && fault is IOException or UnauthorizedAccessException)
        {
            _window.ReadNothingAhead();
            return;
        }
        _window.Add(read);
    }
}
