using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs;

/// <summary>Reads a Capture file, from a local disk or from bytes that a program supplies.</summary>
public static class CaptureFile
{
    /// <summary>
    /// Gives the events of a whole Capture file, one after the other, in the order in which they are stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing is read before the loop begins. The file is decoded block by block, on the caller's thread, and a second loop
    /// decodes it again. Several loops may run over one file at the same time, each on its own thread. The bytes must not change
    /// while a loop runs.
    /// </para>
    /// <para>
    /// Decoding keeps the thread busy and never waits. In an asynchronous program, run the loop on another thread if the file is
    /// large, for example inside <c>Task.Run</c>. The loop itself has to be in there: this call alone decodes nothing.
    /// </para>
    /// <para>
    /// If the file is damaged, or an event in it cannot be used, the loop gives the good events before the fault and then throws
    /// a <see cref="CaptureFormatException"/>. Nothing after the fault comes out. Of a damaged block, no event comes out.
    /// <see cref="CaptureFormatException.LastSequenceNumber"/> names the last event that the program has had.
    /// </para>
    /// <para>
    /// The decoder has limits, so the memory that a damaged or hostile file can make it use is bounded. The bound is not tight:
    /// a crafted file of less than 1 MB can need almost 2 GB. A sound file can go over a limit too, for instance with a very
    /// large block, and is then refused with <see cref="CaptureError.LimitExceeded"/>. A program cannot set the limits yet.
    /// <see cref="CaptureLimitName"/> gives their values.
    /// </para>
    /// <para>
    /// A call that collects the events, such as <c>ToList()</c> or F#'s <c>Seq.toList</c>, throws too, and then gives no list:
    /// the good events are lost with it. To keep them, add each one to a list in the loop.
    /// </para>
    /// <para>
    /// While the next block is decoded, only the event that came out last is still held here.
    /// </para>
    /// <para>
    /// One file cannot show whether there are events before its first one or after its last one. A file that was cut off exactly
    /// between two blocks looks whole.
    /// </para>
    /// </remarks>
    /// <param name="file">The file's bytes, all of them.</param>
    /// <returns>The events.</returns>
    /// <exception cref="CaptureFormatException">
    /// The file is damaged, goes over a limit, has a schema or a codec that Spruit does not read, or has an event that cannot be
    /// used. It comes from the loop, and not from this call. The same bytes fail again.
    /// </exception>
    /// <exception cref="OutOfMemoryException">
    /// There is not enough memory to begin or to go on. The file need not be at fault, so another try can succeed. It comes from
    /// the loop too.
    /// </exception>
    public static IEnumerable<EventHubsEvent> ReadEvents(ReadOnlyMemory<byte> file) =>
        ReadEvents(file, CaptureLimits.Default);

    /// <summary>The same with other limits.</summary>
    /// <exception cref="CaptureFormatException">As above, from the loop.</exception>
    internal static IEnumerable<EventHubsEvent> ReadEvents(ReadOnlyMemory<byte> file, CaptureLimits limits)
    {
        CaptureFileReader reader = new(file, limits, new ReadState());
        while (reader.ReadBlock())
        {
            foreach (EventHubsEvent found in reader.Events)
            {
                yield return found;
            }
            reader.ThrowIfAtFault();
        }
    }

    /// <summary>
    /// Gives the events of a Capture file on a local disk, one after the other, in the order in which they are stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The file is decoded one block at a time, and a bounded number of bytes is read ahead. So a large file does not have to fit
    /// into memory. The events, the limits and the errors about the file are those of
    /// <see cref="ReadEvents(ReadOnlyMemory{byte})"/> for the same bytes.
    /// </para>
    /// <para>
    /// Nothing is opened before the loop begins. Each loop opens the file, starts at its first event, and closes it when the
    /// loop ends or is left. Several loops can run at the same time. A relative path belongs to the folder that is the current
    /// one at the time of this call.
    /// </para>
    /// <para>
    /// The loop blocks its thread while it waits for the disk, or for the network if the file system is on one. In an
    /// asynchronous program, run the whole loop on another thread, for example inside <c>Task.Run</c>.
    /// In rare cases a pipe can still make the loop wait, and before .NET 11 a device can pass for an empty file. Give no path of
    /// the system's own files, such as those under <c>/proc</c> on Linux: some of them give their length as 0, and are very long or make the loop wait.
    /// </para>
    /// <para>
    /// The file must not change while a loop runs. Spruit notices only some changes, and then throws an
    /// <see cref="IOException"/>. Any other can go unnoticed, or look like damage. If the disk fails at bytes that the loop
    /// needs, it throws too. The good events before an error come out first, and Spruit does not try again. Another loop begins at
    /// the first event.
    /// </para>
    /// <para>
    /// An exception can hold the path, with the folder that a relative one was found in. If the path has a query or a fragment
    /// as a URL has them, or looks as if it held a password, those parts or the whole path are left out. This cannot find
    /// every secret, so the path and its folder must hold none.
    /// </para>
    /// </remarks>
    /// <param name="path">The path of a regular file, or of a link to one.</param>
    /// <returns>The events.</returns>
    /// <exception cref="ArgumentNullException">There is no path.</exception>
    /// <exception cref="ArgumentException">The path is empty, or cannot be one on this system.</exception>
    /// <exception cref="CaptureFormatException">
    /// The file is damaged, goes over a limit, has a schema or a codec that Spruit does not read, or has an event that cannot be
    /// used. An empty file is damaged. It comes from the loop, and not from this call. The same bytes fail again.
    /// </exception>
    /// <exception cref="IOException">
    /// The file cannot be opened or read, is no regular file (a folder, a pipe or a device), or has changed. It comes from the
    /// loop. For a file that is not there it is a <see cref="FileNotFoundException"/> or a
    /// <see cref="DirectoryNotFoundException"/>. It can come from this call itself, if the path is too long, or if it is a relative
    /// one and the current folder cannot be had.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read the file, or look at the current folder. It comes from the loop, or from this call for a relative path.</exception>
    /// <exception cref="OutOfMemoryException">
    /// There is not enough memory to begin or to go on. The file need not be at fault, so another try can succeed. It comes from
    /// the loop too.
    /// </exception>
    public static IEnumerable<EventHubsEvent> ReadEventsFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        LocalDisk disk = new(path);
        return ReadEventsFromFile(disk, disk.Name, CaptureLimits.Default);
    }

    /// <summary>The same with other limits, and from any disk.</summary>
    /// <exception cref="CaptureFormatException">As above, from the loop.</exception>
    /// <exception cref="IOException">As above, from the loop.</exception>
    /// <exception cref="UnauthorizedAccessException">As above, from the loop.</exception>
    internal static IEnumerable<EventHubsEvent> ReadEventsFromFile<TDisk>(
        TDisk disk,
        string? name,
        CaptureLimits limits
    )
        where TDisk : struct, IDisk
    {
        using LocalFileReader<TDisk> reader = new(disk, name, limits);
        while (reader.ReadBlock())
        {
            foreach (EventHubsEvent found in reader.Events)
            {
                yield return found;
            }
            reader.ThrowIfAtFault();
        }
    }
}
