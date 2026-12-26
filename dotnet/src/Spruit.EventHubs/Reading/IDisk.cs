using Microsoft.Win32.SafeHandles;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// What the read of a local file asks of the operating system. It has no state: whoever opens a file has its handle. It is a
/// seam so that tests can have a disk that fails as they tell it to, which no real one does. The reader takes it as a type
/// argument, so no call is an interface call.
/// </summary>
/// <remarks>
/// A disk throws an <see cref="IOException"/> or an <see cref="UnauthorizedAccessException"/>, and none of them holds more of
/// the path than an error may.
/// </remarks>
internal interface IDisk
{
    /// <summary>Opens the file. The caller closes it.</summary>
    /// <exception cref="IOException">There is no such file, it is no regular file, or it cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    public SafeFileHandle Open();

    /// <summary>How long the opened file is now.</summary>
    /// <exception cref="IOException">The length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, for want of a right.</exception>
    public long GetLength(SafeFileHandle file);

    /// <summary>
    /// Reads bytes from <paramref name="place"/> in the opened file on, and returns how many there were. 0 means that the file has
    /// none there.
    /// </summary>
    /// <exception cref="IOException">The read failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, for want of a right.</exception>
    public int Read(SafeFileHandle file, Span<byte> into, long place);

    /// <summary>Closes the file. That can take as long as a read, on a network drive for example.</summary>
    public void Close(SafeFileHandle file);
}
