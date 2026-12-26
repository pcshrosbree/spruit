namespace Spruit.EventHubs.Reading;

/// <summary>How long one step of the disk may take, and by which clock.</summary>
/// <param name="Longest">The limit, or <see cref="Timeout.InfiniteTimeSpan"/> for none.</param>
/// <param name="Clock">The clock.</param>
internal readonly record struct StepLimit(TimeSpan Longest, TimeProvider Clock);

/// <summary>
/// The two tokens that can end a loop. Each is looked at itself: a token that .NET links from both hears of a cancellation only when
/// its turn among the callbacks has come, and that can be long after the program has cancelled.
/// </summary>
/// <param name="OfCall">The one that the program gave to the call.</param>
/// <param name="OfLoop">The one that came with the loop.</param>
internal readonly record struct LoopTokens(CancellationToken OfCall, CancellationToken OfLoop)
{
    /// <summary>The program has cancelled.</summary>
    public bool AreCancelled => OfCall.IsCancellationRequested || OfLoop.IsCancellationRequested;

    /// <summary>Ends the loop if the program has cancelled.</summary>
    /// <exception cref="OperationCanceledException">It has.</exception>
    public void ThrowIfCancelled()
    {
        OfCall.ThrowIfCancellationRequested();
        OfLoop.ThrowIfCancellationRequested();
    }
}

/// <summary>What ended the wait for a step.</summary>
internal enum StepEnd
{
    /// <summary>The disk has answered.</summary>
    Answered,

    /// <summary>The limit was over first.</summary>
    TimeIsUp,

    /// <summary>The program has cancelled first.</summary>
    Cancelled,
}

/// <summary>What came of a step.</summary>
/// <param name="End">What ended the wait. The rest is only there if the disk has answered.</param>
/// <param name="Number">The length, or how many bytes a read brought.</param>
/// <param name="Fault">What it threw.</param>
internal readonly record struct DiskResult(StepEnd End, long Number = 0, Exception? Fault = null);

/// <summary>
/// The wait for one step. The disk's answer, the end of the limit and a cancellation all try to settle it, and the first one does. So
/// an answer that has come counts, also if the loop has not gone on yet when the time is up.
/// </summary>
internal sealed class StepWait : IDisposable
{
    /// <summary>The loop goes on elsewhere, and not on the thread that settles the wait.</summary>
    private readonly TaskCompletionSource<DiskResult> _settled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly ITimer _timer;
    private readonly CancellationTokenRegistration _ofCall;
    private readonly CancellationTokenRegistration _ofLoop;

    /// <summary>The limit begins now, so the disk is asked after this.</summary>
    public StepWait(StepLimit limit, LoopTokens tokens)
    {
        // .NET's timers count whole milliseconds and drop the rest, so a shorter limit would be over at once.
        const long Whole = TimeSpan.TicksPerMillisecond;
        TimeSpan longest =
            limit.Longest == Timeout.InfiniteTimeSpan
                ? limit.Longest
                : TimeSpan.FromTicks((limit.Longest.Ticks + Whole - 1) / Whole * Whole);
        _timer = limit.Clock.CreateTimer(_ => End(StepEnd.TimeIsUp), null, longest, Timeout.InfiniteTimeSpan);
        // At once, if the program has cancelled already.
        _ofCall = tokens.OfCall.UnsafeRegister(_ => End(StepEnd.Cancelled), null);
        _ofLoop = tokens.OfLoop.UnsafeRegister(_ => End(StepEnd.Cancelled), null);
    }

    /// <summary>What ended it. It never fails.</summary>
#pragma warning disable VSTHRD003 // No thread that waits for this has to do the work: the disk's own thread, a timer or the program does it.
    public Task<DiskResult> Settled => _settled.Task;
#pragma warning restore VSTHRD003

    /// <summary>The disk has answered. This changes nothing if the wait has ended.</summary>
    public void Answer(DiskResult result) => _settled.TrySetResult(result);

    /// <summary>The disk can still answer after this.</summary>
    public void Dispose()
    {
        _ofCall.Dispose();
        _ofLoop.Dispose();
        _timer.Dispose();
    }

    private void End(StepEnd end) => _settled.TrySetResult(new DiskResult(end));
}
