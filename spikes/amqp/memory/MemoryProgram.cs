using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Spruit.Spikes.Amqp.Peer;

namespace Spruit.Spikes.Amqp.Memory;

// Checks 2 and 3 of decision 0018. The commands memory, credit and takeover make one run each and write
// its log, as judge/RULES.md describes it; list writes the credit run's list. peer is the fake hub on
// loopback for trying them out: it serves one event again and again, or --count events, until its input
// ends. window answers a question of its own (WindowRun),
// and may-send whether the identity could send (SendProbe). The runs record, and leave the judging to the judge. Exit code
// 0: evidence recorded. 2: wrong options. 3: not. may-send has exit codes of its own.
internal static class MemoryProgram
{
    public static Task<int> Main(string[] args) => RunAsync(args, Environment.GetEnvironmentVariable, Console.Error);

    internal static async Task<int> RunAsync(string[] args, Func<string, string?> env, TextWriter error)
    {
        try
        {
            var o = new Arguments(args, env);
            return args[0] switch
            {
                "peer" => await PeerAsync(o),
                "memory" => await MemoryAsync(o),
                "credit" => await CreditAsync(o),
                "takeover" => await TakeoverAsync(o),
                "list" => await ListAsync(o),
                "window" => await WindowAsync(o),
                "may-send" => await SendProbe.RunAsync(Hubs.Of(o), TimeSpan.FromSeconds(5), Console.Out),
                _ => throw new UsageException(
                    "the command is peer, memory, credit, takeover, list, window or may-send"
                ),
            };
        }
        catch (UsageException e)
        {
            await error.WriteLineAsync(e.Message);
            return 2;
        }
        catch (Exception e) // containment boundary: a message can hold a name, a path or an id, its type can't
        {
            await error.WriteLineAsync("the command failed: " + Sanitize.Exception(e));
            return 3;
        }
    }

    // With --ca, connections use TLS, and the certificate to trust is written to that file.
    private static async Task<int> PeerAsync(Arguments o)
    {
        int body = o.Int("--body", 1024);
        int count = o.Int("--count", 0);
        string? ca = o.Get("--ca");
        using X509Certificate2? certificate = ca is null ? null : FakePeer.SelfSigned(Hubs.FakeNamespace, ca);
        await using var peer = new FakePeer(
            new FakePeerOptions
            {
                Namespace = Hubs.FakeNamespace,
                Repeat = count == 0 ? Messages.Event(0, body) : null,
                Certificate = certificate,
                FragmentSize = 60_000,
            }
        );
        for (int i = 0; i < o.Int("--partitions", 1) && count > 0; i++)
        {
            peer.Enqueue($"{Hubs.FakeHub}/ConsumerGroups/$Default/Partitions/{i}", Messages.Events(count, body));
        }

        await Console.Out.WriteLineAsync(peer.Port.ToString(CultureInfo.InvariantCulture));
        await Console.In.ReadToEndAsync();
        return 0;
    }

    private static RunSettings Settings(Arguments o, string mode, Target target) =>
        new(
            Guid.NewGuid().ToString("N"),
            o.Get("--sitting") ?? "local",
            mode,
            Clients.Library(o),
            o.Int("--body", 1024),
            o.Int("--partitions", 1),
            target.Endpoint.UseTls
        );

    // Runs, and ends the log with the reason if the run could not do what it is for.
    private static async Task<int> RecordAsync(RunLog log, Func<Task<string?>> run)
    {
        string? why;
        try
        {
            why = await run();
        }
        catch (Exception e) // containment boundary: the top of a run, whose log has to say that it failed
        {
            why = Sanitize.Exception(e);
        }

        return log.End(why) ? 0 : 3;
    }

    private static async Task<int> MemoryAsync(Arguments o)
    {
        Target target = Hubs.Of(o);
        RunSettings settings = Settings(o, "memory", target);
        IClient client = Clients.Make(settings.Library);
        int readings = o.Int("--readings", settings.BodyBytes == 1024 ? 40 : 20);
        long step = o.Int("--step", (int)MemoryRun.Step);
        string leak = o.Get("--leak") ?? "none";
        Leak planted = Leak.Parse(leak, readings * 3 / 10 * step, readings * step); // from the end of the warm-up on
        var log = new RunLog(Console.Out);
        log.Start(settings, w => w.WriteString("leak", leak));
        return await RecordAsync(log, () =>
            MemoryRun.RunAsync(client, target, settings, readings, step, planted, log, MemoryTimes.Rules)
        );
    }

    private static async Task<int> CreditAsync(Arguments o)
    {
        Target target = Hubs.Of(o);
        RunSettings settings = Settings(o, "credit", target);
        string partition = o.Get("--partition") ?? "0";
        var log = new RunLog(Console.Out);
        log.Start(settings, w =>
        {
            w.WriteBoolean("autoCredit", false);
            w.WriteString("partition", partition);
        });
        return await RecordAsync(log, () =>
            CreditRun.RunAsync(settings.Library, target, partition, log, CreditTimes.Rules)
        );
    }

    private static async Task<int> TakeoverAsync(Arguments o)
    {
        Target target = Hubs.Of(o);
        RunSettings settings = Settings(o, "takeover", target);
        long epoch = o.Int("--epoch", 1);
        var log = new RunLog(Console.Out);
        log.Start(settings);
        return await RecordAsync(log, async () =>
        {
            await TakeoverRun.RunAsync(settings.Library, target, settings.Partitions, epoch, Waits.Rules, log);
            return null;
        });
    }

    private static async Task<int> ListAsync(Arguments o)
    {
        string? why = await CreditRun.ListAsync(
            Clients.Library(o),
            Hubs.Of(o),
            o.Get("--partition") ?? "0",
            o.Int("--count", 1000),
            CreditTimes.Rules.Arrival,
            Console.Out
        );
        await Console.Error.WriteLineAsync(why);
        return why is null ? 0 : 3;
    }

    private static async Task<int> WindowAsync(Arguments o)
    {
        string call = o.Need("--dispose-delivery");
        if (call is not ("yes" or "no"))
        {
            throw new UsageException("--dispose-delivery is yes or no");
        }

        await WindowRun.RunAsync(
            Hubs.Of(o),
            o.Get("--partition") ?? "0",
            call == "yes",
            o.Int("--count", 6000),
            TimeSpan.FromMinutes(1),
            Console.Out
        );
        return 0;
    }
}

// A command, then pairs of a name and its value; and the environment's variables.
internal sealed class Arguments
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public Arguments(string[] args, Func<string, string?> env)
    {
        Env = env;
        if (args.Length % 2 != 1)
        {
            throw new UsageException("a command, then pairs of a name and its value");
        }

        for (int i = 1; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !_values.TryAdd(args[i], args[i + 1]))
            {
                throw new UsageException("argument " + i.ToString(CultureInfo.InvariantCulture) + " is no new name");
            }
        }
    }

    public Func<string, string?> Env { get; }

    public string? Get(string name) => _values.GetValueOrDefault(name);

    public string Need(string name) => Get(name) ?? throw new UsageException(name + " is required");

    public int Int(string name, int? otherwise = null) =>
        Get(name) is not { } text && otherwise is { } value ? value
        : int.TryParse(Need(name), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n
        : throw new UsageException(name + " needs a whole number");
}
