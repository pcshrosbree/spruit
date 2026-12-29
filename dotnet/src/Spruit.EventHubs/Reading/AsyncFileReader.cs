using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Reads the events of one file on a local disk as <see cref="LocalFileReader{TDisk}"/> does, without holding the caller's thread
/// while it waits for the disk. For one loop.
/// </summary>
/// <remarks>
/// What to read is for the same <see cref="FileWindow"/> to say, so both give the same events and errors. Each step of the disk has
/// the limit. If the time is up or the program cancels, the loop goes on at once, and the step stays behind on its
/// <see cref="DiskThread{TDisk}"/>.
/// </remarks>
internal sealed class AsyncFileReader<TDisk>(
    TDisk disk,
    string? name,
    CaptureLimits limits,
    StepLimit limit,
    PendingReads pending,
    LoopTokens tokens
)
    where TDisk : struct, IDisk
{
    private readonly DiskThread<TDisk> _thread = new(disk, pending);
    private FileWindow _window = new(0, limits);
    private CaptureFileReader? _reader;

    /// <summary>
    /// The wait for the step that was asked for last. It says by itself whether the time for the step was up, so that is known also if the method that asked for it has not gone
    /// on yet.
    /// </summary>
    private StepWait? _last;

    /// <summary>The events of the block that was read last, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events => Reader.Events;

    /// <summary>There from the end of <see cref="OpenAsync"/> on, and the loop calls nothing else before.</summary>
    private CaptureFileReader Reader => _reader!; // As the line above says.

    /// <summary>Opens the file and reads its header.</summary>
    /// <exception cref="CaptureFormatException">The header is damaged, over a limit, or of a file that Spruit does not read.</exception>
    /// <exception cref="IOException">The file cannot be opened or read, is no regular file, or has changed. Or too many earlier loops have left a step behind.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read the file.</exception>
    /// <exception cref="TimeoutException">A step took too long.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    public async Task OpenAsync()
    {
        tokens.ThrowIfCancelled();
        pending.ThrowIfTooMany();
        await StepAsync(DiskStep.Open).ConfigureAwait(false);
        _window = new FileWindow(await StepAsync(DiskStep.GetLength).ConfigureAwait(false), limits);
        while (_window.NeedsHeader())
        {
            await ReadOnceAsync().ConfigureAwait(false);
        }
        try
        {
            _reader = new CaptureFileReader(_window.Bytes, limits, new ReadState());
        }
        catch (CaptureFormatException fault)
        {
            await ConfirmAsync(fault).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reads the next block into <see cref="Events"/>. False means the end of the file. After the caller has given the events
    /// out, it asks <see cref="ThrowIfAtFaultAsync"/> before it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit.</exception>
    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    /// <exception cref="TimeoutException">A step took too long.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    public async Task<bool> ReadBlockAsync()
    {
        // Also if the block's bytes are there already.
        tokens.ThrowIfCancelled();
        Reader.LetGo();
        while (_window.NeedsBlock(Reader.Blocks))
        {
            await ReadOnceAsync().ConfigureAwait(false);
        }
        try
        {
            return Reader.ReadBlock(_window.Bytes);
        }
        catch (CaptureFormatException fault)
        {
            await ConfirmAsync(fault).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Ends the read if the block has an event that cannot be used.</summary>
    /// <exception cref="CaptureFormatException">It has one.</exception>
    /// <exception cref="IOException">It has one, and the file has changed, or its length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">It has one, and the file's length cannot be had.</exception>
    /// <exception cref="TimeoutException">It has one, and asking for the file's length took too long.</exception>
    /// <exception cref="OperationCanceledException">It has one, and the program has cancelled.</exception>
    public async Task ThrowIfAtFaultAsync()
    {
        try
        {
            Reader.ThrowIfAtFault();
        }
        catch (CaptureFormatException fault)
        {
            await ConfirmAsync(fault).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Has the file closed, however the loop has ended, and waits for it up to the limit. If the program has cancelled, or the time for the
    /// step before was up, it waits for nothing. Only a lack of memory for this wait
    /// can throw here, and the file is closed then too: how the loop ends has been settled before.
    /// </summary>
    public async Task CloseAsync()
    {
        bool isClosed = false;
        try
        {
            isClosed =
                _last is not { WasTooLong: true }
                && !tokens.AreCancelled
                && _thread.IsStarted
                && (await AskAsync(DiskStep.Close).ConfigureAwait(false)).End == StepEnd.Answered;
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run. The loop has ended all the same, and counts until the file is closed.
            _thread.Leave();
            throw;
        }
        finally
        {
            // Also if there was no memory to ask for the closing. The thread then closes the file by itself.
            if (!isClosed)
            {
                _thread.Leave();
            }
        }
    }

    /// <exception cref="IOException">The disk failed, or the file has changed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    /// <exception cref="TimeoutException">It took too long.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    private async Task ReadOnceAsync()
    {
        long read;
        try
        {
            read = await StepAsync(DiskStep.Read).ConfigureAwait(false);
        }
        catch (Exception fault) when (_window.IsAhead && fault is IOException or UnauthorizedAccessException)
        {
            _window.ReadNothingAhead();
            return;
        }
        _window.Add((int)read);
    }

    /// <summary>
    /// Names the file in the error, if the file still has its length. Otherwise what looks like damage can come from the change
    /// (CAP-37).
    /// </summary>
    /// <remarks>
    /// This is a step like the others. If its time is up or the program has cancelled, that ends the loop, and not the fault: without
    /// the answer nobody can say which of the two it is.
    /// </remarks>
    /// <exception cref="IOException">It has another one, or the length cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The length cannot be had, for want of a right.</exception>
    /// <exception cref="TimeoutException">Asking for the length took too long.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    private async Task ConfirmAsync(CaptureFormatException fault)
    {
        if (await StepAsync(DiskStep.GetLength).ConfigureAwait(false) != _window.FileLength)
        {
            throw FileWindow.Changed();
        }
        if (name is not null)
        {
            fault.SetFile(name);
        }
    }

    /// <summary>Has the thread do a step, and waits for it. A step that is not back in time is left behind.</summary>
    /// <exception cref="IOException">The disk failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The disk failed, for want of a right.</exception>
    /// <exception cref="TimeoutException">It took too long.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled, or the loop has ended already and nobody hears of this.</exception>
    private async Task<long> StepAsync(DiskStep step)
    {
        // Before anything is made for the wait, since that can fail.
        tokens.ThrowIfCancelled();
        DiskResult result = await AskAsync(step).ConfigureAwait(false);
        if (result.End == StepEnd.Refused)
        {
            // The loop has ended, so nobody waits for this. As a failure, .NET would tell the program of it.
            throw new OperationCanceledException();
        }
        if (result.End != StepEnd.Answered)
        {
            // Also if the time was up first: what a program hears is that it has cancelled.
            tokens.ThrowIfCancelled();
            throw new TimeoutException(TookTooLong(step));
        }
        if (result.Fault is not null)
        {
            ExceptionDispatchInfo.Throw(result.Fault);
        }
        return result.Number;
    }

    /// <summary>Has the thread do a step, and waits for it, for the end of the limit or for a cancellation. The first one counts.</summary>
    private async Task<DiskResult> AskAsync(DiskStep step)
    {
        StepWait wait = new(limit, tokens);
        // If memory is lacking just as this method begins to wait, a plain `using` may not let go of it, and the program's tokens would hold it as long as they live.
        await using ConfiguredAsyncDisposable letsGo = wait.ConfigureAwait(false);
        _last = wait;
        wait.Begin();
        bool isTaken = _thread.Ask(
            step,
            wait,
            step == DiskStep.Read ? _window.Room : default,
            step == DiskStep.Read ? _window.Place : 0
        );
        return isTaken ? await wait.Settled.ConfigureAwait(false) : new DiskResult(StepEnd.Refused);
    }

    private string TookTooLong(DiskStep step)
    {
        string what = step switch
        {
            DiskStep.Open => "Opening the file",
            DiskStep.Read => "A read of the file",
            _ => "Asking for the length of the file",
        };
        string message = $"{what} took longer than the limit of {limit.Longest:c}.";
        return name is not null && NameInError.Of(name).Text is { } shown ? $"{shown}: {message}" : message;
    }
}
