using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// A file as the listing gave it. These belong together: a request for a part is made only from such an entry. Only <see cref="FileStart.Of"/> makes one.
/// </summary>
/// <param name="Name">The whole name, for an error about its contents.</param>
/// <param name="Entry">Its address.</param>
/// <param name="ETag">Its version. Every part has to be of this one.</param>
/// <param name="Length">How many bytes it has. Nothing behind them is asked for.</param>
internal sealed record StoredFile(string Name, EntryAddress Entry, string ETag, long Length);

/// <summary>What all requests for the parts of files have in common.</summary>
/// <param name="Container">The container of the files.</param>
/// <param name="Strategy">The program's, or Spruit's own.</param>
/// <param name="Hub">What the hub remembers of storage.</param>
/// <param name="Limit">For one part with all its tries. Null for none.</param>
/// <param name="Clock">The clock.</param>
internal sealed record PartSource(
    StorageContainer Container,
    IRetryStrategy Strategy,
    StorageMemory Hub,
    TimeSpan? Limit,
    TimeProvider Clock
)
{
    /// <summary>Puts a layer for faults around what sends. Null for none.</summary>
    public Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? Around { get; init; }

    /// <summary>Fetches the bytes from this place on, as many as the memory has room for.</summary>
    /// <param name="file">The file.</param>
    /// <param name="from">Where they start in it.</param>
    /// <param name="into">Where they go. It is lent until the task is over.</param>
    /// <param name="cancellationToken">The program's.</param>
    /// <exception cref="ArgumentException">They do not lie in the file.</exception>
    public Task<PartResult> FetchAsync(
        StoredFile file,
        long from,
        Memory<byte> into,
        CancellationToken cancellationToken
    ) =>
        PartRequest.RunAsync(
            Container,
            new FilePart(file.Entry, file.ETag, file.Length, from, into.Length),
            into,
            Strategy,
            Hub,
            Limit,
            Clock,
            cancellationToken,
            Around
        );
}

/// <summary>What a step of the read has come to.</summary>
internal enum FileStep
{
    /// <summary>A block is there. It can have no events.</summary>
    Block,

    /// <summary>The end of the file.</summary>
    End,

    /// <summary>Bytes that are needed cannot be had. <see cref="StorageFileReader.Failure"/> says why.</summary>
    Failed,
}

/// <summary>
/// Reads the events of one file from storage, block after block, with one request at a time. For one loop.
/// </summary>
/// <remarks>
/// What to read is for the <see cref="FileWindow"/> to say, as for a file on a disk, so both give the same events and errors. If a request
/// fails for good, the bytes before the first missing one still count: what the decoder makes of them comes out first, and a fault
/// in them is the error (CAP-36). Every end is final, and the loop calls nothing after it.
/// </remarks>
/// <param name="source">Where the parts come from.</param>
/// <param name="file">The file.</param>
/// <param name="limits">The limits of the read.</param>
/// <param name="state">The read goes on with it. It may have it from an earlier file.</param>
/// <param name="stop">The program's.</param>
/// <param name="part">The size of a part. Only a test takes another one.</param>
internal sealed class StorageFileReader(
    PartSource source,
    StoredFile file,
    CaptureLimits limits,
    ReadState state,
    CancellationToken stop,
    int part = StorageFileReader.PartBytes
)
{
    /// <summary>
    /// One request asks for so many bytes at most: 4 MiB, for every file. Each request takes a round trip and is paid for, and a part has to be in
    /// memory as a whole. The maintainer has chosen this size.
    /// </summary>
    public const int PartBytes = 4 * 1024 * 1024;

    private readonly FileWindow _window = new(file.Length, limits, part);
    private CaptureFileReader? _reader;

    /// <summary>A request that has failed for good. It waits until its bytes are needed.</summary>
    private PartResult? _failed;

    /// <summary>Why needed bytes cannot be had, once a step has said so.</summary>
    public FileFailure? Failure { get; private set; }

    /// <summary>The events of the block that was read last, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events => state.Events;

    /// <summary>There from a good end of <see cref="OpenAsync"/> on, and the loop calls nothing else before.</summary>
    private CaptureFileReader Reader => _reader!; // As the line above says.

    /// <summary>Reads the header.</summary>
    /// <returns>False if its bytes cannot be had. <see cref="Failure"/> says why.</returns>
    /// <exception cref="CaptureFormatException">The header is damaged, over a limit, or of a file that Spruit does not read.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async Task<bool> OpenAsync()
    {
        stop.ThrowIfCancellationRequested();
        while (_window.NeedsHeader())
        {
            if (!await TryFetchAsync().ConfigureAwait(false))
            {
                return false;
            }
        }
        try
        {
            _reader = new CaptureFileReader(_window.Bytes, limits, state);
            return true;
        }
        catch (CaptureFormatException fault)
        {
            fault.SetFile(file.Name);
            // An earlier file can have given it (ITEM-22). In a block, the decoder sees to it.
            fault.SetLast(state.Resolver.LastGiven);
            throw;
        }
    }

    /// <summary>
    /// Reads the next block into <see cref="Events"/>. After the caller has given the events out, it asks <see cref="ThrowIfAtFault"/> before
    /// it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async Task<FileStep> ReadBlockAsync()
    {
        // Before each block, also if its bytes are there already.
        if (stop.IsCancellationRequested)
        {
            if (_failed is { } failed)
            {
                // The cancellation does not replace what the strategy threw (decision 0104, point 1). This throws in each case.
                Failure = FileFailure.Of(failed, state.Resolver.LastGiven, stop);
            }
            stop.ThrowIfCancellationRequested();
        }
        Reader.LetGo();
        while (_window.NeedsBlock(Reader.Blocks))
        {
            if (!await TryFetchAsync().ConfigureAwait(false))
            {
                return FileStep.Failed;
            }
        }
        try
        {
            return Reader.ReadBlock(_window.Bytes) ? FileStep.Block : FileStep.End;
        }
        catch (CaptureFormatException fault)
        {
            fault.SetFile(file.Name);
            throw;
        }
    }

    /// <summary>Ends the read if the block has an event that cannot be used.</summary>
    /// <remarks>It does not ask for the length again, as for a file on a disk. Each part was of the listed version.</remarks>
    /// <exception cref="CaptureFormatException">It has one.</exception>
    public void ThrowIfAtFault()
    {
        try
        {
            Reader.ThrowIfAtFault();
        }
        catch (CaptureFormatException fault)
        {
            fault.SetFile(file.Name);
            throw;
        }
    }

    /// <summary>Fetches the next part. If a request has failed before, there is none.</summary>
    /// <returns>False if the read ends here, since the bytes that are missing are needed.</returns>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async Task<bool> TryFetchAsync()
    {
        if (_failed is { } failed)
        {
            Failure = FileFailure.Of(failed, state.Resolver.LastGiven, stop);
            return false;
        }
        // The piece of the window is lent until the task is over.
        PartResult result = await source.FetchAsync(file, _window.Place, _window.Room, stop).ConfigureAwait(false);
        if (result.BytesFromTheStart > 0)
        {
#pragma warning disable Ex0100 // Only for no bytes at all: to the window, that means that the file has got shorter.
            _window.Add(result.BytesFromTheStart);
#pragma warning restore Ex0100
        }
        if (!result.Request.HasAnswer(out StorageAnswer<int> answer) || !answer.HasValue(out _))
        {
            _failed = result;
            _window.PlanNoMore();
        }
        return true;
    }
}
