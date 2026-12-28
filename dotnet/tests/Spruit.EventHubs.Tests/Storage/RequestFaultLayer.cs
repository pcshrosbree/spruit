using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: the test or the end of the try does it.

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What the layer does with one try.</summary>
public enum RequestFault
{
    None,

    /// <summary>It waits until the test lets it through. If the try is given up before that, nothing is sent.</summary>
    Delay,

    /// <summary>It sends nothing, and says that there is no connection.</summary>
    Refuse,

    /// <summary>It sends the request, and says that the answer broke off. If the try has brought nothing by itself, that stays.</summary>
    CutOff,

    /// <summary>It sends the request and keeps the outcome to itself until the try is given up. The silence still hears of the bytes.</summary>
    LoseReply,
}

/// <summary>
/// Stands around one kind of request and makes faults. It uses nothing but the interface, which shows that the interface lets faults in
/// without a change. It never makes up an answer: it lets a real one through or keeps it back.
/// </summary>
/// <param name="inner">What really sends.</param>
/// <param name="tries">What happens to the first try, the second and so on. All later ones go through.</param>
internal sealed class RequestFaultLayer<T>(IRequestWork<StorageAnswer<T>> inner, params RequestFault[] tries)
    : IRequestWork<StorageAnswer<T>>
{
    private readonly TaskCompletionSource _isThrough = NewSource();
    private readonly TaskCompletionSource _holds = NewSource();
    private int _sent;

    /// <summary>
    /// Is over when a try is held back or its answer is lost, so that nothing more happens by itself. It says so for the first such try alone.
    /// </summary>
    public Task Holds => _holds.Task;

    /// <inheritdoc/>
    public bool HasToken => inner.HasToken;

    /// <summary>Ends each <see cref="RequestFault.Delay"/>, now and later. The other faults stay.</summary>
    public void LetThrough() => _isThrough.SetResult();

    /// <inheritdoc/>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

    /// <inheritdoc/>
    public Task<TryAnswer<StorageAnswer<T>>> SendAsync(ISilence silence, CancellationToken stop)
    {
        RequestFault fault = _sent < tries.Length ? tries[_sent++] : RequestFault.None;
        return fault is RequestFault.None ? inner.SendAsync(silence, stop) : SendAsync(fault, silence, stop);
    }

    private async Task<TryAnswer<StorageAnswer<T>>> SendAsync(
        RequestFault fault,
        ISilence silence,
        CancellationToken stop
    )
    {
        if (fault is RequestFault.Refuse || (fault is RequestFault.Delay && !await IsLetThroughAsync(_isThrough, stop)))
        {
            return Failed(RetryFailure.NoConnection, null);
        }
        TryAnswer<StorageAnswer<T>> answer = await inner.SendAsync(silence, stop);
        if (fault is RequestFault.LoseReply)
        {
            // Nothing but the end of the try ends this wait.
            await IsLetThroughAsync(NewSource(), stop);
        }
        return fault is RequestFault.Delay || answer.Outcome.Failure is not null || !answer.Answer.HasValue(out _)
            ? answer
            : Failed(RetryFailure.BrokenOff, answer.Answer.Head);
    }

    private static TryAnswer<StorageAnswer<T>> Failed(RetryFailure failure, AnswerHead? head) =>
        new(new TryOutcome(failure, head?.Status), new StorageAnswer<T>(fault: null, head));

    /// <returns>False if the try was given up first.</returns>
    private async Task<bool> IsLetThroughAsync(TaskCompletionSource through, CancellationToken stop)
    {
        TaskCompletionSource stopped = NewSource();
        await using (stop.UnsafeRegister(_ => stopped.TrySetResult(), null))
        {
            if (!through.Task.IsCompleted && !stopped.Task.IsCompleted)
            {
                _holds.TrySetResult();
            }
            await Task.WhenAny(through.Task, stopped.Task);
            // Both can have come.
            return !stop.IsCancellationRequested;
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

#pragma warning restore VSTHRD003
