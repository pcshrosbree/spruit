using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;

namespace Spruit.Spikes.Amqp;

// A token for the CBS put-token request, in the form both libraries send it: the token text and
// the CBS token type.
internal sealed record SpikeToken(string Value, string Type, DateTimeOffset ExpiresAt);

internal interface ITokenSource
{
    string Kind { get; }

    Task<SpikeToken> GetAsync(string audience, CancellationToken cancellationToken);
}

// A shared access signature made from a key, for the audience, valid for a set lifetime. The key
// is held only to sign; it is never printed.
internal sealed class SasTokenSource(string keyName, string key, TimeSpan lifetime, TimeProvider time) : ITokenSource
{
    public const string TokenType = "servicebus.windows.net:sastoken";

    public string Kind => "sas";

    public Task<SpikeToken> GetAsync(string audience, CancellationToken cancellationToken) =>
        Task.FromResult(Create(audience));

    public SpikeToken Create(string audience)
    {
        DateTimeOffset expires = time.GetUtcNow() + lifetime;
        string se = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string sr = WebUtility.UrlEncode(audience);
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(sr + "\n" + se));
        string value =
            "SharedAccessSignature sr="
            + sr
            + "&sig="
            + WebUtility.UrlEncode(Convert.ToBase64String(signature))
            + "&se="
            + se
            + "&skn="
            + WebUtility.UrlEncode(keyName);
        return new SpikeToken(
            value,
            TokenType,
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(se, CultureInfo.InvariantCulture))
        );
    }
}

// A Microsoft Entra ID token for Event Hubs.
internal sealed class EntraTokenSource(TokenCredential credential) : ITokenSource
{
    private static readonly string[] s_scopes = ["https://eventhubs.azure.net/.default"];

    public string Kind => "entra";

    public async Task<SpikeToken> GetAsync(string audience, CancellationToken cancellationToken)
    {
        AccessToken token = await credential
            .GetTokenAsync(new TokenRequestContext(s_scopes), cancellationToken)
            .ConfigureAwait(false);
        return new SpikeToken(token.Token, "jwt", token.ExpiresOn);
    }
}
