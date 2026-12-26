using Microsoft.Win32.SafeHandles;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>One file on a disk of which one step hangs until the test lets it go.</summary>
/// <param name="told">What the disk has and does otherwise.</param>
/// <param name="at">The kind of step that hangs. Null if none does.</param>
/// <param name="number">Which of them does. The first one has the number 1.</param>
internal sealed class Held(Told told, DiskStep? at = null, int number = 1) : IDisposable
{
    private readonly TaskCompletionSource _letGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _letClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(DiskStep Step, int Thread, bool IsOwn)> _steps = [];

    /// <summary>Two loops can read the file at once.</summary>
    private readonly Lock _gate = new();
    private int _open;
    private int _closed;

    public Told Told { get; } = told;

    /// <summary>The loop has come to the step that hangs.</summary>
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Closing the file hangs too, until <see cref="LetClose"/>.</summary>
    public bool ClosingHangs { get; init; }

    /// <summary>The thread has come to the closing that hangs too.</summary>
    public TaskCompletionSource ClosingReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How many files are open.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>How many were closed.</summary>
    public int Closed => Volatile.Read(ref _closed);

    /// <summary>Every step that has begun, the number of its thread, and whether that is one of the reader's own. To be read once the loop has ended and nothing hangs.</summary>
    public IReadOnlyList<(DiskStep Step, int Thread, bool IsOwn)> Steps => _steps;

    /// <summary>What a step sees as it begins.</summary>
    public Action? BeforeStep { get; init; }

    /// <summary>Closing the file closes it, and then throws.</summary>
    public bool ClosingFails { get; init; }

    public void LetGo() => _letGo.TrySetResult();

    public void LetClose() => _letClose.TrySetResult();

    /// <summary>So that a test that fails leaves no thread behind.</summary>
    public void Dispose()
    {
        LetGo();
        LetClose();
    }

    public void Begin(DiskStep step)
    {
        BeforeStep?.Invoke();
        Thread thread = Thread.CurrentThread;
        bool hangs;
        lock (_gate)
        {
            _steps.Add((step, thread.ManagedThreadId, thread is { IsThreadPoolThread: false, IsBackground: true }));
            hangs = step == at && _steps.Count(one => one.Step == step) == number;
        }
        if (hangs)
        {
            Reached.SetResult();
#pragma warning disable VSTHRD002 // It stands for a call to the system that hangs, and has a thread of its own.
            _letGo.Task.Wait();
#pragma warning restore VSTHRD002
        }
        if (ClosingHangs && step == DiskStep.Close)
        {
            ClosingReached.SetResult();
#pragma warning disable VSTHRD002 // As above.
            _letClose.Task.Wait();
#pragma warning restore VSTHRD002
        }
    }

    public void CountOpened() => Interlocked.Increment(ref _open);

    public void CountClosed()
    {
        Interlocked.Decrement(ref _open);
        Interlocked.Increment(ref _closed);
    }
}

/// <summary>The form that the reader takes it in.</summary>
internal readonly struct HeldDisk(Held held) : IDisk
{
    private readonly ToldDisk _disk = new(held.Told);

    public SafeFileHandle Open()
    {
        held.Begin(DiskStep.Open);
        SafeFileHandle file = _disk.Open();
        held.CountOpened();
        return file;
    }

    public long GetLength(SafeFileHandle file)
    {
        held.Begin(DiskStep.GetLength);
        return _disk.GetLength(file);
    }

    public int Read(SafeFileHandle file, Span<byte> into, long place)
    {
        held.Begin(DiskStep.Read);
        return _disk.Read(file, into, place);
    }

    public void Close(SafeFileHandle file)
    {
        held.Begin(DiskStep.Close);
        _disk.Close(file);
        held.CountClosed();
        if (held.ClosingFails)
        {
            throw new IOException("The closing fails.");
        }
    }
}
