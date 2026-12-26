using System.Reflection;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>
/// The command: it checks the flags and settings, connects, and renders the manifest.
/// <see cref="LoadRun"/> is the orchestration and <see cref="LoadSender"/> the sending loop.
/// </summary>
internal static class LoadCommand
{
    public const string Usage = """
        usage: load-generator --namespace HOST --hub HUB --partition ID --identity KIND
                              --seed N --count N --manifest FILE
                              [--start-index N] [--batch-events N] [--body-bytes N]
        It SENDS events to the hub. HOST is NAME.servicebus.windows.net; KIND is managed,
        service-principal or cli; FILE is a new file outside any git checkout. --body-bytes is a
        multiple of 8 from 8 to 1000000, 1024 by default.
        """;

    private static readonly string[] s_flags =
    [
        "namespace",
        "hub",
        "partition",
        "identity",
        "seed",
        "count",
        "manifest",
        "start-index",
        "batch-events",
        "body-bytes",
    ];

    /// <summary>
    /// Runs the tool; returns its exit code. <paramref name="environment"/> reads an environment variable, and
    /// <paramref name="connect"/> makes the producer for a host, a hub and a credential; the run disposes it.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        Func<string, string?> environment,
        Func<string, string, TokenCredential, EventHubProducerClient> connect,
        TimeProvider clock
    )
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(clock);
        Flags flags = Flags.Parse(args, s_flags);
        (string host, string ns) = flags.Namespace();
        string hub = flags.Hub();
        string partition = flags.Partition();
        IdentityChoice identity = IdentityChoice.Parse(flags.Optional("identity"), environment);
        long seed = flags.RequiredLong("seed");
        long count = flags.RequiredLong("count");
        long start = flags.Long("start-index", 0);
        int batchEvents = flags.Int("batch-events", int.MaxValue);
        int bodyBytes = BodyBytes(flags);
        LoadSender.End(start, count, batchEvents);
        DateTimeOffset? expires = Expiry.Parse(environment(Expiry.Variable));
        if (Expiry.HasPassed(expires, clock.GetUtcNow()))
        {
            throw new UsageException($"{Expiry.Variable} ({expires:O}) has passed; not sending");
        }
        string manifestPath = OutputGuard.Check(flags.Required("manifest"));

        DateTimeOffset started = clock.GetUtcNow();
        await using EventHubProducerClient producer = connect(host, hub, Credential(identity));
        LoadRunResult result = await LoadRun.RunAsync(
            new PartitionTarget(producer, partition),
            () => OutputGuard.Reserve(manifestPath),
            seed,
            start,
            count,
            batchEvents,
            expires,
            clock,
            r =>
                Manifest(r, seed, start, count, ns, hub, partition, expires, started, clock.GetUtcNow(), args).ToJson(),
            bodyBytes
        );
        await PrintAsync(result, start, count, manifestPath);
        return
            result.ManifestError is null
            && string.Equals(result.Verification, LoadVerification.Sent, StringComparison.Ordinal)
            ? 0
            : 1;
    }

    /// <summary>The credential for the identity chosen with --identity (see <see cref="IdentityChoice.Parse"/>).</summary>
    internal static TokenCredential Credential(IdentityChoice choice) =>
        choice.Kind switch
        {
            // System-assigned, named explicitly, so that AZURE_CLIENT_ID cannot redirect it to a
            // user-assigned identity.
            IdentityKind.ManagedIdentity => new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned),
            // Parse returns all three settings for a service principal.
            IdentityKind.ServicePrincipal => new ClientCertificateCredential(
                choice.Tenant!,
                choice.Client!,
                choice.CertificatePath!
            ),
            _ => new AzureCliCredential(),
        };

    /// <summary>The body size from <c>--body-bytes</c>, or the default; one the generator cannot make is refused.</summary>
    internal static int BodyBytes(Flags flags)
    {
        long bytes = flags.Long("body-bytes", EventGenerator.DefaultBodyBytes);
        return EventGenerator.IsBodySize(bytes)
            ? (int)bytes
            : throw new UsageException(
                $"--body-bytes must be a multiple of {EventGenerator.SmallestBodyBytes} from {EventGenerator.SmallestBodyBytes} to {EventGenerator.LargestBodyBytes}, not {bytes}"
            );
    }

    /// <summary>The manifest of a run.</summary>
    private static LoadManifest Manifest(
        LoadRunResult r,
        long seed,
        long start,
        long count,
        string ns,
        string hub,
        string partition,
        DateTimeOffset? expires,
        DateTimeOffset started,
        DateTimeOffset finished,
        IReadOnlyList<string> args
    )
    {
        LoadOutcome o = r.Outcome;
        string? stop =
            o.Stop == LoadStop.None ? null
            : o.Error is null ? o.Stop.ToString()
            : $"{o.Stop}: {o.Error.GetType().Name}";
        return new LoadManifest(
            LoadManifest.CurrentSchema,
            seed,
            EventGenerator.RuleVersion,
            r.BodyBytes,
            count,
            o.Accepted,
            o.Accepted > 0 ? start : null,
            o.Accepted > 0 ? start + o.Accepted - 1 : null,
            o.InDoubtFirst,
            o.InDoubtLast,
            ns,
            hub,
            partition,
            r.Before,
            r.After,
            r.LookupFailure,
            r.Verification,
            r.ExpectedFirst,
            r.ExpectedLast,
            stop,
            expires,
            started,
            finished,
            ["load-generator", .. args],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // The tool's own version ends in the commit it was built from.
                ["load-generator"] = Version(typeof(LoadCommand).Assembly),
                ["Azure.Messaging.EventHubs"] = Version(typeof(EventData).Assembly),
                ["Azure.Identity"] = Version(typeof(AzureCliCredential).Assembly),
            }
        );
    }

    private static string Version(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static async Task PrintAsync(LoadRunResult result, long start, long count, string manifestPath)
    {
        LoadOutcome outcome = result.Outcome;
        string manifest = result.ManifestError is null ? manifestPath : "not written";
        Console.WriteLine(
            $"{outcome.Accepted} of {count} events accepted ({outcome.Stop}); load {result.Verification}; manifest {manifest}"
        );
        if (outcome.Error is not null)
        {
            await Console.Error.WriteLineAsync($"stopped: {outcome.Error.GetType().Name}: {outcome.Error.Message}");
        }
        if (result.ManifestError is not null)
        {
            string doubt = outcome.InDoubtFirst is null
                ? "none in doubt"
                : $"in doubt: indexes {outcome.InDoubtFirst} to {outcome.InDoubtLast}";
            await Console.Error.WriteLineAsync(
                $"the manifest {manifestPath} could not be written: {result.ManifestError.GetType().Name}: {result.ManifestError.Message}"
            );
            await Console.Error.WriteLineAsync($"accepted: {outcome.Accepted} events from index {start}; {doubt}");
        }
    }
}
