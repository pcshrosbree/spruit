using System.Runtime.CompilerServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs;

/// <summary>Reads a Capture file, from a local disk or from bytes that a program supplies.</summary>
public static class CaptureFile
{
    /// <summary>What each step of an asynchronous read may take, unless the program says otherwise (decision 0085).</summary>
    internal static readonly TimeSpan s_stepLimit = TimeSpan.FromMinutes(5);

    /// <summary>The longest time that .NET's timers take.</summary>
    private static readonly TimeSpan s_longestLimit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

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

#pragma warning disable RS0026 // Both forms leave the token out if the program has none. A later form gets no optional parameter.
    /// <summary>
    /// Gives the events of a Capture file on a local disk, one after the other, and keeps the caller's thread free while it waits for
    /// the disk. Each step of the disk may take five minutes.
    /// </summary>
    /// <remarks><inheritdoc cref="ReadEventsFromFileAsync(string, TimeSpan, CancellationToken)" path="/remarks/node()"/></remarks>
    /// <param name="path">The path of a regular file, or of a link to one.</param>
    /// <param name="cancellationToken">Ends the loop. One that comes with <c>WithCancellation</c> counts too.</param>
    /// <returns>The events.</returns>
    /// <exception cref="ArgumentNullException">There is no path.</exception>
    /// <exception cref="ArgumentException">The path is empty, or cannot be one on this system.</exception>
    /// <exception cref="CaptureFormatException">As for <see cref="ReadEventsFromFile(string)"/>. It comes from the loop.</exception>
    /// <exception cref="IOException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    /// <exception cref="TooManyPendingReadsException">Sixteen or more earlier loops have left a step of the disk behind. It comes from the loop.</exception>
    /// <exception cref="UnauthorizedAccessException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    /// <exception cref="TimeoutException">A step of the disk, other than closing, took longer than five minutes. It comes from the loop.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled. It comes from the loop.</exception>
    /// <exception cref="OutOfMemoryException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    public static IAsyncEnumerable<EventHubsEvent> ReadEventsFromFileAsync(
        string path,
        CancellationToken cancellationToken = default
    ) => ReadEventsFromFileAsync(path, s_stepLimit, cancellationToken);

    /// <summary>
    /// Gives the events of a Capture file on a local disk, one after the other, keeps the caller's thread free while it waits for the
    /// disk, and has a limit of the program's own for each step of the disk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The events, their order and the errors about the file are those of <see cref="ReadEventsFromFile(string)"/>, and so is
    /// what it says about paths, about files that change and about secrets in a path. Nothing is opened before the loop begins, and
    /// each loop opens the file and closes it.
    /// </para>
    /// <para>
    /// Each loop has a thread of its own for the disk, so 200 files that are read side by side have 200 threads. Decoding a block keeps
    /// the thread busy on which the loop goes on, and never waits.
    /// </para>
    /// <para>
    /// The thread and the open file stay until the enumerator is disposed. <c>await foreach</c> does that, however it ends. A program that calls
    /// <c>GetAsyncEnumerator</c> itself has to call <c>DisposeAsync</c>, also after a cancellation.
    /// </para>
    /// <para>
    /// Opening the file, asking for its length, each read and closing it are steps, and each may take as long as the limit. If one takes
    /// longer, the loop ends with a <see cref="TimeoutException"/> (but for closing), and nothing is tried again. If the program cancels, the
    /// loop ends with an <see cref="OperationCanceledException"/>. In both cases it does not wait for the disk. The events of the
    /// block that is being decoded are given out before, if its bytes have all come. After a fault in the file, asking for its length
    /// once more is such a step too, and if it does not come back, the fault is not reported.
    /// </para>
    /// <para>
    /// The system cannot always take a step back. One that is left behind keeps its thread, its memory and the open file until the
    /// system gives it back. While sixteen or more loops have left something behind, a new one fails with a
    /// <see cref="TooManyPendingReadsException"/>, before it opens its file.
    /// </para>
    /// <para>
    /// Otherwise the loop ends only when closing the file has come back, so a program can then mostly delete or move it. If closing
    /// fails, takes longer than the limit, or the program cancels meanwhile, the loop ends as it would have, and the file can still be
    /// open. So the end of a loop, also of one that the program leaves early, can take as long as the limit.
    /// </para>
    /// </remarks>
    /// <param name="path">The path of a regular file, or of a link to one.</param>
    /// <param name="timeout">
    /// The most that each step of the disk may take, longer than zero and no longer than about 49 days.
    /// <see cref="Timeout.InfiniteTimeSpan"/> means no limit. It is counted in whole milliseconds, rounded up.
    /// </param>
    /// <param name="cancellationToken">Ends the loop. One that comes with <c>WithCancellation</c> counts too.</param>
    /// <returns>The events.</returns>
    /// <exception cref="ArgumentNullException">There is no path.</exception>
    /// <exception cref="ArgumentException">The path is empty, or cannot be one on this system.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The limit is zero or less, and not <see cref="Timeout.InfiniteTimeSpan"/>, or it is too long.</exception>
    /// <exception cref="CaptureFormatException">As for <see cref="ReadEventsFromFile(string)"/>. It comes from the loop.</exception>
    /// <exception cref="IOException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    /// <exception cref="TooManyPendingReadsException">Sixteen or more earlier loops have left a step of the disk behind. It comes from the loop.</exception>
    /// <exception cref="UnauthorizedAccessException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    /// <exception cref="TimeoutException">A step of the disk, other than closing, took longer than <paramref name="timeout"/>. It comes from the loop.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled. It comes from the loop.</exception>
    /// <exception cref="OutOfMemoryException">As for <see cref="ReadEventsFromFile(string)"/>.</exception>
    public static IAsyncEnumerable<EventHubsEvent> ReadEventsFromFileAsync(
        string path,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
#pragma warning disable RS0030 // The place that sets the default clock.
        return ReadEventsFromFileAsync(path, timeout, TimeProvider.System, cancellationToken);
#pragma warning restore RS0030
    }
#pragma warning restore RS0026

    /// <summary>The same by any clock.</summary>
    /// <exception cref="ArgumentNullException">As above.</exception>
    /// <exception cref="ArgumentException">As above.</exception>
    /// <exception cref="ArgumentOutOfRangeException">As above.</exception>
    /// <exception cref="IOException">As above, from the loop, and if the current folder cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    /// <exception cref="CaptureFormatException">As above, from the loop.</exception>
    /// <exception cref="TimeoutException">As above, from the loop.</exception>
    /// <exception cref="OperationCanceledException">As above, from the loop.</exception>
    internal static IAsyncEnumerable<EventHubsEvent> ReadEventsFromFileAsync(
        string path,
        TimeSpan timeout,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (timeout != Timeout.InfiniteTimeSpan && (timeout <= TimeSpan.Zero || timeout > s_longestLimit))
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "The limit has to be longer than zero and no longer than about 49 days, or Timeout.InfiniteTimeSpan for none."
            );
        }
        LocalDisk disk = new(path);
        StepLimit limit = new(timeout, clock);
        return ReadEventsFromFileAsync(
            disk,
            disk.Name,
            CaptureLimits.Default,
            limit,
            PendingReads.OfProcess,
            cancellationToken,
            CancellationToken.None
        );
    }

    /// <summary>
    /// The same with other limits, from any disk, by any clock and with a count of its own. The last argument is for the loop alone to
    /// give: what a caller gave here, .NET would link with it.
    /// </summary>
    /// <exception cref="CaptureFormatException">As above, from the loop.</exception>
    /// <exception cref="IOException">As above, from the loop.</exception>
    /// <exception cref="UnauthorizedAccessException">As above, from the loop.</exception>
    /// <exception cref="TimeoutException">As above, from the loop.</exception>
    /// <exception cref="OperationCanceledException">As above, from the loop.</exception>
    internal static async IAsyncEnumerable<EventHubsEvent> ReadEventsFromFileAsync<TDisk>(
        TDisk disk,
        string? name,
        CaptureLimits limits,
        StepLimit limit,
        PendingReads pending,
        CancellationToken ofCall,
        [EnumeratorCancellation] CancellationToken ofLoop
    )
        where TDisk : struct, IDisk
    {
        AsyncFileReader<TDisk> reader = new(disk, name, limits, limit, pending, new LoopTokens(ofCall, ofLoop));
        try
        {
            await reader.OpenAsync().ConfigureAwait(false);
            while (await reader.ReadBlockAsync().ConfigureAwait(false))
            {
                foreach (EventHubsEvent found in reader.Events)
                {
                    yield return found;
                }
                await reader.ThrowIfAtFaultAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await reader.CloseAsync().ConfigureAwait(false);
        }
    }
}
