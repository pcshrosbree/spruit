using System.Text.Json;

namespace Spruit.Spikes.Amqp.Memory;

// Counts deliveries as they arrive, and lets the run wait for a count. arriving is called at each
// arrival, under the sink's lock, with its ordinal; what it returns gets the sequence number.
internal sealed class CountingSink(Func<int, Action<long>> arriving) : Sink
{
    private readonly Lock _lock = new();
    private int _arrivals;
    private int _count;
    private int _awaited = int.MaxValue;
    private TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override Action<long> Arriving()
    {
        Action<long> complete;
        lock (_lock)
        {
            complete = arriving(++_arrivals);
        }

        return sequence =>
        {
            complete(sequence);
            lock (_lock)
            {
                _count++;
                if (_count >= _awaited)
                {
                    _reached.TrySetResult();
                }
            }
        };
    }

    // Whether that many have arrived in all before the wait is over.
    public async Task<bool> ReachesAsync(int count, TimeSpan wait)
    {
        Task reached;
        lock (_lock)
        {
            if (_count >= count)
            {
                return true;
            }

            _awaited = count;
            _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reached = _reached.Task;
        }

        return await Task.WhenAny(reached, Task.Delay(wait)) == reached;
    }
}

// How long a quiet window lasts, a little longer than the rules ask for, since a timer may fire early,
// and how long a grant's events may take.
internal sealed record CreditTimes(TimeSpan Quiet, TimeSpan Arrival)
{
    public static CreditTimes Rules => new(TimeSpan.FromSeconds(10.1), TimeSpan.FromSeconds(30));
}

// The credit run of judge/RULES.md, check 3. The list before the run and the look at the next event
// after it are the other library's. Returns why the run is inconclusive, or null.
internal static class CreditRun
{
    private const string NoNumber = "an event came without its sequence number";
    private static readonly int[] s_grants = [1, 10, 100, 1, 10, 100, 1];

    public static async Task<string?> RunAsync(
        string library,
        Target target,
        string partition,
        RunLog log,
        CreditTimes times
    )
    {
        var endings = new Endings(log);
        long last = -1;
        bool unnumbered = false;
        // The delivery's place in the log is taken as it arrives, in the same order as the grants' places.
        var sink = new CountingSink(ordinal =>
        {
            Place place = log.Reserve("delivery");
            return sequence =>
            {
                last = sequence;
                unnumbered |= sequence < 0; // what a client gives for an event without a number
                log.Complete(place, w =>
                {
                    w.WriteNumber("ordinal", ordinal);
                    w.WriteNumber("sequence", sequence);
                });
            };
        });
        IClient client = Clients.Make(library);
        await using (client)
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            await client.ConnectAsync(target, endings.Connection, timeout.Token);
            endings.Attaching(0, partition);
            Action<int> grant = await client.AttachAsync(
                new LinkPlan(target.Path(partition), EventHubsLink.Earliest),
                sink,
                (c, e) => endings.Link(0, c, e),
                timeout.Token
            );
            endings.Opened(0, partition);
            string? why = await RoundsAsync(sink, grant, endings, times, log);
            why ??= unnumbered ? NoNumber : null;
            if (why is not null)
            {
                return why;
            }

            IReadOnlyList<long> next = await ReadAsync(
                Clients.Other(library),
                target,
                partition,
                LinkPlan.After(last),
                1,
                times.Arrival
            );
            if (next.Count == 0)
            {
                return "no event was waiting at the end";
            }

            if (next[0] < 0)
            {
                return NoNumber;
            }

            log.Record("next-event", w => w.WriteNumber("sequence", next[0]));
            endings.Observed();
        }

        return null;
    }

    private static async Task<string?> RoundsAsync(
        CountingSink sink,
        Action<int> grant,
        Endings endings,
        CreditTimes times,
        RunLog log
    )
    {
        await QuietAsync(0, times.Quiet, log);
        int allowed = 0;
        for (int i = 1; i <= s_grants.Length; i++)
        {
            int number = i;
            int credit = s_grants[i - 1];
            allowed += credit;
            log.Record("grant-start", w =>
            {
                w.WriteNumber("grant", number);
                w.WriteNumber("credit", credit);
            });
            Exception? failed = null;
            try
            {
                grant(credit);
            }
            catch (Exception e) // containment boundary: that a grant fails is evidence, recorded by its type
            {
                failed = e;
            }

            log.Record("grant-end", w =>
            {
                w.WriteNumber("grant", number);
                w.WriteBoolean("ok", failed is null);
                w.WriteString("exception", failed is null ? null : Sanitize.Exception(failed));
            });
            if (failed is not null)
            {
                return "a grant failed";
            }

            if (!await sink.ReachesAsync(allowed, times.Arrival))
            {
                return "too few events came for a grant";
            }

            await QuietAsync(number, times.Quiet, log);
            if (endings.Early.IsCompleted)
            {
                return "the link or the connection ended";
            }
        }

        return null;
    }

    private static async Task QuietAsync(int window, TimeSpan length, RunLog log)
    {
        log.Record("window-start", w => w.WriteNumber("window", window));
        await Task.Delay(length);
        log.Record("window-end", w => w.WriteNumber("window", window));
    }

    // The first events of a partition from a filter on, read with one library: their sequence numbers.
    public static async Task<IReadOnlyList<long>> ReadAsync(
        string library,
        Target target,
        string partition,
        string filter,
        int count,
        TimeSpan arrival
    )
    {
        var numbers = new List<long>();
        var sink = new CountingSink(_ => numbers.Add);
        IClient client = Clients.Make(library);
        await using (client)
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            await client.ConnectAsync(target, (_, _) => { }, timeout.Token);
            Action<int> grant = await client.AttachAsync(
                new LinkPlan(target.Path(partition), filter),
                sink,
                (_, _) => { },
                timeout.Token
            );
            grant(count);
            await sink.ReachesAsync(count, arrival);
        }

        return numbers;
    }

    // The list that the judge compares the deliveries with.
    public static async Task<string?> ListAsync(
        string underTest,
        Target target,
        string partition,
        int count,
        TimeSpan arrival,
        TextWriter output
    )
    {
        IReadOnlyList<long> numbers = await ReadAsync(
            Clients.Other(underTest),
            target,
            partition,
            EventHubsLink.Earliest,
            count,
            arrival
        );
        using var stream = new MemoryStream();
        await using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("partition", partition);
            w.WriteStartArray("sequences");
            foreach (long n in numbers)
            {
                w.WriteNumberValue(n);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        await output.WriteLineAsync(System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        return numbers.Any(n => n < 0) ? NoNumber
            : numbers.Count == count ? null
            : "the partition holds too few events";
    }
}
