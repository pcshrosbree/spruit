using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>What a request for a part of a file has brought.</summary>
/// <param name="Request">How it ended, and what came with it. If it is an answer, that can still say why there is no part.</param>
/// <param name="BytesFromTheStart">So many bytes of the part are there and right, however it ended. What stands behind them means nothing.</param>
/// <param name="Token">What came of the last look for a token. If the request has ended without one, this says why.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct PartResult(
    RequestResult<StorageAnswer<int>> Request,
    int BytesFromTheStart,
    TokenResult Token
);

/// <summary>Fetches one part of a file, with all its tries. A further try asks only for what is missing.</summary>
internal static class PartRequest
{
    /// <summary>The only way to fetch a part.</summary>
    /// <param name="container">The container of the file.</param>
    /// <param name="part">What is asked for.</param>
    /// <param name="into">
    /// Where it goes, with just its length. It is lent until the task is over: until then, nobody else may write to it or read from it. After that, nothing here writes to
    /// it any more, also if a try is still under way.
    /// </param>
    /// <param name="strategy">The program's, or Spruit's own.</param>
    /// <param name="hub">What the hub remembers of storage.</param>
    /// <param name="limit">For all tries, the waits and the token. Null for none.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="cancellationToken">The program's.</param>
    /// <param name="around">Puts a layer for faults around what sends. Null for none.</param>
    /// <exception cref="ArgumentException">The part does not lie in the file, or the memory has another length.</exception>
    public static async Task<PartResult> RunAsync(
        StorageContainer container,
        FilePart part,
        Memory<byte> into,
        IRetryStrategy strategy,
        StorageMemory hub,
        TimeSpan? limit,
        TimeProvider clock,
        CancellationToken cancellationToken,
        Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? around = null
    )
    {
        if (part.Count < 1 || part.FileLength < part.Count || part.From < 0 || part.From > part.FileLength - part.Count)
        {
            throw new ArgumentException("The part does not lie in the file.", nameof(part));
        }
        if (into.Length != part.Count)
        {
            throw new ArgumentException("The memory has another length than the part.", nameof(into));
        }
        PartProgress progress = new(into);
        StorageWork<int> sends = container.PartWork(part, progress);
        RequestRun<StorageAnswer<int>> run = new(
            RequestKind.ReadFile,
            new Work(around?.Invoke(sends) ?? sends, progress, clock),
            strategy,
            hub,
            limit,
            clock,
            cancellationToken
        );
        // The request has closed each try that it has decided about. If it has failed before that, one can still be open.
        await using (progress.ConfigureAwait(false))
        {
            await run.RunAsync().ConfigureAwait(false);
        }
        RequestResult<StorageAnswer<int>> result = run.Take();
        if (!result.HasAnswer(out _))
        {
            // The strategy can throw when it hears of the answer.
            progress.DropTheAnswer();
        }
        return new PartResult(result, progress.BytesFromTheStart, sends.Token);
    }

    /// <summary>
    /// Stands around the request, and around a layer for faults if there is one. So it hears first how a try has ended, and last how many bytes are
    /// there. It is private: with another run than the one above, nobody would close its last try.
    /// </summary>
    private sealed class Work(IRequestWork<StorageAnswer<int>> inner, PartProgress progress, TimeProvider clock)
        : IRequestWork<StorageAnswer<int>>
    {
        /// <summary>Why no piece of memory came. Then the request is over. Null if one did.</summary>
        private RequestEnd? _hasNoPiece;

        /// <inheritdoc/>
        public bool HasToken => inner.HasToken;

        /// <summary>The wait for a piece ends by itself at the limit and at a cancellation too.</summary>
        public bool KeepsTime => true;

        /// <inheritdoc/>
        public RequestEnd? NotPrepared => _hasNoPiece ?? inner.NotPrepared;

        /// <inheritdoc/>
        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) =>
            PrepareAsync(left, isAfterWait: false, stop);

        /// <inheritdoc/>
        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            PrepareAsync(left, isAfterWait: true, stop);

        /// <inheritdoc/>
        public async Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            PartProgress.Try one = progress.Begin();
            TryAnswer<StorageAnswer<int>> answer = await inner
                .SendAsync(new Report(one, report), stop)
                .ConfigureAwait(false);
            // A good outcome although not all was told of: then something on the way has kept a part of the answer back, and the rest is asked for again.
            return !answer.Answer.HasValue(out _) || one.TryFinish()
                ? answer
                : new(
                    new TryOutcome(RetryFailure.BrokenOff, answer.Answer.Head?.Status),
                    new StorageAnswer<int>(fault: null, answer.Answer.Head)
                );
        }

        /// <inheritdoc/>
        public void TryIsOver(bool counts)
        {
            progress.Close(counts);
            inner.TryIsOver(counts);
        }

        /// <summary>
        /// The piece of memory comes first: a token could run out while the request waits for one. Both can be in use if two tries were given up
        /// and still read.
        /// </summary>
        private async Task<bool> PrepareAsync(TimeSpan? left, bool isAfterWait, CancellationToken stop)
        {
            long began = clock.GetTimestamp();
            while (!progress.TryTakePiece(out Task? free))
            {
                RequestWait wait = new(clock, began, left, countsSilence: false, stop);
                await using ConfiguredAsyncDisposable letsGo = wait.ConfigureAwait(false);
                wait.ComesWith(free);
                WaitEnd end = await wait.SettledAsync().ConfigureAwait(false);
                if (end is not WaitEnd.Came)
                {
                    RequestEndReason why =
                        end is WaitEnd.Cancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp;
                    _hasNoPiece = new RequestEnd(why, clock.GetElapsedTime(began), Tries: 0, LastFailure: null);
                    return false;
                }
            }
            TimeSpan? rest = left is { } all ? TimeSpan.FromTicks(all.Ticks - clock.GetElapsedTime(began).Ticks) : null;
            return await (
                isAfterWait ? inner.PrepareAfterWaitAsync(rest, stop) : inner.PrepareAsync(rest, stop)
            ).ConfigureAwait(false);
        }

        /// <summary>What one try tells. How many bytes are there is for the part, and the rest for the request.</summary>
        private sealed class Report(PartProgress.Try one, ITryReport request) : ITryReport
        {
            /// <inheritdoc/>
            public void BeginAnew() => request.BeginAnew();

            /// <inheritdoc/>
            public void StandStill() => request.StandStill();

            /// <inheritdoc/>
            public void Holds(int bytes) => one.Holds(bytes);
        }
    }
}
