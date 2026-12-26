using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>Reads the events of one file on a local disk, block after block. For one loop.</summary>
/// <remarks>
/// Every error about the file leaves it through <see cref="Confirm"/>: it counts only if the file still has the length that it
/// had. Otherwise what looks like damage can come from the change (CAP-37).
/// </remarks>
internal sealed class LocalFileReader<TDisk> : IDisposable
    where TDisk : struct, IDisk
{
    private readonly DiskSource<TDisk> _source;
    private readonly string? _name;
    private readonly CaptureFileReader _reader;

    /// <summary>Opens the file and reads its header.</summary>
    /// <exception cref="CaptureFormatException">The header is damaged, over a limit, or of a file that Spruit does not read.</exception>
    /// <exception cref="IOException">The file cannot be opened or read, is no regular file, or has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read the file.</exception>
    public LocalFileReader(TDisk disk, string? name, CaptureLimits limits)
    {
        _name = name;
        _source = new DiskSource<TDisk>(disk, limits);
        bool isRead = false;
        try
        {
            _reader = new CaptureFileReader(_source.BringHeader(), limits, new ReadState());
            isRead = true;
        }
        catch (CaptureFormatException fault)
        {
            Confirm(fault);
            throw;
        }
        finally
        {
            if (!isRead)
            {
                _source.Dispose();
            }
        }
    }

    /// <summary>The events of the block that was read last, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events => _reader.Events;

    /// <summary>
    /// Reads the next block into <see cref="Events"/>. False means the end of the file. After the caller has given the events
    /// out, it asks <see cref="ThrowIfAtFault"/> before it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit.</exception>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    public bool ReadBlock()
    {
        // The next block's bytes can take a while, and nobody needs the last one's events meanwhile.
        _reader.LetGo();
        try
        {
            return _reader.ReadBlock(_source.BringBlock(_reader.Blocks));
        }
        catch (CaptureFormatException fault)
        {
            Confirm(fault);
            throw;
        }
    }

    /// <summary>Ends the read if the block has an event that cannot be used.</summary>
    /// <exception cref="CaptureFormatException">It has one.</exception>
    /// <exception cref="IOException">It has one, and the file has changed, or its length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">It has one, and the file's length cannot be had.</exception>
    public void ThrowIfAtFault()
    {
        try
        {
            _reader.ThrowIfAtFault();
        }
        catch (CaptureFormatException fault)
        {
            Confirm(fault);
            throw;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _source.Dispose();

    /// <summary>Names the file in the error, if the file still has its length.</summary>
    /// <exception cref="IOException">It has another one, or the length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The length cannot be had, for want of a right.</exception>
    private void Confirm(CaptureFormatException fault)
    {
        if (!_source.HasSameLength())
        {
            throw FileWindow.Changed();
        }
        if (_name is not null)
        {
            fault.SetFile(_name);
        }
    }
}
