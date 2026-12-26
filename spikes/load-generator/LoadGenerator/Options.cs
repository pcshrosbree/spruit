using System.Globalization;
using System.Text.RegularExpressions;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>A command line or setting that the tool refuses; the message says why.</summary>
/// <param name="message">Why the tool refuses, for the person running it.</param>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>Which identity the tool signs in as.</summary>
internal enum IdentityKind
{
    /// <summary>The machine's system-assigned managed identity.</summary>
    ManagedIdentity,

    /// <summary>A service principal with a certificate: SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT.</summary>
    ServicePrincipal,

    /// <summary>The Azure CLI's active account.</summary>
    AzureCli,
}

/// <summary>The chosen identity, with the service principal's settings when that is the choice.</summary>
internal sealed record IdentityChoice(IdentityKind Kind, string? Tenant, string? Client, string? CertificatePath)
{
    /// <summary>
    /// The identity named by the <c>--identity</c> flag, which is required: <c>managed</c>,
    /// <c>service-principal</c> or <c>cli</c>. The environment never chooses it. The three
    /// service-principal variables must all be set for <c>service-principal</c> and all be unset
    /// for the other two, so that a stray or mistyped variable is refused rather than ignored.
    /// An empty value counts as unset.
    /// </summary>
    public static IdentityChoice Parse(string? flag, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        IdentityKind kind = flag switch
        {
            null => throw new UsageException("--identity is required: managed, service-principal or cli"),
            "managed" => IdentityKind.ManagedIdentity,
            "service-principal" => IdentityKind.ServicePrincipal,
            "cli" => IdentityKind.AzureCli,
            _ => throw new UsageException($"--identity must be managed, service-principal or cli, not '{flag}'"),
        };
        string? tenant = NonEmpty(environment("SPRUIT_TENANT"));
        string? client = NonEmpty(environment("SPRUIT_CLIENT"));
        string? cert = NonEmpty(environment("SPRUIT_CERT"));
        int set = (tenant is null ? 0 : 1) + (client is null ? 0 : 1) + (cert is null ? 0 : 1);
        if (kind == IdentityKind.ServicePrincipal)
        {
            return set == 3
                ? new IdentityChoice(kind, tenant, client, cert)
                : throw new UsageException(
                    "--identity service-principal needs all of SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT"
                );
        }
        return set == 0
            ? new IdentityChoice(kind, null, null, null)
            : throw new UsageException(
                $"--identity {flag} needs SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT all unset; one or more is set"
            );
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

/// <summary>
/// <c>SPRUIT_EXPIRES</c>: when the test set-up is due to be deleted, after which nothing is sent.
/// An ISO 8601 time with a UTC offset; unset or blank means no expiry.
/// </summary>
internal static partial class Expiry
{
    public const string Variable = "SPRUIT_EXPIRES";

    public static DateTimeOffset? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        string trimmed = text.Trim();
        if (!HasOffset().IsMatch(trimmed))
        {
            throw new UsageException($"{Variable} has no UTC offset: give one, such as Z or +00:00");
        }
        if (
            !DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out DateTimeOffset expires
            ) || !LooksIso().IsMatch(trimmed)
        )
        {
            throw new UsageException($"{Variable} is not an ISO 8601 time");
        }
        return expires;
    }

    /// <summary>True when <paramref name="expires"/> is set and <paramref name="now"/> is at or after it.</summary>
    public static bool HasPassed(DateTimeOffset? expires, DateTimeOffset now) => expires is { } e && now >= e;

    [GeneratedRegex(
        @"(Z|[+-]\d{2}:?\d{2})$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex HasOffset();

    [GeneratedRegex(
        @"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex LooksIso();
}

/// <summary>
/// The tool's <c>--name value</c> flags. Each flag may appear once, and a flag the tool does not
/// take is refused, so that a misspelt one is never silently ignored.
/// </summary>
internal sealed partial class Flags
{
    private readonly Dictionary<string, string> _values;

    private Flags(Dictionary<string, string> values) => _values = values;

    public static Flags Parse(IReadOnlyList<string> args, IReadOnlyCollection<string> allowed)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(allowed);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Count; i += 2)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new UsageException($"expected a flag such as --name, not '{arg}'");
            }
            string name = arg[2..];
            if (!allowed.Contains(name, StringComparer.Ordinal))
            {
                throw new UsageException($"there is no --{name}");
            }
            // No value begins with "--"; one that does is the next flag.
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new UsageException($"--{name} needs a value");
            }
            if (!values.TryAdd(name, args[i + 1]))
            {
                throw new UsageException($"--{name} is given twice");
            }
        }
        return new Flags(values);
    }

    public string Required(string name) =>
        _values.TryGetValue(name, out string? value) ? value : throw new UsageException($"--{name} is required");

    public string? Optional(string name) => _values.GetValueOrDefault(name);

    public long RequiredLong(string name) => ParseLong(name, Required(name));

    public long Long(string name, long fallback) =>
        _values.TryGetValue(name, out string? value) ? ParseLong(name, value) : fallback;

    public int Int(string name, int fallback)
    {
        long value = Long(name, fallback);
        return value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new UsageException($"--{name} is out of range: {value}");
    }

    /// <summary>
    /// The namespace from <c>--namespace</c>, which is required and has no default: a host name
    /// of the form <c>NAME.servicebus.windows.net</c>. Returns the host, lowercased, and its first label.
    /// </summary>
    public (string Host, string Name) Namespace()
    {
        string host = Required("namespace").Trim().ToLowerInvariant();
        if (!HostName().IsMatch(host))
        {
            throw new UsageException("--namespace must be a host name of the form NAME.servicebus.windows.net");
        }
        return (host, host[..host.IndexOf('.', StringComparison.Ordinal)]);
    }

    /// <summary>The hub from <c>--hub</c>, which is required and has no default.</summary>
    public string Hub()
    {
        string hub = Required("hub");
        return HubName().IsMatch(hub)
            ? hub
            : throw new UsageException(
                "--hub must be an event hub name: letters, digits, '.', '_' and '-', starting with a letter or digit"
            );
    }

    /// <summary>The partition from <c>--partition</c>, which is required and has no default.</summary>
    public string Partition()
    {
        string partition = Required("partition");
        return string.IsNullOrWhiteSpace(partition)
            ? throw new UsageException("--partition must be a partition's id, such as 0")
            : partition;
    }

    private static long ParseLong(string name, string value) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long result)
            ? result
            : throw new UsageException($"--{name} must be a whole number, not '{value}'");

    [GeneratedRegex(
        @"^[a-z0-9][a-z0-9-]{0,48}\.servicebus\.windows\.net$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex HostName();

    [GeneratedRegex(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex HubName();
}
