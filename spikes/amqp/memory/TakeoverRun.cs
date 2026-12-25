using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Spruit.Spikes.Amqp.Memory;

// One receiver of a case, on a connection of its own. It records its opening, its first event and every
// notice of an ending until Finish, which decides under the same lock what gave none.
internal sealed class CaseReceiver(string library, string caseName, string name, RunLog log) : IAsyncDisposable
{
    private readonly IClient _client = Clients.Make(library);
    private readonly Lock _lock = new();
    private readonly HashSet<string> _noticed = [];
    private static readonly TimeSpan s_event = TimeSpan.FromSeconds(60.5); // the rules allow 60
    private bool _finished;
    private bool? _came;
    private long _opened;

    // No ending has been noticed, and the library holds the connection and the link for open.
    public bool Open
    {
        get
        {
            lock (_lock)
            {
                return _noticed.Count == 0 && _client.Open;
            }
        }
    }

    // How long ago the link opened.
    public TimeSpan SinceOpened => Stopwatch.GetElapsedTime(_opened);

    private void Record(string evt, Action<Utf8JsonWriter>? fields = null) => log.Record(evt, w =>
        {
            w.WriteString("case", caseName);
            w.WriteString("receiver", name);
            fields?.Invoke(w);
        });

    private void Notice(string origin, string? condition, Exception? e)
    {
        lock (_lock)
        {
            if (_finished)
            {
                return; // the tool's own closing, after the case
            }

            _noticed.Add(origin);
            Record("notice", w =>
            {
                w.WriteString("origin", origin);
                w.WriteString("condition", Clients.Condition(condition));
                w.WriteString("exception", e is null ? null : Sanitize.Exception(e));
            });
        }
    }

    // Connects and signs in, all but the link; returns whether it worked. The case is not about this.
    public async Task<bool> ConnectAsync(Target target, string via)
    {
        bool ok = false;
        try
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            await _client.ConnectAsync(target, (c, e) => Notice("connection", c, e), timeout.Token);
            ok = true;
        }
        catch (Exception) // containment boundary: that it fails is what is recorded
        { }

        Record("connect", w =>
        {
            w.WriteString("via", via);
            w.WriteBoolean("ok", ok);
        });
        return ok;
    }

    // Attaches the link and takes one event; returns whether both worked. The event's record has the
    // time of its arrival.
    public async Task<bool> StartAsync(Target target, string partition, long epoch)
    {
        Record("open-start", w =>
        {
            w.WriteString("group", target.Group);
            w.WriteString("partition", partition);
            w.WriteNumber("epoch", epoch);
        });
        Action<int>? grant = null;
        var sink = new CountingSink(ordinal =>
        {
            Delivered(ordinal == 1);
            return _ => { };
        });
        try
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            grant = await _client.AttachAsync(
                new LinkPlan(target.Path(partition), EventHubsLink.Earliest, epoch),
                sink,
                (c, e) => Notice("link", c, e),
                timeout.Token
            );
        }
        catch (Exception) // containment boundary: that an opening fails is what is recorded
        { }

        _opened = Stopwatch.GetTimestamp();
        Record("open-end", w => w.WriteBoolean("ok", grant is not null));
        if (grant is null)
        {
            return false;
        }

        try
        {
            grant(1);
            await sink.ReachesAsync(1, s_event);
        }
        catch (Exception) // containment boundary: the link may have ended by now; then no event comes
        { }

        return Delivered(false);
    }

    // Records the first delivery once: as it arrives, or that none came. Returns whether it came.
    private bool Delivered(bool came)
    {
        lock (_lock)
        {
            if (_came is null)
            {
                _came = came;
                Record("first-delivery", w => w.WriteBoolean("came", came));
            }

            return _came.Value;
        }
    }

    // The wait is over: records which of the two gave no notice.
    public void Finish(bool say)
    {
        lock (_lock)
        {
            _finished = true;
            foreach (string origin in new[] { "link", "connection" })
            {
                if (say && !_noticed.Contains(origin))
                {
                    Record("no-notice", w => w.WriteString("origin", origin));
                }
            }
        }
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}

// How long each kind of case waits for an ending, a little longer than the rules ask for.
internal sealed record Waits(TimeSpan Ending, TimeSpan Silence)
{
    public static Waits Rules => new(TimeSpan.FromSeconds(60.5), TimeSpan.FromSeconds(300.5));
}

// The takeover run of judge/RULES.md, check 3: three rounds of a displaced, a reset, a closed and a
// silent case, one after the other. A step that fails ends its case, and the run goes on.
internal static class TakeoverRun
{
    private static readonly string[] s_kinds = ["displaced", "reset", "closed", "silent"];

    public static async Task RunAsync(
        string library,
        Target target,
        int partitions,
        long epoch,
        Waits waits,
        RunLog log
    )
    {
        int number = 0;
        for (int round = 1; round <= 3; round++)
        {
            foreach (string kind in s_kinds)
            {
                string name = kind + " " + round.ToString(CultureInfo.InvariantCulture);
                string partition = (number % partitions).ToString(CultureInfo.InvariantCulture);
                string? fault = null;
                try
                {
                    await CaseAsync(library, target, kind, name, partition, epoch + (2 * number), waits, log);
                }
                catch (Exception e) // containment boundary: a case that breaks off must not lose the others
                {
                    fault = Sanitize.Exception(e);
                }

                log.Record("case-end", w =>
                {
                    w.WriteString("case", name);
                    w.WriteString("fault", fault);
                });
                number++;
            }
        }
    }

    internal static async Task CaseAsync(
        string library,
        Target target,
        string kind,
        string name,
        string partition,
        long epoch,
        Waits waits,
        RunLog log
    )
    {
        await using Relay? relay =
            kind == "displaced" ? null : new Relay(target.Endpoint.ConnectHost, target.Endpoint.ConnectPort);
        Target through = relay is null
            ? target
            : target with
            {
                Endpoint = target.Endpoint with { ConnectHost = "127.0.0.1", ConnectPort = relay.Port },
            };
        await using var first = new CaseReceiver(library, name, "first", log);
        await using var challenger = new CaseReceiver(library, name, "challenger", log);
        bool whole = false;
        try
        {
            // The challenger is ready but for its link before the case begins.
            if (
                !await first.ConnectAsync(through, relay is null ? "hub" : "relay")
                || !await first.StartAsync(through, partition, epoch)
                || (relay is null && !await challenger.ConnectAsync(target, "hub"))
            )
            {
                return;
            }

            bool open = first.Open;
            log.Record("still-open", w =>
            {
                w.WriteString("case", name);
                w.WriteBoolean("open", open);
            });
            whole = open && await BreakAsync(relay, kind, name, challenger, target, partition, epoch + 1, waits, log);
        }
        finally
        {
            challenger.Finish(say: false);
            first.Finish(say: whole);
        }
    }

    // Makes happen to the first receiver what the case is about, and waits; returns whether it did.
    private static async Task<bool> BreakAsync(
        Relay? relay,
        string kind,
        string name,
        CaseReceiver challenger,
        Target target,
        string partition,
        long epoch,
        Waits waits,
        RunLog log
    )
    {
        if (relay is null)
        {
            if (!await challenger.StartAsync(target, partition, epoch))
            {
                return false;
            }

            TimeSpan left = waits.Ending - challenger.SinceOpened;
            await Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            return true;
        }

        long passed = relay.Passed;
        string? error = kind switch
        {
            "reset" => relay.Reset(),
            "closed" => await relay.EndAsync(),
            _ => await relay.SilenceAsync(),
        };
        log.Record("relay", w =>
        {
            w.WriteString("case", name);
            w.WriteString("action", kind);
            w.WriteNumber("connections", relay.Connections);
            w.WriteNumber("passedBytes", passed);
            w.WriteString("error", error);
        });
        if (error is not null)
        {
            return false;
        }

        await Task.Delay(kind == "silent" ? waits.Silence : waits.Ending);
        if (kind == "silent")
        {
            log.Record("relay-end", w =>
            {
                w.WriteString("case", name);
                w.WriteNumber("passedBytes", relay.PassedWhenSilent);
                w.WriteBoolean("endedReceiver", relay.EndedClient);
            });
        }

        return true;
    }
}
