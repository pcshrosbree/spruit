using System.Runtime.InteropServices;
using Azure.Core;
using Spruit.EventHubs.Retries;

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

/// <summary>Gets the tokens for storage from the program's credential, and holds the one with which tries go out.</summary>
/// <param name="credential">The program's. It stays the program's.</param>
/// <param name="hub">Is told when a token has come.</param>
/// <param name="strategy">Is asked before each fetch, but not about a token in the middle of a try.</param>
/// <param name="clock">Tells the time of day, by which a token ends.</param>
internal sealed class StorageSignIn(
    TokenCredential credential,
    StorageMemory hub,
    IRetryStrategy strategy,
    TimeProvider clock
)
{
    /// <summary>With less time than this left, Spruit fetches a new token before the next try.</summary>
    public static readonly TimeSpan LeastLeft = TimeSpan.FromMinutes(5);

    private const string Scope = "https://storage.azure.com/.default";

    /// <summary>After an attempt that brought no better token, the next one begins no sooner than this (decision 0107, points 4 and 5).</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private AccessToken? _held;

    /// <summary>Storage has refused the token that is held.</summary>
    private bool _isRefused;

    /// <summary>The token that is held had already run out when it came.</summary>
    private bool _cameRunOut;

    /// <summary>How often storage has refused the token that was held.</summary>
    private long _refusals;

    /// <summary>When the present pause began, on the clock's own count. Null if there is none.</summary>
    private long? _pausesFrom;

    /// <summary>There is a token with enough time left.</summary>
    public bool IsFresh => Left >= LeastLeft;

    /// <summary>There is a token. It has not run out, and storage has not refused it.</summary>
    public bool IsValid => Left > TimeSpan.Zero;

    /// <summary>The token had already run out when it came, and storage has not refused it.</summary>
    public bool CameRunOut
    {
        get
        {
            lock (_gate)
            {
                return _cameRunOut && !_isRefused;
            }
        }
    }

    /// <summary>The last token, also if storage has refused it. Null if none has come yet.</summary>
    public string? Token
    {
        get
        {
            lock (_gate)
            {
                return _held?.Token;
            }
        }
    }

    /// <summary>The time until the token runs out. Null if there is none, or storage has refused it.</summary>
    private TimeSpan? Left
    {
        get
        {
            lock (_gate)
            {
                return _held is { } held && !_isRefused ? held.ExpiresOn - clock.GetUtcNow() : null;
            }
        }
    }

    /// <summary>A fetch compares this with what it was at the start: if storage has refused a token meanwhile, the fetch is needed, for good.</summary>
    private long Refusals
    {
        get
        {
            lock (_gate)
            {
                return _refusals;
            }
        }
    }

    /// <summary>No fetch is due: the token has enough time left, or it is good, and the pause after an attempt is not over.</summary>
    private bool IsEnough
    {
        get
        {
            // Another request can bring a token or begin a pause meanwhile. Both are looked at in one moment.
            lock (_gate)
            {
                bool isPausing = _pausesFrom is { } from && clock.GetElapsedTime(from) < Pause;
                return IsFresh || (IsValid && isPausing);
            }
        }
    }

    /// <summary>
    /// Fetches a token, if there is none with enough time left. While the old one is valid, the fetch must not stop a read: Spruit asks once,
    /// not for long, and not again soon after a failure (decision 0107). If that brings no token that can be used, the old one stays. The task does not fail.
    /// </summary>
    /// <param name="left">The time that is left for it. Null for no limit.</param>
    /// <param name="stop">Gives the fetch up.</param>
    public async Task<TokenResult> EnsureAsync(TimeSpan? left, CancellationToken stop)
    {
        if (IsEnough)
        {
            return new TokenResult(IsThere: true);
        }
        long began = clock.GetTimestamp();
        TokenResult result = await FetchAsync(left, stop).ConfigureAwait(false);
        if (result is { IsThere: false, End.Reason: RequestEndReason.NotNeeded })
        {
            // The old one has run out or was refused before the attempt was over. So the new one is needed, and this fetch is like any other.
            result = await FetchAsync(Rest(left, began), stop).ConfigureAwait(false);
        }
        if (result is { IsThere: true, End.Reason: RequestEndReason.Answered } && !IsValid)
        {
            // It had run out already when it came. After one more fetch, storage decides: this machine's clock can be wrong (ITEM-24).
            result = await FetchAsync(Rest(left, began), stop).ConfigureAwait(false);
            return result with { HasRunOut = result.IsThere && !IsValid };
        }
        return result;
    }

    /// <summary>What is left of this time now. Null for no limit.</summary>
    private TimeSpan? Rest(TimeSpan? all, long began) =>
        all is { } limit ? TimeSpan.FromTicks(limit.Ticks - clock.GetElapsedTime(began).Ticks) : null;

    private async Task<TokenResult> FetchAsync(TimeSpan? left, CancellationToken stop)
    {
        // This goes before the look at the old token. If that is refused in between, the look finds none, and the fetch is needed anyway.
        long refusals = Refusals;
        RequestRun<StorageAnswer<AccessToken>> run = new(
            RequestKind.GetToken,
            new TokenWork(this),
            strategy,
            hub,
            left,
            clock,
            stop,
            optionalFor: Left,
            isOptional: () => Refusals == refusals
        );
        await run.RunAsync().ConfigureAwait(false);
        RequestResult<StorageAnswer<AccessToken>> result = run.Take();
        RequestEnd end = result.End;
        if (result.HasAnswer(out StorageAnswer<AccessToken> answer))
        {
            if (!answer.HasValue(out AccessToken token))
            {
                // A lack of memory ends the read, whatever token there is (decision 0107, point 8).
                return new TokenResult(IsThere: false, end, answer.Fault);
            }
            Hold(token);
            return new TokenResult(IsThere: true, end);
        }
        if (end.Reason is RequestEndReason.NotNeeded && end.Tries > 0)
        {
            // If the strategy has held it back, nothing went out, and it is asked again before the next try.
            BeginPause();
        }
        // What the strategy throws, and a cancellation, end the read, whatever token there is.
        bool goesOn = end.Reason is not (RequestEndReason.StrategyThrew or RequestEndReason.Cancelled);
        return new TokenResult(goesOn && IsValid, end);
    }

    /// <summary>
    /// Keeps a token. One that comes with little time left is used too, but the next attempt comes only after a pause. One that has already
    /// run out never takes the place of a good one: then the attempt has brought nothing (decision 0124).
    /// </summary>
    private void Hold(AccessToken token)
    {
        lock (_gate)
        {
            bool hasRunOut = token.ExpiresOn <= clock.GetUtcNow();
            bool isTaken = !IsValid || !hasRunOut;
            if (isTaken)
            {
                _held = token;
                _isRefused = false;
                _cameRunOut = hasRunOut;
            }
            if (!isTaken || !IsFresh)
            {
                BeginPause();
            }
        }
    }

    /// <summary>
    /// Storage has refused this token, so each look finds none from now on (decision 0124). If a newer one has come meanwhile, nothing
    /// changes. The token is only marked: a try that has leave to go had its look before, and still goes out with it. Without it, that try
    /// would fail for want of a token although nobody has asked the credential.
    /// </summary>
    public void Refuse(string token)
    {
        lock (_gate)
        {
            if (!_isRefused && string.Equals(_held?.Token, token, StringComparison.Ordinal))
            {
                _isRefused = true;
                _refusals++;
            }
        }
    }

    private void BeginPause()
    {
        lock (_gate)
        {
            _pausesFrom = clock.GetTimestamp();
        }
    }

    /// <summary>Asks the program's credential, once.</summary>
    /// <param name="demand">What storage has demanded in the middle of a try. Null before a try.</param>
    /// <param name="stop">Ends the wait at once, and asks the credential to stop.</param>
    /// <exception cref="InvalidOperationException">The credential has given an empty token.</exception>
    /// <exception cref="OperationCanceledException">Nobody waits for the token any more.</exception>
    public async Task<AccessToken> AskAsync(TokenRequestContext? demand, CancellationToken stop)
    {
        TokenRequestContext context = new(
            // The credential can keep it and change it, so each call gets its own.
            [Scope],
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

    /// <summary>One call of the credential as a try. An exception says that there is no token, and nothing else of it goes on.</summary>
    private sealed class TokenWork(StorageSignIn signIn) : IRequestWork<StorageAnswer<AccessToken>>
    {
        /// <inheritdoc/>
        public bool HasToken => true;

        /// <inheritdoc/>
        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        /// <inheritdoc/>
        public async Task<TryAnswer<StorageAnswer<AccessToken>>> SendAsync(ISilence silence, CancellationToken stop)
        {
            try
            {
                AccessToken token = await signIn.AskAsync(null, stop).ConfigureAwait(false);
                return new TryAnswer<StorageAnswer<AccessToken>>(
                    new TryOutcome(null),
                    new StorageAnswer<AccessToken>(token)
                );
            }
#pragma warning disable CA1031 // The program's credential runs here. Its exception can hold a secret, so it goes no further.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return StorageFailure.IsLackOfMemory(exception)
                    ? new TryAnswer<StorageAnswer<AccessToken>>(
                        new TryOutcome(null),
                        new StorageAnswer<AccessToken>(AnswerFault.NoMemory, head: null)
                    )
                    : new TryAnswer<StorageAnswer<AccessToken>>(new TryOutcome(RetryFailure.NoToken));
            }
        }
    }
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
