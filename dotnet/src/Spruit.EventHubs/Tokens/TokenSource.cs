using System.Runtime.InteropServices;
using Azure.Core;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Tokens;

/// <summary>What came of making sure that there is a token.</summary>
/// <param name="IsThere">There is one that can be used.</param>
/// <param name="End">How the fetch ended for this request. Null if none was needed.</param>
/// <param name="LacksMemory">The fetch brought none because there was not enough memory. The credential was not the reason.</param>
/// <param name="RunOut">
/// The number of a token that had run out when the request looked at it, also after one more fetch. It is sent all the same. Null if the token is
/// good.
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TokenFetch(
    bool IsThere,
    RequestEnd? End = null,
    bool LacksMemory = false,
    long? RunOut = null
);

/// <summary>Fetches the tokens for one service when they are due, with all tries. Requests that need one at the same time share the fetch.</summary>
internal sealed class TokenSource
{
    private readonly HeldToken _held;
    private readonly TimeProvider _clock;
    private readonly SharedFetch<TokenAnswer> _fetch;

    /// <param name="calls">Calls the program's credential.</param>
    /// <param name="held">Keeps the token.</param>
    /// <param name="hub">What the hub remembers of the service.</param>
    /// <param name="strategy">Is asked before each fetch, but not about a token in the middle of a try.</param>
    /// <param name="clock">The clock.</param>
    public TokenSource(
        CredentialCalls calls,
        HeldToken held,
        StorageMemory hub,
        IRetryStrategy strategy,
        TimeProvider clock
    )
    {
        _held = held;
        _clock = clock;
        _fetch = new SharedFetch<TokenAnswer>(
            RequestKind.GetToken,
            new TokenWork(calls, held, hub, clock),
            strategy,
            hub,
            clock
        );
    }

    /// <summary>
    /// Fetches a token, if there is none that is enough. While the old one is valid, the fetch must not stop a read: Spruit asks once,
    /// not for long, and not again soon after a failure (decision 0107). If that brings no token that can be used, the old one stays.
    /// </summary>
    /// <param name="left">The time that is left for it. Null for no limit.</param>
    /// <param name="isAfterWait">A token that has not run out is enough, also with little time left (decision 0107, point 6).</param>
    /// <param name="cancellationToken">The program's.</param>
    public async Task<TokenFetch> EnsureAsync(TimeSpan? left, bool isAfterWait, CancellationToken cancellationToken)
    {
        long began = _clock.GetTimestamp();
        RequestEnd? end = null;
        // The token that had run out when this request got it, for which it fetches once more.
        long? runOut = null;
        // The next one, if another request has fetched it and it had run out too.
        long? next = null;
        while (true)
        {
            SharedEnd<TokenAnswer>? joined = await _fetch
                .JoinAsync(() => Need(isAfterWait, runOut, out next), () => Rest(left, began), cancellationToken)
                .ConfigureAwait(false);
            if (joined is not { } part)
            {
                return new TokenFetch(IsThere: true, end, RunOut: next);
            }
            end = new RequestEnd(part.End.Reason, part.End.Waited, part.Tries, part.LastFailure, part.End.Exception);
            (TokenState state, long held) = _held.Look();
            switch (part.End.Reason)
            {
                case RequestEndReason.Answered when !part.Answer.HasToken:
                    // A lack of memory ends the read, whatever token there is (decision 0107, point 8).
                    return new TokenFetch(IsThere: false, end, LacksMemory: true);
                case RequestEndReason.Answered or RequestEndReason.NotNeeded when state is TokenState.Valid:
                    return new TokenFetch(IsThere: true, end);
                case RequestEndReason.Answered when state is TokenState.RunOut:
                    if (runOut is not null)
                    {
                        // After one more fetch, the service decides: this machine's clock can be wrong (ITEM-24).
                        return new TokenFetch(IsThere: true, end, RunOut: held);
                    }
                    // Another request can have been quicker, and hold the next one already. So this is the number of what this request was told of.
                    runOut = part.Answer.Number;
                    break;
                case RequestEndReason.Answered or RequestEndReason.NotNeeded:
                    // The service has refused the token meanwhile, or the old one is no longer good. So a new one is needed, and no pause holds that back.
                    break;
                default:
                    // Each of these ends the read, whatever token there is.
                    return new TokenFetch(IsThere: false, end);
            }
        }
    }

    /// <summary>Whether a fetch is due. Another request can have brought a token or begun a pause just now, so this is asked under the fetch's lock.</summary>
    /// <param name="isAfterWait">A token that has not run out is enough.</param>
    /// <param name="runOut">The token that had run out, for which one more fetch is due. Null if none is.</param>
    /// <param name="next">The number of the token that goes out although it has run out. Null for none.</param>
    private FetchNeed Need(bool isAfterWait, long? runOut, out long? next)
    {
        next = null;
        if (isAfterWait || runOut is not null ? _held.IsValid : _held.IsEnough)
        {
            return FetchNeed.None;
        }
        (TokenState state, long number) = _held.Look();
        if (state is TokenState.RunOut && runOut < number)
        {
            // Another request has made the one more fetch already. What that has brought goes out, also if it has run out too.
            next = number;
            return FetchNeed.None;
        }
        return _held.IsValid ? FetchNeed.Optional : FetchNeed.ForGood;
    }

    /// <summary>What is left of this time now. Null for no limit.</summary>
    private TimeSpan? Rest(TimeSpan? all, long began) =>
        all is { } limit ? TimeSpan.FromTicks(limit.Ticks - _clock.GetElapsedTime(began).Ticks) : null;

    /// <summary>What a call of the credential has brought. It is no record, since a record shows what it holds to whoever prints it.</summary>
    /// <param name="token">The token. Null if there was not enough memory for it.</param>
    /// <param name="number">The token's number.</param>
    /// <param name="cameAt">When it came, on the clock's own count.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct TokenAnswer(AccessToken? token, long number, long cameAt)
    {
        public long Number => number;

        public bool HasToken => token.HasValue;

        public AccessToken? Token => token;

        public long CameAt => cameAt;
    }

    /// <summary>One call of the credential as a try. An exception says that there is no token, and nothing else of it goes on.</summary>
    private sealed class TokenWork(CredentialCalls calls, HeldToken held, StorageMemory hub, TimeProvider clock)
        : ISharedWork<TokenAnswer>
    {
        private long _calls;

        /// <inheritdoc/>
        public TimeSpan? OptionalFor => held.Left;

        /// <inheritdoc/>
        public void Came(TokenAnswer answer, bool isUsed, FetchedFor whom)
        {
            if (answer.Token is not { } token)
            {
                return;
            }
            // Whoever can see the token has to find that there was one.
            hub.TokenCame();
            if (isUsed)
            {
                held.Hold(token, answer.Number, answer.CameAt);
            }
            else
            {
                held.PassOver(token, answer.CameAt);
            }
        }

        /// <inheritdoc/>
        public void FailedToRenew() => held.BeginPause();

        /// <inheritdoc/>
        public void Over(Exception? exception, FetchedFor whom) { }

        /// <inheritdoc/>
        public async Task<TryAnswer<TokenAnswer>> SendAsync(CancellationToken stop)
        {
            long number = Interlocked.Increment(ref _calls);
            try
            {
                AccessToken token = await calls.AskAsync(null, stop).ConfigureAwait(false);
                return new TryAnswer<TokenAnswer>(
                    new TryOutcome(null),
                    new TokenAnswer(token, number, clock.GetTimestamp())
                );
            }
#pragma warning disable CA1031 // The program's credential runs here. Its exception can hold a secret, so it goes no further.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return LackOfMemory.IsIn(exception)
                    ? new TryAnswer<TokenAnswer>(
                        new TryOutcome(null),
                        new TokenAnswer(token: null, number, clock.GetTimestamp())
                    )
                    : new TryAnswer<TokenAnswer>(new TryOutcome(RetryFailure.NoToken));
            }
        }
    }
}
