using Microsoft.Azure.Amqp;

namespace Spruit.Spikes.Amqp;

// Hands one token, already obtained, to Microsoft.Azure.Amqp's CBS link, whose provider interface takes no
// cancellation token.
internal sealed class PreparedToken(SpikeToken token) : ICbsTokenProvider
{
    public Task<CbsToken> GetTokenAsync(Uri namespaceAddress, string appliesTo, string[] requiredClaims) =>
        Task.FromResult(new CbsToken(token.Value, token.Type, token.ExpiresAt.UtcDateTime));
}

// A CBS request that failed on its link rather than by a refusal: the condition, if any.
internal sealed class CbsTransportException(string? condition) : IOException("put-token failed on its link")
{
    public string? Condition { get; } = condition;
}

// Microsoft.Azure.Amqp's CBS link. A reply refusing the token comes back as an AmqpException with
// amqp:unauthorized-access; any other AmqpException is a failure of the link the request travelled on.
internal static class AzureCbs
{
    public static async Task PutAsync(
        AmqpCbsLink cbs,
        string ns,
        string audience,
        string[] claims,
        SpikeToken token,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await cbs.SendTokenAsync(
                    new PreparedToken(token),
                    new Uri("amqp://" + ns),
                    audience,
                    audience,
                    claims,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (AmqpException e) when (e.Error?.Condition.Value == "amqp:unauthorized-access")
        {
            throw new CbsRefusedException(null, e.Error.Condition.Value);
        }
        catch (AmqpException e)
        {
            throw new CbsTransportException(e.Error?.Condition.Value);
        }
    }
}
