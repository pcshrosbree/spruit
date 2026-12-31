using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Stands around what sends a request, and tells when it makes progress: it has brought what was asked for, or new bytes of that are in their place. A refusal is none, and neither are the credential's
/// steps and the waits.
/// </summary>
/// <param name="inner">What sends.</param>
/// <param name="progressed">Is called on the thread on which it comes. It takes no time, and never throws.</param>
internal sealed class WatchedWork<T>(IRequestWork<StorageAnswer<T>> inner, Action progressed)
    : IRequestWork<StorageAnswer<T>>
{
    /// <inheritdoc/>
    public bool HasToken => inner.HasToken;

    /// <inheritdoc/>
    public RequestEnd? NotPrepared => inner.NotPrepared;

    /// <inheritdoc/>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

    /// <inheritdoc/>
    public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
        inner.PrepareAfterWaitAsync(left, stop);

    /// <inheritdoc/>
    public async Task<TryAnswer<StorageAnswer<T>>> SendAsync(ITryReport report, CancellationToken stop)
    {
        TryAnswer<StorageAnswer<T>> answer = await inner
            .SendAsync(new Report(report, progressed), stop)
            .ConfigureAwait(false);
        if (answer.Answer.HasValue(out _))
        {
            progressed();
        }
        return answer;
    }

    /// <inheritdoc/>
    public void TryIsOver(bool counts) => inner.TryIsOver(counts);

    private sealed class Report(ITryReport next, Action progressed) : ITryReport
    {
        /// <summary>So many bytes this try has told of. A later one begins behind what is kept, so its own count begins anew.</summary>
        private int _most;

        /// <inheritdoc/>
        public void BeginAnew() => next.BeginAnew();

        /// <inheritdoc/>
        public void StandStill() => next.StandStill();

        /// <inheritdoc/>
        public void Holds(int bytes)
        {
            next.Holds(bytes);
            // The last byte of a part isn't told of before the answer has ended. Without a new one, a server could hold up the look for ever.
            if (bytes > _most)
            {
                _most = bytes;
                progressed();
            }
        }
    }
}
