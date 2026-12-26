using System.Globalization;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>Where generated events go: a producer for one partition, in the tool; a fake in tests.</summary>
internal interface ILoadSink
{
    public Task<ILoadBatch> CreateBatchAsync(CancellationToken cancellationToken);
}

/// <summary>A load's destination, which can also report the partition's last sequence number.</summary>
internal interface ILoadTarget : ILoadSink
{
    public Task<long> LastSequenceAsync(CancellationToken cancellationToken);
}

/// <summary>One batch being filled and sent.</summary>
internal interface ILoadBatch : IDisposable
{
    public int Count { get; }

    public bool TryAdd(GeneratedEvent generated);

    /// <summary>Sends the batch; <paramref name="cancellationToken"/> is cancelled at the expiry.</summary>
    public Task SendAsync(CancellationToken cancellationToken);
}

/// <summary>Where the manifest goes: reserved before anything is sent, written once at the end.</summary>
internal interface IManifestWriter : IDisposable
{
    public void Write(string text);
}

/// <summary>Why a load stopped.</summary>
internal enum LoadStop
{
    /// <summary>Every event was accepted.</summary>
    None,

    /// <summary>SPRUIT_EXPIRES had passed before a batch was made, by UTC or by the timer of the batch before.</summary>
    ExpiredBeforeBatch,

    /// <summary>SPRUIT_EXPIRES passed (by UTC) while a batch was made; it was not sent.</summary>
    ExpiredWhileMaking,

    /// <summary>The expiry timer fired while a batch was made, whatever UTC said; it was not sent.</summary>
    TimerFiredWhileMaking,

    /// <summary>Making or filling a batch failed; nothing of it was sent.</summary>
    MakeFailed,

    /// <summary>A send was cancelled at the expiry; its batch is in doubt.</summary>
    SendCancelledAtExpiry,

    /// <summary>A send failed otherwise; its batch is in doubt.</summary>
    SendFailed,
}

/// <summary>
/// How far a load got. The in-doubt indexes are a batch whose send began and did not finish.
/// <see cref="Error"/> is the failure that stopped it, if one did.
/// </summary>
internal sealed record LoadOutcome(
    long Accepted,
    long? InDoubtFirst,
    long? InDoubtLast,
    LoadStop Stop,
    Exception? Error = null
);

/// <summary>
/// The load generator's sending loop: batches of generated events, in index order, stopping at
/// the first failure or at SPRUIT_EXPIRES. It never throws once started: every failure, at any
/// stage of any batch, is returned with what was accepted before it. The expiry is checked by
/// UTC before each batch is made, and by both UTC and its timer just before each send; a send
/// still waiting at the expiry is cancelled. A send the service has begun may still be delivered.
/// </summary>
internal static class LoadSender
{
    // A timer takes at most 49.7 days. No batch takes that long, and each gets a new timer.
    private static readonly TimeSpan s_longestTimer = TimeSpan.FromDays(49);

    /// <summary>Checks START..START+COUNT-1 before anything connects; returns the exclusive end.</summary>
    public static long End(long start, long count, int batchEvents)
    {
        if (count < 1 || start < 0 || batchEvents < 1)
        {
            throw new UsageException("--count and --batch-events must be at least 1, --start-index at least 0");
        }
        if (start > long.MaxValue - count)
        {
            throw new UsageException("--start-index plus --count is beyond the largest index");
        }
        return start + count;
    }

    public static async Task<LoadOutcome> SendAsync(
        ILoadSink sink,
        long seed,
        long start,
        long count,
        int batchEvents,
        DateTimeOffset? expires,
        TimeProvider clock,
        int bodyBytes = EventGenerator.DefaultBodyBytes
    )
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(clock);
        long end = End(start, count, batchEvents);
        long next = start;
        long accepted = 0;
        while (next < end)
        {
            if (Expiry.HasPassed(expires, clock.GetUtcNow()))
            {
                return new LoadOutcome(accepted, null, null, LoadStop.ExpiredBeforeBatch);
            }
            using var cancel = new CancellationTokenSource(Left(expires, clock), clock);
            ILoadBatch? batch = null;
            long first = next;
            try
            {
                batch = await sink.CreateBatchAsync(cancel.Token).ConfigureAwait(false);
                next = Fill(batch, seed, next, end, batchEvents, bodyBytes);
            }
            catch (Exception e)
            {
                // Containment boundary: making a batch. Nothing of it was sent.
                batch?.Dispose();
                return new LoadOutcome(accepted, null, null, LoadStop.MakeFailed, e);
            }
            using (batch)
            {
                if (Expiry.HasPassed(expires, clock.GetUtcNow()))
                {
                    return new LoadOutcome(accepted, null, null, LoadStop.ExpiredWhileMaking);
                }
                if (cancel.IsCancellationRequested)
                {
                    return new LoadOutcome(accepted, null, null, LoadStop.TimerFiredWhileMaking);
                }
                try
                {
                    await batch.SendAsync(cancel.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // Containment boundary: a send. Its batch is in doubt.
                    LoadStop stop =
                        e is OperationCanceledException && cancel.IsCancellationRequested
                            ? LoadStop.SendCancelledAtExpiry
                            : LoadStop.SendFailed;
                    return new LoadOutcome(accepted, first, next - 1, stop, e);
                }
                accepted += batch.Count;
                // The timer can fire during a send that succeeds, and UTC be earlier again after a clock adjustment.
                if (next < end && cancel.IsCancellationRequested)
                {
                    return new LoadOutcome(accepted, null, null, LoadStop.ExpiredBeforeBatch);
                }
            }
        }
        return new LoadOutcome(accepted, null, null, LoadStop.None);
    }

    private static long Fill(ILoadBatch batch, long seed, long next, long end, int batchEvents, int bodyBytes)
    {
        while (next < end && batch.Count < batchEvents && batch.TryAdd(EventGenerator.Generate(seed, next, bodyBytes)))
        {
            next++;
        }
        return batch.Count == 0
            ? throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"event {next}, with a body of {bodyBytes} bytes, does not fit in an empty batch"
                )
            )
            : next;
    }

    private static TimeSpan Left(DateTimeOffset? expires, TimeProvider clock)
    {
        if (expires is not { } e)
        {
            return Timeout.InfiniteTimeSpan;
        }
        TimeSpan left = e - clock.GetUtcNow();
        return left <= TimeSpan.Zero ? TimeSpan.Zero
            : left < s_longestTimer ? left
            : s_longestTimer;
    }
}

/// <summary>What the load's sequence numbers say, before the load is read back.</summary>
internal static class LoadVerification
{
    /// <summary>Every event accepted, and the partition grew by at least that many: read it back to verify.</summary>
    public const string Sent = "sent";

    public const string Incomplete = "incomplete";

    public const string Mismatch = "mismatch";

    public const string Unverifiable = "unverifiable";

    /// <summary>
    /// <c>sent</c> when every requested event was accepted, none is in doubt, and the last sequence
    /// number rose by at least that many (holes are allowed): the load lies in BEFORE+1..AFTER.
    /// Another sender's events may lie there too, so only reading the range back, and checking each
    /// event's index and seed, verifies the load. <c>incomplete</c> when fewer were
    /// accepted; <c>mismatch</c> when the partition grew by fewer than were accepted;
    /// <c>unverifiable</c> when a lookup failed or a batch is in doubt.
    /// </summary>
    public static (string Status, long? First, long? Last) Check(
        long? before,
        long? after,
        long accepted,
        long requested,
        bool inDoubt
    )
    {
        if (before is not long b || after is not long a || inDoubt)
        {
            return (Unverifiable, null, null);
        }
        if (accepted < requested)
        {
            return (Incomplete, null, null);
        }
        return a - b >= accepted ? (Sent, b + 1, a) : (Mismatch, null, null);
    }
}

/// <summary>
/// The load's whole result: the send outcome, both lookups, the verification and the body size sent.
/// <see cref="ManifestError"/> is why the manifest could not be written, if it could not.
/// </summary>
internal sealed record LoadRunResult(
    LoadOutcome Outcome,
    long? Before,
    long? After,
    string? LookupFailure,
    string Verification,
    long? ExpectedFirst,
    long? ExpectedLast,
    int BodyBytes,
    Exception? ManifestError = null
);

/// <summary>
/// The load generator's orchestration, with its destination and manifest injected: reserve the
/// manifest, look up the last sequence number, send, look it up again, verify, write the manifest
/// once. A failed lookup is recorded, and neither it nor a failed write loses the send's outcome.
/// </summary>
internal static class LoadRun
{
    public static async Task<LoadRunResult> RunAsync(
        ILoadTarget target,
        Func<IManifestWriter> reserve,
        long seed,
        long start,
        long count,
        int batchEvents,
        DateTimeOffset? expires,
        TimeProvider clock,
        Func<LoadRunResult, string> render,
        int bodyBytes = EventGenerator.DefaultBodyBytes
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(render);
        using IManifestWriter manifest = reserve();
        (long? before, string? beforeFailure) = await LookupAsync(target).ConfigureAwait(false);
        LoadOutcome outcome = await LoadSender
            .SendAsync(target, seed, start, count, batchEvents, expires, clock, bodyBytes)
            .ConfigureAwait(false);
        (long? after, string? afterFailure) = await LookupAsync(target).ConfigureAwait(false);
        (string status, long? first, long? last) = LoadVerification.Check(
            before,
            after,
            outcome.Accepted,
            count,
            outcome.InDoubtFirst is not null
        );
        var result = new LoadRunResult(
            outcome,
            before,
            after,
            beforeFailure ?? afterFailure,
            status,
            first,
            last,
            bodyBytes
        );
        try
        {
            manifest.Write(render(result));
        }
        catch (Exception e)
        {
            // Containment boundary: the manifest. The caller tells what was sent, which nothing else records now.
            return result with { ManifestError = e };
        }
        return result;
    }

    private static async Task<(long? Value, string? Failure)> LookupAsync(ILoadTarget target)
    {
        try
        {
            return (await target.LastSequenceAsync(CancellationToken.None).ConfigureAwait(false), null);
        }
        catch (Exception e)
        {
            // Containment boundary: an optional lookup. The manifest records it as unverifiable.
            return (null, $"{e.GetType().Name}: {e.Message}");
        }
    }
}
