using System.Runtime.InteropServices;
using Azure.Core;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Tokens;

/// <summary>What came of making sure that there is a token.</summary>
/// <param name="IsThere">There is one that can be used.</param>
/// <param name="End">How the fetch ended. Null if none was needed.</param>
/// <param name="LacksMemory">The fetch brought none because there was not enough memory. The credential was not the reason.</param>
/// <param name="HasRunOut">The token had run out when it came, also the second time. It is sent all the same.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TokenFetch(
    bool IsThere,
    RequestEnd? End = null,
    bool LacksMemory = false,
    bool HasRunOut = false
);

/// <summary>Fetches the tokens for one service when they are due, with all tries.</summary>
/// <param name="calls">Calls the program's credential.</param>
/// <param name="held">Keeps the token.</param>
/// <param name="hub">What the hub remembers of the service.</param>
/// <param name="strategy">Is asked before each fetch, but not about a token in the middle of a try.</param>
/// <param name="clock">The clock.</param>
internal sealed class TokenSource(
    CredentialCalls calls,
    HeldToken held,
    StorageMemory hub,
    IRetryStrategy strategy,
    TimeProvider clock
)
{
    /// <summary>
    /// Fetches a token, if there is none with enough time left. While the old one is valid, the fetch must not stop a read: Spruit asks once,
    /// not for long, and not again soon after a failure (decision 0107). If that brings no token that can be used, the old one stays. The task does not fail.
    /// </summary>
    /// <param name="left">The time that is left for it. Null for no limit.</param>
    /// <param name="stop">Gives the fetch up.</param>
    public async Task<TokenFetch> EnsureAsync(TimeSpan? left, CancellationToken stop)
    {
        if (held.IsEnough)
        {
            return new TokenFetch(IsThere: true);
        }
        long began = clock.GetTimestamp();
        TokenFetch result = await FetchAsync(left, stop).ConfigureAwait(false);
        if (result is { IsThere: false, End.Reason: RequestEndReason.NotNeeded })
        {
            // The old one has run out or was refused before the attempt was over. So the new one is needed, and this fetch is like any other.
            result = await FetchAsync(Rest(left, began), stop).ConfigureAwait(false);
        }
        if (result is { IsThere: true, End.Reason: RequestEndReason.Answered } && !held.IsValid)
        {
            // It had run out already when it came. After one more fetch, the service decides: this machine's clock can be wrong (ITEM-24).
            result = await FetchAsync(Rest(left, began), stop).ConfigureAwait(false);
            return result with { HasRunOut = result.IsThere && !held.IsValid };
        }
        return result;
    }

    /// <summary>What is left of this time now. Null for no limit.</summary>
    private TimeSpan? Rest(TimeSpan? all, long began) =>
        all is { } limit ? TimeSpan.FromTicks(limit.Ticks - clock.GetElapsedTime(began).Ticks) : null;

    private async Task<TokenFetch> FetchAsync(TimeSpan? left, CancellationToken stop)
    {
        // This goes before the look at the old token. If that is refused in between, the look finds none, and the fetch is needed anyway.
        long refusals = held.Refusals;
        RequestRun<TokenAnswer> run = new(
            RequestKind.GetToken,
            new TokenWork(calls),
            strategy,
            hub,
            left,
            clock,
            stop,
            optionalFor: held.Left,
            isOptional: () => held.Refusals == refusals
        );
        await run.RunAsync().ConfigureAwait(false);
        RequestResult<TokenAnswer> result = run.Take();
        RequestEnd end = result.End;
        if (result.HasAnswer(out TokenAnswer answer))
        {
            if (!answer.HasToken(out AccessToken token))
            {
                // A lack of memory ends the read, whatever token there is (decision 0107, point 8).
                return new TokenFetch(IsThere: false, end, LacksMemory: true);
            }
            held.Hold(token);
            return new TokenFetch(IsThere: true, end);
        }
        if (end.Reason is RequestEndReason.NotNeeded && end.Tries > 0)
        {
            // If the strategy has held it back, nothing went out, and it is asked again before the next try.
            held.BeginPause();
        }
        // What the strategy throws, and a cancellation, end the read, whatever token there is.
        bool goesOn = end.Reason is not (RequestEndReason.StrategyThrew or RequestEndReason.Cancelled);
        return new TokenFetch(goesOn && held.IsValid, end);
    }

    /// <summary>What a call of the credential has brought. It is no record, since a record shows what it holds to whoever prints it.</summary>
    /// <param name="token">The token. Null if there was not enough memory for it.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly struct TokenAnswer(AccessToken? token)
    {
        public bool HasToken(out AccessToken held)
        {
            held = token.GetValueOrDefault();
            return token.HasValue;
        }
    }

    /// <summary>One call of the credential as a try. An exception says that there is no token, and nothing else of it goes on.</summary>
    private sealed class TokenWork(CredentialCalls calls) : IRequestWork<TokenAnswer>
    {
        /// <inheritdoc/>
        public bool HasToken => true;

        /// <inheritdoc/>
        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        /// <inheritdoc/>
        public async Task<TryAnswer<TokenAnswer>> SendAsync(ISilence silence, CancellationToken stop)
        {
            try
            {
                AccessToken token = await calls.AskAsync(null, stop).ConfigureAwait(false);
                return new TryAnswer<TokenAnswer>(new TryOutcome(null), new TokenAnswer(token));
            }
#pragma warning disable CA1031 // The program's credential runs here. Its exception can hold a secret, so it goes no further.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                return LackOfMemory.IsIn(exception)
                    ? new TryAnswer<TokenAnswer>(new TryOutcome(null), new TokenAnswer(token: null))
                    : new TryAnswer<TokenAnswer>(new TryOutcome(RetryFailure.NoToken));
            }
        }
    }
}
