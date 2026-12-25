using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Azure.Identity;

namespace Spruit.Spikes.Amqp.Memory;

// The hub that a run reads: the fake peer on loopback if --port is given, else a real one. A real hub
// is always reached over TLS on port 5671. Its namespace and the sign-in come from the environment and
// not from the command line, and none of them is printed: SPRUIT_FQNS, and either SPRUIT_IDENTITY, the
// client id of a user-assigned managed identity of the machine or `system` for the machine's own, or SPRUIT_TENANT, SPRUIT_CLIENT and
// SPRUIT_CERT of a service principal. Both at once are refused, and so is neither: a missing variable must
// not make a run use the rights of whoever is signed in to the Azure CLI. --group has to name a consumer
// group, and not $Default, because the runs put other readers off the partitions they read.
internal static partial class Hubs
{
    public const string FakeNamespace = "fake.example";
    public const string FakeHub = "hub";

    // The longest names that Azure's naming rules allow.
    private const int MaxHubName = 256;
    private const int MaxGroupName = 50;

    public static Target Of(Arguments o)
    {
        Func<string, string?> env = o.Env;
        if (o.Get("--port") is not null)
        {
            return new Target(
                new Endpoint(FakeNamespace, "127.0.0.1", o.Int("--port"), o.Get("--tls") is not null),
                FakeHub,
                "$Default",
                new SasTokenSource("local", "local", TimeSpan.FromHours(1), TimeProvider.System)
            );
        }

        string fqns = Variable(env, "SPRUIT_FQNS");
        if (!Fqns().IsMatch(fqns))
        {
            throw new UsageException("SPRUIT_FQNS needs an Event Hubs namespace's host name");
        }

        string hub = Name(o, "--hub", MaxHubName);
        string group = Name(o, "--group", MaxGroupName);
        return new Target(Endpoint.ForNamespace(fqns), hub, group, SignIn(env));
    }

    private static ITokenSource SignIn(Func<string, string?> env)
    {
        string[] principal = ["SPRUIT_TENANT", "SPRUIT_CLIENT", "SPRUIT_CERT"];
        if (env("SPRUIT_IDENTITY") is { Length: > 0 } identity)
        {
            if (Array.Exists(principal, name => env(name) is { Length: > 0 }))
            {
                throw new UsageException("SPRUIT_IDENTITY and a service principal's variables can't both be set");
            }

            if (identity == "system")
            {
                return new EntraTokenSource(new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned));
            }

            // Given in this one form, and not repeated if it isn't.
            return Guid.TryParseExact(identity, "D", out Guid id)
                ? new EntraTokenSource(
                    new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(id.ToString("D")))
                )
                : throw new UsageException("SPRUIT_IDENTITY needs a client id, or system");
        }

        string[] values = Array.ConvertAll(principal, name => Variable(env, name));
        // The credential keeps the certificate for the life of the process.
        X509Certificate2 certificate = X509Certificate2.CreateFromPemFile(values[2], values[2]);
        return new EntraTokenSource(new ClientCertificateCredential(values[0], values[1], certificate));
    }

    // A name of an event hub or a consumer group. One that isn't is refused without being printed.
    private static string Name(Arguments o, string option, int longest) =>
        o.Need(option) is { } name && name.Length <= longest && EntityName().IsMatch(name)
            ? name
            : throw new UsageException(
                option
                    + " needs a name of letters, digits, '.', '-' or '_', starting and ending with a letter or digit, of at most "
                    + longest.ToString(CultureInfo.InvariantCulture)
                    + " characters"
            );

    private static string Variable(Func<string, string?> env, string name) =>
        env(name) is { Length: > 0 } value ? value : throw new UsageException(name + " is required for a real hub");

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?\z")]
    private static partial Regex EntityName();

    [GeneratedRegex(@"\A[a-z0-9]([a-z0-9-]*[a-z0-9])?\.servicebus\.windows\.net\z")]
    private static partial Regex Fqns();
}
