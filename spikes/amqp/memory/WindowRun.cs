using System.Text.Json;

namespace Spruit.Spikes.Amqp.Memory;

// Whether Microsoft.Azure.Amqp goes on receiving on one link past its session's window of 5,000
// transfers, with DisposeDelivery called for each message or without it. It is a question of its own
// and no part of a check: one line of JSON, and no verdict.
internal static class WindowRun
{
    private const int Batch = 300;

    public static async Task RunAsync(
        Target target,
        string partition,
        bool dispose,
        long events,
        TimeSpan quiet,
        TextWriter output
    )
    {
        var meter = new Meter(new Leak("none", "steady", 0, 0, 0));
        var sink = new MeteredLink(Batch, meter);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed closed = (condition, _) => ended.TrySetResult(Clients.Condition(condition) ?? "none");
        string stopped;
        long received;
        await using (var client = new AzureClient(dispose))
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            await client.ConnectAsync(target, closed, timeout.Token);
            var plan = new LinkPlan(target.Path(partition), EventHubsLink.Earliest);
            sink.Grant = await client.AttachAsync(plan, sink, closed, timeout.Token);
            Task all = meter.Expect(1);
            sink.Allow(events);
            (stopped, received) = await StopAsync(all, ended.Task, meter, quiet);
        }

        using var line = new MemoryStream();
        using (var w = new Utf8JsonWriter(line))
        {
            w.WriteStartObject();
            w.WriteString("kind", "window");
            w.WriteBoolean("disposeDelivery", dispose);
            w.WriteNumber("asked", events);
            w.WriteNumber("received", received);
            w.WriteString("stopped", stopped);
            w.WriteString("condition", stopped == "ended" ? await ended.Task : null);
            w.WriteEndObject();
        }

        await output.WriteLineAsync(System.Text.Encoding.UTF8.GetString(line.ToArray()));
    }

    // all: everything asked for came. quiet: nothing came for so long, with the link still open. ended:
    // the link or the connection ended. The count is that of this moment, before anything is closed.
    private static async Task<(string Stopped, long Received)> StopAsync(
        Task all,
        Task ended,
        Meter meter,
        TimeSpan quiet
    )
    {
        while (true)
        {
            TimeSpan left = quiet - meter.Silence;
            if (left > TimeSpan.Zero)
            {
                _ = await Task.WhenAny(all, ended, Task.Delay(left));
            }

            long received = meter.Events;
            if (all.IsCompleted || ended.IsCompleted)
            {
                // Read again: the last event may have come since.
                return (all.IsCompleted ? "all" : "ended", meter.Events);
            }

            if (meter.Silence >= quiet)
            {
                return ("quiet", received);
            }
        }
    }
}
