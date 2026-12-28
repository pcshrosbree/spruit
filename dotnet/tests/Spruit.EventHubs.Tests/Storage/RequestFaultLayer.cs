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

    /// <summary>
    /// It sends the request, and says that the answer broke off. If the try has brought nothing by itself, that stays. Of a part, the request hears of
    /// <see cref="RequestFaultLayer{T}.CutsAfter"/> bytes at most.
    /// </summary>
    CutOff,

    /// <summary>
    /// It sends the request and keeps a good answer to itself until the try is given up. The silence still hears of the bytes, but nobody hears how many of a part are there. If the try has
    /// failed by itself, that comes out at once.
    /// </summary>
    LoseReply,
}

/// <summary>
/// Stands around a request and makes faults. The product needs no change for it. It never makes up an answer: it lets a real one through or keeps it back.
/// </summary>
/// <param name="inner">What really sends.</param>
/// <param name="kind">What the request is for.</param>
/// <param name="resource">The address that it asks about.</param>
/// <param name="decides">Gets these two and the number of the try, from one on, and says what happens to it. It gets no contents.</param>
internal sealed class RequestFaultLayer<T>(
    IRequestWork<StorageAnswer<T>> inner,
    RequestKind kind,
    Uri resource,
    Func<RequestKind, Uri, int, RequestFault> decides
) : IRequestWork<StorageAnswer<T>>
{
    public RequestFaultLayer(StorageWork<T> inner, Func<RequestKind, Uri, int, RequestFault> decides)
        : this(inner, inner.Kind, inner.Resource, decides) { }

    /// <param name="inner">What really sends.</param>
    /// <param name="tries">What happens to the first try, the second and so on. All later ones go through.</param>
    public RequestFaultLayer(StorageWork<T> inner, params RequestFault[] tries)
        : this(inner, (_, _, number) => number <= tries.Length ? tries[number - 1] : RequestFault.None) { }

    private readonly TaskCompletionSource _isThrough = NewSource();
    private readonly TaskCompletionSource _holds = NewSource();
    private int _sent;

    /// <summary>
    /// Is over when a try is held back or its answer is lost, so that nothing more happens by itself. It says so for the first such try alone.
    /// </summary>
    public Task Holds => _holds.Task;

    /// <inheritdoc/>
    public bool HasToken => inner.HasToken;

    /// <summary>So many bytes of a part each <see cref="RequestFault.CutOff"/> lets through.</summary>
    public int CutsAfter { get; init; }

    /// <summary>Ends each <see cref="RequestFault.Delay"/>, now and later. The other faults stay.</summary>
    public void LetThrough() => _isThrough.SetResult();

    /// <inheritdoc/>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

    /// <inheritdoc/>
    public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
        inner.PrepareAfterWaitAsync(left, stop);

    /// <inheritdoc/>
    public bool KeepsTime => inner.KeepsTime;

    /// <inheritdoc/>
    public RequestEnd? NotPrepared => inner.NotPrepared;

    /// <inheritdoc/>
    public Task<TryAnswer<StorageAnswer<T>>> SendAsync(ITryReport report, CancellationToken stop)
    {
        RequestFault fault = decides(kind, resource, ++_sent);
        return fault is RequestFault.None ? inner.SendAsync(report, stop) : SendAsync(fault, report, stop);
    }

    private async Task<TryAnswer<StorageAnswer<T>>> SendAsync(
        RequestFault fault,
        ITryReport report,
        CancellationToken stop
    )
    {
        if (fault is RequestFault.Refuse || (fault is RequestFault.Delay && !await IsLetThroughAsync(_isThrough, stop)))
        {
            return new(new TryOutcome(RetryFailure.NoConnection));
        }
        Less hears = new(
            report,
            fault is RequestFault.Delay ? int.MaxValue
                : fault is RequestFault.CutOff ? CutsAfter
                : 0
        );
        TryAnswer<StorageAnswer<T>> answer = await inner.SendAsync(hears, stop);
        if (fault is RequestFault.Delay || !answer.Answer.HasValue(out _))
        {
            report.Holds(hears.Real);
            // What has really gone wrong goes before the planned fault, and comes at once, with the bytes that came before it.
            return answer;
        }
        if (fault is RequestFault.LoseReply)
        {
            // Nothing but the end of the try ends this wait.
            await IsLetThroughAsync(NewSource(), stop);
        }
        return Failed();
    }

    /// <inheritdoc/>
    public void TryIsOver(bool counts) => inner.TryIsOver(counts);

    /// <summary>Tells of no more bytes than these, and keeps how many there really were.</summary>
    private sealed class Less(ITryReport request, int most) : ITryReport
    {
        public void BeginAnew() => request.BeginAnew();

        public void StandStill() => request.StandStill();

        public int Real { get; private set; }

        public void Holds(int bytes)
        {
            Real = bytes;
            request.Holds(Math.Min(bytes, most));
        }
    }

    /// <summary>The answer was thrown away. So nothing of it is shown, not even its status.</summary>
    private static TryAnswer<StorageAnswer<T>> Failed() => new(new TryOutcome(RetryFailure.BrokenOff));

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
