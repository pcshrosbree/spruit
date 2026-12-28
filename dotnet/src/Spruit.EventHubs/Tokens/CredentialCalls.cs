using Azure.Core;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Tokens;

/// <summary>
/// The one place that calls the program's credential (decision 0118, point 1). A layer that makes faults is a credential around the
/// program's: it is asked for a scope, and so knows what the token is for.
/// </summary>
/// <param name="credential">The program's. It stays the program's.</param>
/// <param name="scope">What the tokens are for.</param>
/// <param name="hub">Is told when a token has come.</param>
internal sealed class CredentialCalls(TokenCredential credential, string scope, StorageMemory hub)
{
    /// <summary>Asks the program's credential, once.</summary>
    /// <param name="demand">What the service has demanded in the middle of a try. Null before a try.</param>
    /// <param name="stop">Ends the wait at once, and asks the credential to stop.</param>
    /// <exception cref="InvalidOperationException">The credential has given an empty token.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the token any more.</exception>
    public async Task<AccessToken> AskAsync(TokenRequestContext? demand, CancellationToken stop)
    {
        TokenRequestContext context = new(
            // The credential can keep it and change it, so each call gets its own.
            [scope],
            claims: demand?.Claims,
            tenantId: demand?.TenantId,
            isCaeEnabled: true
        );
        // The credential is the program's code, and can block its thread before it first waits. Then nobody would hear the limit or a
        // cancellation if it ran here. If nobody waits any more before a thread is free, it is not asked at all.
        Task<AccessToken> call = Task.Run(
            async () => await credential.GetTokenAsync(context, stop).ConfigureAwait(false),
            stop
        );
        // The call can go on after nobody waits for it any more. If it fails then, .NET would tell the whole program of an exception that
        // nobody has looked at.
        _ = call.ContinueWith(
            static late => late.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        AccessToken token = await call.WaitAsync(stop).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token.Token))
        {
            throw new InvalidOperationException("The credential has given an empty token.");
        }
        hub.TokenCame();
        return token;
    }
}
