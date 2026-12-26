using Microsoft.Win32.SafeHandles;

namespace Spruit.EventHubs.Reading;

/// <summary>What a loop asks of the disk, one at a time.</summary>
internal enum DiskStep
{
    /// <summary>Looks at the path and opens the file.</summary>
    Open,

    /// <summary>Asks how long the opened file is.</summary>
    GetLength,

    /// <summary>Reads once.</summary>
    Read,

    /// <summary>Closes the file. It is the last step.</summary>
    Close,
}

/// <summary>
/// The thread on which one loop makes all its calls for its file, so that a call that hangs holds no thread that the program needs
/// for something else.
/// </summary>
/// <remarks>
/// The loop asks for one step, waits for it and then asks for the next. It ends with <see cref="DiskStep.Close"/> or with
/// <see cref="Leave"/>. After that, the thread closes the file as soon as the step that it is in has come back, and ends. A file
/// is never closed while a read of it runs.
/// </remarks>
internal sealed class DiskThread<TDisk>(TDisk disk, PendingReads pending)
    where TDisk : struct, IDisk
{
    /// <summary>
    /// Guards all fields. It is an object and no <see cref="Lock"/>, since the thread waits on it for the loop.
    /// </summary>
    private readonly object _gate = new();

    private DiskStep _step;
    private Memory<byte> _into;
    private long _place;

    /// <summary>For the step that the thread has not begun yet. Null if there is none.</summary>
    private StepWait? _asked;

    /// <summary>The loop has ended without waiting for the file to be closed.</summary>
    private bool _isLeft;

    /// <summary>The thread is through with everything.</summary>
    private bool _isThrough;

    /// <summary>A step was asked for. Only the loop looks at this.</summary>
    public bool IsStarted { get; private set; }

    /// <summary>
    /// Asks for a step. The one before has to have come back. The answer holds what the step threw, too, so that no task fails
    /// unobserved if the loop has left.
    /// </summary>
    /// <param name="step">What to do.</param>
    /// <param name="wait">Gets the answer.</param>
    /// <param name="into">Where a read puts its bytes. Nobody may touch it before the answer has come.</param>
    /// <param name="place">Where in the file a read begins.</param>
    // The thread is started once. That there is no memory for it is one of the cases in which there is no memory to begin.
    // ExceptionAdjustment: P:System.Threading.Thread.IsBackground set -T:System.Threading.ThreadStateException
    // ExceptionAdjustment: M:System.Threading.Thread.Start -T:System.Threading.ThreadStateException
    // ExceptionAdjustment: M:System.Threading.Thread.Start -T:System.OutOfMemoryException
    public void Ask(DiskStep step, StepWait wait, Memory<byte> into = default, long place = 0)
    {
        if (!IsStarted)
        {
            // What flows with the caller goes along. On Windows, that can be another user on whose behalf the program opens the file.
            // The price: a step that hangs keeps it alive.
            new Thread(Work) { IsBackground = true, Name = "Spruit file read" }.Start();
            IsStarted = true;
        }
        lock (_gate)
        {
            (_step, _into, _place, _asked) = (step, into, place, wait);
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>
    /// The loop ends and waits for nothing more. It counts among the <see cref="PendingReads"/> until the file is closed. To be called
    /// once at most.
    /// </summary>
    public void Leave()
    {
        lock (_gate)
        {
            if (IsStarted && !_isThrough)
            {
                _isLeft = true;
                pending.Add();
                Monitor.Pulse(_gate);
            }
        }
    }

    private void Work()
    {
        SafeFileHandle? file = null;
        StepWait? asked = Next();
        while (asked is not null && _step != DiskStep.Close)
        {
            asked.Answer(Do(ref file));
            asked = Next();
        }
        if (file is not null)
        {
            Close(file);
        }
        lock (_gate)
        {
            _isThrough = true;
            if (_isLeft)
            {
                pending.Remove();
            }
        }
        // Null if nobody waits.
        asked?.Answer(new DiskResult(StepEnd.Answered));
    }

    /// <summary>Waits for the loop. Null if it has left, or if its wait has ended before the step has begun: then none follows.</summary>
    private StepWait? Next()
    {
        lock (_gate)
        {
            while (_asked is null && !_isLeft)
            {
                Monitor.Wait(_gate);
            }
            StepWait? asked = _isLeft || _asked is { Settled.IsCompleted: true } ? null : _asked;
            _asked = null;
            return asked;
        }
    }

    /// <summary>If closing fails, the system has answered all the same: nothing hangs, and nobody hears of it.</summary>
    private void Close(SafeFileHandle file)
    {
        try
        {
            disk.Close(file);
        }
#pragma warning disable CA1031 // The top of a thread that Spruit owns: an exception here would end the program.
        catch (Exception)
#pragma warning restore CA1031
        {
            // As the summary says.
        }
    }

    private DiskResult Do(ref SafeFileHandle? file)
    {
        try
        {
            if (_step == DiskStep.Open)
            {
                file = disk.Open();
                return new DiskResult(StepEnd.Answered);
            }
            SafeFileHandle opened = file ?? throw new InvalidOperationException("The file is not open.");
            long number = _step == DiskStep.GetLength ? disk.GetLength(opened) : disk.Read(opened, _into.Span, _place);
            return new DiskResult(StepEnd.Answered, number);
        }
#pragma warning disable CA1031 // The top of a thread that Spruit owns: the loop throws it again.
        catch (Exception fault)
#pragma warning restore CA1031
        {
            return new DiskResult(StepEnd.Answered, Fault: fault);
        }
    }
}
