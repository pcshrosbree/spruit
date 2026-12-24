using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Spruit.Spikes.AotReceive;

// `decode` runs without a network: each library decodes the same encoded message, in the published
// binary. `azure` and `lite` receive COUNT events from a real hub, signing in with the shared
// access key named in SPRUIT_SAS_KEY_NAME and SPRUIT_SAS_KEY.
#if PLANT_WARNINGS
Plant.Run(args);
#endif

if (args is ["decode"])
{
    byte[] wire = LiteLoop.EncodeSample();
    string azure = AzureLoop.DecodeSample(wire);
    string lite = LiteLoop.DecodeSample(wire);
    Console.WriteLine("azure: " + azure);
    Console.WriteLine("lite: " + lite);
    return azure == LiteLoop.SampleText && lite == LiteLoop.SampleText ? 0 : 1;
}

if (args is not [("azure" or "lite") and var library, var ns, var hub, var partition, var countText])
{
    Console.Error.WriteLine("usage: aot-receive decode | azure|lite NAMESPACE HUB PARTITION COUNT");
    return 2;
}

string? keyName = Environment.GetEnvironmentVariable("SPRUIT_SAS_KEY_NAME");
string? key = Environment.GetEnvironmentVariable("SPRUIT_SAS_KEY");
if (keyName is null || key is null)
{
    Console.Error.WriteLine("set SPRUIT_SAS_KEY_NAME and SPRUIT_SAS_KEY");
    return 2;
}

var target = new Target(
    ns,
    $"{hub}/ConsumerGroups/$Default/Partitions/{partition}",
    $"sb://{ns}/{hub}",
    keyName,
    key,
    int.Parse(countText, CultureInfo.InvariantCulture)
);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
await (
    library == "azure" ? AzureLoop.RunAsync(target, timeout.Token) : LiteLoop.RunAsync(target, timeout.Token)
).ConfigureAwait(false);
return 0;

// What a receive loop needs to know: the entity path to attach to, the audience its token is for,
// and how many events to take. README.md says where each
// name on the wire is documented.
internal sealed record Target(string Namespace, string Path, string Audience, string KeyName, string Key, int Count)
{
    public const string TokenType = "servicebus.windows.net:sastoken";
    public const string FilterName = "apache.org:selector-filter:string";
    public const ulong FilterCode = 0x468C00000004;
    public const string FromStart = "amqp.annotation.x-opt-offset > '-1'";
    public const string EpochName = "com.microsoft:epoch";
    public const string RuntimeMetric = "com.microsoft:enable-receiver-runtime-metric";

    // The renewal in the middle of each loop asks for a second token with a later expiry.
    public (string Token, DateTime Expires) SasToken(TimeSpan lifetime)
    {
        DateTimeOffset expires = DateTimeOffset.UtcNow + lifetime;
        string resource = Uri.EscapeDataString(Audience);
        string expiry = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        byte[] mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(resource + "\n" + expiry));
        string signature = Uri.EscapeDataString(Convert.ToBase64String(mac));
        return (
            $"SharedAccessSignature sr={resource}&sig={signature}&se={expiry}&skn={Uri.EscapeDataString(KeyName)}",
            expires.UtcDateTime
        );
    }
}
