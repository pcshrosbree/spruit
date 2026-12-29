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
/// <para>
/// A method of the loop can end without its step, if memory is lacking just as it begins to wait. The step goes on then, and so can the method that asked for it, beside
/// the end of the loop. So the closing can be asked for while a step is under way: it comes right after that. And once it is asked for, no other step begins.
/// </para>
/// </remarks>
internal sealed class DiskThread<TDisk>(TDisk disk, PendingReads pending)
    where TDisk : struct, IDisk
{
    /// <summary>
    /// Guards all fields. It is an object and no <see cref="Lock"/>, since the thread waits on it for the loop.
    /// </summary>
    private readonly object _gate = new();

    /// <summary>The step that the thread has not begun yet. Null if there is none. The thread takes all of it at once, so what is asked for later cannot change it.</summary>
    private Question? _asked;

    /// <summary>No further step is taken: the closing was asked for, the loop has left, or the thread ends by itself.</summary>
    private bool _isEnding;

    /// <summary>The loop has ended without waiting for the file to be closed.</summary>
    private bool _isLeft;

    /// <summary>The thread is through with everything.</summary>
    private bool _isThrough;

    /// <summary>A step was asked for. Only the loop looks at this.</summary>
    public bool IsStarted { get; private set; }

    /// <summary>
    /// Asks for a step. The one before has to have come back, but for the closing. The answer holds what the step threw, too, so the wait itself never fails. It is
    /// <see cref="StepEnd.Refused"/> if the thread took the step and will never do it.
    /// </summary>
    /// <param name="step">What to do.</param>
    /// <param name="wait">Gets the answer.</param>
    /// <param name="into">Where a read puts its bytes. Nobody may touch it before the answer has come.</param>
    /// <param name="place">Where in the file a read begins.</param>
    /// <returns>False if no step is taken any more. Then the wait gets no answer.</returns>
    // The thread is started once. That there is no memory for it is one of the cases in which there is no memory to begin.
    // ExceptionAdjustment: P:System.Threading.Thread.IsBackground set -T:System.Threading.ThreadStateException
    // ExceptionAdjustment: M:System.Threading.Thread.Start -T:System.Threading.ThreadStateException
    // ExceptionAdjustment: M:System.Threading.Thread.Start -T:System.OutOfMemoryException
    public bool Ask(DiskStep step, StepWait wait, Memory<byte> into = default, long place = 0)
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
            if (_isEnding)
            {
                return false;
            }
            PassOver();
            _asked = new Question(step, wait, into, place);
            _isEnding = step == DiskStep.Close;
            Monitor.Pulse(_gate);
            return true;
        }
    }

    /// <summary>
    /// The loop ends and waits for nothing more. It counts among the <see cref="PendingReads"/> until the file is closed, and once, also if this is called again.
    /// </summary>
    public void Leave()
    {
        lock (_gate)
        {
            if (IsStarted && !_isThrough && !_isLeft)
            {
                _isLeft = _isEnding = true;
                pending.Add();
                Monitor.Pulse(_gate);
                PassOver();
            }
        }
    }

    /// <summary>
    /// The step that the thread has not begun yet is not done any more. Whoever waits for it hears that at once, since the step before can take any time. Only under the
    /// lock: so the thread cannot begin it in between. Nobody goes on in here, since the wait has that done elsewhere.
    /// </summary>
    private void PassOver() => _asked?.Wait.Answer(new DiskResult(StepEnd.Refused));

    private void Work()
    {
        SafeFileHandle? file = null;
        Question? asked = Next();
        while (asked is { Step: not DiskStep.Close } question)
        {
            question.Wait.Answer(Do(question, ref file));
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
        asked?.Wait.Answer(new DiskResult(StepEnd.Answered));
    }

    /// <summary>Waits for the loop. Null if it has left, or if its wait has ended before the step has begun: then none follows.</summary>
    private Question? Next()
    {
        lock (_gate)
        {
            while (_asked is null && !_isLeft)
            {
                Monitor.Wait(_gate);
            }
            Question? asked = _asked;
            _asked = null;
            if (asked is { Wait.Settled.IsCompleted: false })
            {
                return asked;
            }
            _isEnding = true;
            return null;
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

    private DiskResult Do(in Question asked, ref SafeFileHandle? file)
    {
        try
        {
            if (asked.Step == DiskStep.Open)
            {
                file = disk.Open();
                return new DiskResult(StepEnd.Answered);
            }
            SafeFileHandle opened = file ?? throw new InvalidOperationException("The file is not open.");
            long number =
                asked.Step == DiskStep.GetLength
                    ? disk.GetLength(opened)
                    : disk.Read(opened, asked.Into.Span, asked.Place);
            return new DiskResult(StepEnd.Answered, number);
        }
#pragma warning disable CA1031 // The top of a thread that Spruit owns: the loop throws it again.
        catch (Exception fault)
#pragma warning restore CA1031
        {
            return new DiskResult(StepEnd.Answered, Fault: fault);
        }
    }

    /// <summary>A step with all that belongs to it.</summary>
    /// <param name="Step">What to do.</param>
    /// <param name="Wait">Gets the answer.</param>
    /// <param name="Into">Where a read puts its bytes.</param>
    /// <param name="Place">Where in the file a read begins.</param>
    private readonly record struct Question(DiskStep Step, StepWait Wait, Memory<byte> Into, long Place);
}
