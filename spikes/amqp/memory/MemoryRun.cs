using System.Globalization;

namespace Spruit.Spikes.Amqp.Memory;

// What one link of the memory run has been granted and has given back. Credit is granted a batch at
// a time, the next one when every event of the last has arrived and been released: so both libraries
// are asked for the same, though one sets credit and the other adds it, and nothing is left over at
// a reading.
internal sealed class MeteredLink(int batch, Meter meter) : Sink
{
    private readonly Lock _lock = new();
    private long _quota;
    private long _outstanding;

    // Grants credit on the library's link; set once the link is attached.
    public Action<int>? Grant { get; set; }

    public void Allow(long events)
    {
        lock (_lock)
        {
            _quota += events;
            GrantNext();
        }
    }

    public override void Copied(ReadOnlySpan<byte> message) => meter.Message(message);

    public override void Released()
    {
        meter.Count();
        bool done;
        lock (_lock)
        {
            _outstanding--;
            if (_outstanding == 0)
            {
                GrantNext();
            }

            done = _outstanding == 0;
        }

        if (done)
        {
            meter.LinkIdle();
        }
    }

    private void GrantNext()
    {
        int next = (int)Math.Min(batch, _quota);
        if (next > 0 && _outstanding == 0)
        {
            _quota -= next;
            _outstanding = next;
            Grant!(next); // set when the link was attached
        }
    }
}

// The memory run of judge/RULES.md, check 2: one connection, a link for each partition, and a reading
// after every Step events. Returns why the run is inconclusive, or null.
internal static class MemoryRun
{
    public const long Step = 50_000;
    private const int Batch = 300;

    public static async Task<string?> RunAsync(
        IClient client,
        Target target,
        RunSettings settings,
        int readings,
        long step,
        Leak leak,
        RunLog log,
        MemoryTimes times
    )
    {
        var meter = new Meter(leak);
        var endings = new Endings(log);
        var links = new List<MeteredLink>();
        string? why = null;
        await using (client)
        {
            using (var timeout = new CancellationTokenSource(Clients.OpenTimeout))
            {
                await client.ConnectAsync(target, endings.Connection, timeout.Token);
                for (int i = 0; i < settings.Partitions; i++)
                {
                    int link = i;
                    string partition = i.ToString(CultureInfo.InvariantCulture);
                    var sink = new MeteredLink(Batch, meter);
                    var plan = new LinkPlan(target.Path(partition), EventHubsLink.Earliest);
                    sink.Grant = await client.AttachAsync(
                        plan,
                        sink,
                        (c, e) => endings.Link(link, c, e),
                        timeout.Token
                    );
                    endings.Opened(link, partition);
                    links.Add(sink);
                }
            }

            var renewals = new Renewals(client, times.Renew, log);
            Record(log, 0, meter, leak);
            for (int reading = 1; reading <= readings && why is null; reading++)
            {
                why = await StepAsync(
                    endings,
                    meter,
                    links,
                    (reading - 1) * step,
                    reading * step,
                    renewals,
                    times.Stall
                );
                if (why is null)
                {
                    Record(log, reading, meter, leak);
                }
            }

            endings.Observed();
        }

        return why;
    }

    // Receives on until so many events have come in all. Each link's share is that of the running total, so
    // that at the end of the run every partition has given the same.
    private static async Task<string?> StepAsync(
        Endings endings,
        Meter meter,
        IReadOnlyList<MeteredLink> links,
        long from,
        long to,
        Renewals renewals,
        TimeSpan stall
    )
    {
        Task idle = meter.Expect(links.Count);
        for (int i = 0; i < links.Count; i++)
        {
            links[i].Allow(Share(to, i, links.Count) - Share(from, i, links.Count));
        }

        while (!idle.IsCompleted)
        {
            await renewals.RenewIfDueAsync();
            TimeSpan left = stall - meter.Silence;
            TimeSpan wait = left < renewals.Left ? left : renewals.Left;
            if (wait > TimeSpan.Zero)
            {
                _ = await Task.WhenAny(idle, endings.Early, Task.Delay(wait));
            }

            if (idle.IsCompleted)
            {
                break; // whether a silence was too long is looked at below
            }

            if (endings.Early.IsCompleted)
            {
                return "a link or the connection ended";
            }

            if (meter.Silence >= stall)
            {
                break;
            }
        }

        return meter.Silence >= stall ? "no event came for too long" : null;
    }

    private static long Share(long total, int link, int links) => (total + links - 1 - link) / links;

    private static void Record(RunLog log, int reading, Meter meter, Leak leak)
    {
        (long Bytes, long Smallest, long Largest) bodies = meter.Bodies;
        Reading r = Reading.Take();
        log.Record("memory", w =>
        {
            w.WriteNumber("reading", reading);
            w.WriteNumber("leaked", leak.Bytes);
            w.WriteNumber("events", meter.Events);
            w.WriteNumber("bodyBytes", bodies.Bytes);
            w.WriteNumber("smallestBody", bodies.Smallest);
            w.WriteNumber("largestBody", bodies.Largest);
            w.WriteNumber("wireBytes", meter.WireBytes);
            w.WriteNumber("managedBytes", r.Managed);
            w.WriteNumber("mallocBytes", r.Malloc);
            w.WriteNumber("restBytes", r.Rest);
            w.WriteNumber("allocatedBytes", r.Allocated);
            w.WriteNumber("residentBytes", r.Resident);
            w.WriteNumber("committedBytes", r.Committed);
            w.WriteNumber("mallocFreeBytes", r.MallocFree);
            w.WriteNumber("collection", r.Collection);
            w.WriteNumber("threads", r.Threads);
        });
    }
}

// How long no event may come, and how often a new token is put on the connection.
internal sealed record MemoryTimes(TimeSpan Stall, TimeSpan Renew)
{
    public static MemoryTimes Rules => new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(20));
}

// Puts a new token on the connection every so often, and in any case before the last one ends. The
// sign-in's library gives out the same token until five minutes before its end, so a renewal comes four
// minutes before it, and again soon after if the token is still the old one. Never at a reading.
internal sealed class Renewals(IClient client, TimeSpan every, RunLog log)
{
    private static readonly TimeSpan s_beforeTheEnd = TimeSpan.FromMinutes(4);
    private DateTimeOffset _last = DateTimeOffset.UtcNow;

    public TimeSpan Left => Due - DateTimeOffset.UtcNow;

    private DateTimeOffset Due
    {
        get
        {
            DateTimeOffset end = client.TokenExpires - s_beforeTheEnd;
            DateTimeOffset due = _last + every < end ? _last + every : end;
            DateTimeOffset soonest = _last + (every / 20);
            return due > soonest ? due : soonest;
        }
    }

    public async Task RenewIfDueAsync()
    {
        if (Left > TimeSpan.Zero)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
        await client.RenewAsync(timeout.Token);
        _last = DateTimeOffset.UtcNow;
        long left = (long)(client.TokenExpires - _last).TotalSeconds;
        log.Record("token-renewed", w => w.WriteNumber("secondsLeft", left));
    }
}

// The openings and endings of one connection's links, for the memory and the credit run.
internal sealed class Endings(RunLog log)
{
    private readonly TaskCompletionSource _early = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _observed;

    // Completes when a link or the connection ends before Observed.
    public Task Early => _early.Task;

    // The run has what it is for: an ending from here on is the tool's own closing.
    public void Observed() => _observed = true;

    // The credit run's record from before the link can open: a hub that sends without credit may do so before
    // Opened is written.
    public void Attaching(int link, string partition) => Place("link-attach", link, partition);

    public void Opened(int link, string partition) => Place("link-open", link, partition);

    private void Place(string name, int link, string partition) => log.Record(name, w =>
        {
            w.WriteNumber("link", link);
            w.WriteString("partition", partition);
        });

    public void Link(int link, string? condition, Exception? e) => Write("link-close", link, condition, e);

    public void Connection(string? condition, Exception? e) => Write("connection-close", null, condition, e);

    private void Write(string name, int? link, string? condition, Exception? e)
    {
        bool after = _observed;
        log.Record(name, w =>
        {
            if (link is { } l)
            {
                w.WriteNumber("link", l);
            }

            w.WriteBoolean("afterObservation", after);
            w.WriteString("condition", Clients.Condition(condition));
            w.WriteString("exception", e is null ? null : Sanitize.Exception(e));
        });
        if (!after)
        {
            _early.TrySetResult();
        }
    }
}
