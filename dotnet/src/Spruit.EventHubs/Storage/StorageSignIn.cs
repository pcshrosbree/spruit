using System.Runtime.InteropServices;
using Azure.Core;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tokens;

namespace Spruit.EventHubs.Storage;

/// <summary>What came of making sure that there is a token.</summary>
/// <param name="IsThere">There is one that can be used.</param>
/// <param name="End">How the fetch ended. Null if none was needed.</param>
/// <param name="Fault">Why the fetch brought none, if the credential was not the reason.</param>
/// <param name="HasRunOut">The token had run out when it came, also the second time. It is sent all the same.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TokenResult(
    bool IsThere,
    RequestEnd? End = null,
    AnswerFault? Fault = null,
    bool HasRunOut = false
);

/// <summary>The sign-in to storage: the tokens for it, and the one with which tries go out.</summary>
internal sealed class StorageSignIn
{
    /// <inheritdoc cref="HeldToken.LeastLeft"/>
    public static readonly TimeSpan LeastLeft = HeldToken.LeastLeft;

    private const string Scope = "https://storage.azure.com/.default";

    private readonly CredentialCalls _calls;
    private readonly HeldToken _held;
    private readonly TokenSource _source;

    /// <param name="credential">The program's. It stays the program's.</param>
    /// <param name="hub">Is told when a token has come.</param>
    /// <param name="strategy">Is asked before each fetch, but not about a token in the middle of a try.</param>
    /// <param name="clock">Tells the time of day, by which a token ends.</param>
    public StorageSignIn(TokenCredential credential, StorageMemory hub, IRetryStrategy strategy, TimeProvider clock)
    {
        _calls = new CredentialCalls(credential, Scope, hub);
        _held = new HeldToken(clock);
        _source = new TokenSource(_calls, _held, hub, strategy, clock);
    }

    /// <inheritdoc cref="HeldToken.IsFresh"/>
    public bool IsFresh => _held.IsFresh;

    /// <inheritdoc cref="HeldToken.IsValid"/>
    public bool IsValid => _held.IsValid;

    /// <inheritdoc cref="HeldToken.CameRunOut"/>
    public bool CameRunOut => _held.CameRunOut;

    /// <inheritdoc cref="HeldToken.Token"/>
    public string? Token => _held.Token;

    /// <inheritdoc cref="TokenSource.EnsureAsync"/>
    public async Task<TokenResult> EnsureAsync(TimeSpan? left, CancellationToken stop)
    {
        TokenFetch fetch = await _source.EnsureAsync(left, stop).ConfigureAwait(false);
        return new TokenResult(
            fetch.IsThere,
            fetch.End,
            fetch.LacksMemory ? AnswerFault.NoMemory : null,
            fetch.HasRunOut
        );
    }

    /// <inheritdoc cref="HeldToken.Refuse"/>
    public void Refuse(string token) => _held.Refuse(token);

    /// <inheritdoc cref="CredentialCalls.AskAsync"/>
    public Task<AccessToken> AskAsync(TokenRequestContext? demand, CancellationToken stop) =>
        _calls.AskAsync(demand, stop);
}

/// <summary>
/// The credential that the library sees, for one try. The library keeps the tokens of a client and shares them between its requests. So each
/// try has a client of its own: a token that storage demands in the middle of a try belongs to that one alone (decision 0093, point 2).
/// </summary>
/// <param name="current">The try.</param>
/// <param name="token">The token that Spruit has fetched before.</param>
/// <param name="signIn">Asks the program's credential if storage demands another one.</param>
internal sealed class TryCredential(StorageTry current, string token, StorageSignIn signIn) : TokenCredential
{
    private int _calls;

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">Nobody has demanded a further token, or the credential has given an empty one.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the token any more.</exception>
    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken
    )
    {
        if (++_calls == 1)
        {
            // Spruit alone looks at when it ends. Otherwise the library would renew it by itself.
            return new AccessToken(token, DateTimeOffset.MaxValue);
        }
        if (_calls > 2 || !current.AsksForToken())
        {
            throw new InvalidOperationException("Storage has demanded no further token.");
        }
        try
        {
            AccessToken demanded = await signIn.AskAsync(requestContext, cancellationToken).ConfigureAwait(false);
            current.HasNewToken();
            return new AccessToken(demanded.Token, DateTimeOffset.MaxValue);
        }
#pragma warning disable CA1031 // The program's credential runs here. Its exception can hold a secret, so the library gets another one.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The library takes no notice of what it gets, so the try has to keep that there is no token.
            current.LacksToken(exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("No token has come.");
    }
}
