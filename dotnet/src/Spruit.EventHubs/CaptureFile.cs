using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs;

/// <summary>Reads a Capture file from bytes that a program supplies.</summary>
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
}
