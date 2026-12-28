using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What requests to storage get from a fetch that they share, and which moment counts for a new token.</summary>
public sealed class SharedSignInTests : IDisposable
{
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);
    private readonly RequestClock _clock = new();
    private readonly StorageMemory _hub = new();
    private readonly Listener _strategy = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _clock.Dispose();

    /// <summary>The credential's answers in their order: how long each token is good from when it is given. Null for no token.</summary>
    private (StorageSignIn SignIn, ScriptedCredential Credential) SignIn(params double?[] seconds)
    {
        ScriptedCredential credential = new(
            (call, _) =>
                seconds[call - 1] is { } good
                    ? Task.FromResult(
                        ScriptedCredential.Numbered(call, _clock.GetUtcNow() + TimeSpan.FromSeconds(good))
                    )
                    : throw new InvalidOperationException("no token")
        );
        return (new StorageSignIn(credential, _hub, _strategy, _clock), credential);
    }

    private static async Task<TokenResult> EnsureAsync(StorageSignIn signIn) =>
        await signIn.EnsureAsync(null, Cancel).WaitAsync(s_longEnough, Cancel);

    /// <summary>
    /// The pause counts from when the credential gave the token, and not from when the strategy has heard of it (ITEM-24). That holds for a token with
    /// little time left, and for one that had run out while the old one is good.
    /// </summary>
    [Theory]
    [InlineData(200)]
    [InlineData(-1)]
    public async Task EnsureAsync_StrategyTakesItsTimeToHear_ThePauseCountsFromTheAnswer(double seconds)
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(240, seconds, 3600);
        await EnsureAsync(signIn);
        _clock.Now += TimeSpan.FromSeconds(30);
        _strategy.OnEnded = () => _clock.Now += TimeSpan.FromSeconds(20);
        await EnsureAsync(signIn);
        _strategy.OnEnded = null;

        _clock.Now += TimeSpan.FromMilliseconds(9_999);
        await EnsureAsync(signIn);
        credential.Asked.Count.ShouldBe(2);
        _clock.Now += TimeSpan.FromMilliseconds(1);
        await EnsureAsync(signIn);

        credential.Asked.Count.ShouldBe(3);
    }

    /// <summary>
    /// The old token is good, and the new one has already run out. For the strategy that try was answered: the credential did give a token. The old one
    /// goes out.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_RenewalBringsATokenThatHasRunOut_WasAnsweredAndTheOldOneStays()
    {
        (StorageSignIn signIn, _) = SignIn(240, -1);
        await EnsureAsync(signIn);
        _strategy.Results.Clear();

        TokenResult result = await RenewAsync(signIn);

        (result.IsThere, signIn.Token).ShouldBe((true, "token-1"));
        _strategy.Results.ShouldBe([TryResult.Answered]);
    }

    /// <summary>
    /// The new token was good when it came, and runs out while the strategy hears of it. What counts is when it would be held: it does not take the place
    /// of the good one.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_NewTokenRunsOutWhileTheStrategyHears_TheGoodOneStays()
    {
        (StorageSignIn signIn, _) = SignIn(240, 1);
        await EnsureAsync(signIn);
        _strategy.OnEnded = () => _clock.Now += TimeSpan.FromSeconds(2);

        TokenResult result = await RenewAsync(signIn);

        (result.IsThere, result.HasRunOut, signIn.Token).ShouldBe((true, false, "token-1"));
    }

    /// <summary>
    /// Nobody uses that token, and all hear the exception, although the old one is good. If the new one had little time left, or none, the pause begins all
    /// the same.
    /// </summary>
    [Theory]
    [InlineData(-1, 2)]
    [InlineData(200, 2)]
    [InlineData(3600, 3)]
    public async Task EnsureAsync_EndedThrowsAfterAToken_OnlyThePauseIsLeftOfIt(double seconds, int calls)
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(240, seconds, 3600);
        await EnsureAsync(signIn);
        InvalidOperationException failure = new("made up");
        _strategy.OnEnded = () => throw failure;
        TokenResult result = await RenewAsync(signIn);
        (result.IsThere, result.End?.Reason, result.End?.Exception).ShouldBe(
            (false, RequestEndReason.StrategyThrew, failure)
        );
        signIn.Token.ShouldBe("token-1");
        _strategy.OnEnded = null;

        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        credential.Asked.Count.ShouldBe(calls);
    }

    /// <summary>
    /// Each token is good when it comes, and has run out when the request first looks at it. That look counts: one more fetch, and then the request goes
    /// out with what it has.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task EnsureAsync_EachTokenRunsOutOnItsWay_IsFetchedOnceMoreAndNoThirdTime(double second)
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(1, second, 3600);
        _strategy.OnEnded = () => _clock.Now += TimeSpan.FromSeconds(2);

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.HasRunOut, signIn.Token, credential.Asked.Count).ShouldBe((true, true, "token-2", 2));
        signIn.Holds(result.RunOut).ShouldBeTrue();
    }

    /// <summary>Two requests share both fetches: the one whose token had run out, and the one more.</summary>
    [Fact]
    public async Task EnsureAsync_TwoRequestsAndTwoTokensThatHadRunOut_AskTwice()
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(-1, -1, 3600);
        Task<TokenResult>? second = null;
        _strategy.OnWaitBefore = () => second ??= EnsureAsync(signIn);

        TokenResult[] results = await Task.WhenAll(EnsureAsync(signIn), second.ShouldNotBeNull());

        results.ShouldAllBe(result => result.IsThere && result.HasRunOut);
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>Whoever goes takes nothing with it, and the token counts as the hub's first one only if somebody waits for it.</summary>
    [Fact]
    public async Task EnsureAsync_TokenComesWhenNobodyWaits_IsNoFirstOne()
    {
        TaskCompletionSource<AccessToken> comes = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = new(
            (_, _) =>
            {
                isAsked.TrySetResult();
#pragma warning disable VSTHRD003 // The test ends it, on its own thread.
                return comes.Task;
#pragma warning restore VSTHRD003
            }
        );
        StorageSignIn signIn = new(credential, _hub, _strategy, _clock);
        using CancellationTokenSource stop = new();
        Task<TokenResult> fetch = signIn.EnsureAsync(null, stop.Token);
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        await stop.CancelAsync();
        (await fetch.WaitAsync(s_longEnough, Cancel)).End?.Reason.ShouldBe(RequestEndReason.Cancelled);

        comes.SetResult(ScriptedCredential.Numbered(1));

        (signIn.Token, _hub.HasHadToken).ShouldBe((null, false));
    }

    /// <summary>
    /// After a wait, only a token that has run out or was refused is not enough (decision 0107, point 6). Another request can have brought one with little
    /// time left just now.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task EnsureAsync_LittleTimeLeft_IsEnoughAfterAWait(bool isAfterWait, int calls)
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(330, 3600);
        await EnsureAsync(signIn);
        _clock.Now += TimeSpan.FromSeconds(40);

        await signIn.EnsureAsync(null, Cancel, isAfterWait).WaitAsync(s_longEnough, Cancel);

        credential.Asked.Count.ShouldBe(calls);
    }

    /// <summary>
    /// Each token has run out when it comes. The second one is refused right after it is held, since another request was quicker. A token that storage has
    /// refused never goes out, so there is one more fetch.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_SecondTokenIsRefusedBeforeTheLook_DoesNotGoOut()
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(-1, -1, 3600);
        _clock.OnTimeOfDay = () =>
        {
            if (signIn.Token is "token-2")
            {
                signIn.Refuse("token-2");
            }
        };

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.HasRunOut, signIn.Token).ShouldBe((true, false, "token-3"));
        credential.Asked.Count.ShouldBe(3);
    }

    /// <summary>A good token comes, and storage refuses it to another request before this one looks. So this one fetches the next.</summary>
    [Fact]
    public async Task EnsureAsync_GoodTokenIsRefusedBeforeTheLook_IsFetchedAgain()
    {
        (StorageSignIn signIn, ScriptedCredential credential) = SignIn(3600, 3600);
        _clock.OnTimeOfDay = () =>
        {
            if (signIn.Token is "token-1")
            {
                signIn.Refuse("token-1");
            }
        };

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.HasRunOut, signIn.Token, credential.Asked.Count).ShouldBe((true, false, "token-2", 2));
    }

    /// <summary>
    /// The thirty seconds end between two looks at the clock, while another request is about to join. So it does not join, and does not begin an attempt of
    /// its own either: the pause holds.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AttemptEndsWhileAnotherRequestJoins_BeginsNoOther()
    {
        (StorageSignIn signIn, Task<TokenResult> first, ScriptedCredential credential) = await HangingAttemptAsync();
        _clock.Now += TimeSpan.FromSeconds(29);
        // The first look is at when this request began, and the second at the attempt.
        _clock.AfterNextLook = () => _clock.AfterNextLook = () => _clock.Now += TimeSpan.FromSeconds(2);

        TokenResult next = await EnsureAsync(signIn);

        (next.IsThere, next.End).ShouldBe((true, null));
        (await first).End?.Reason.ShouldBe(RequestEndReason.NotNeeded);
        credential.Asked.Count.ShouldBeLessThanOrEqualTo(2);
    }

    /// <summary>
    /// The thirty seconds of an attempt are over, and its timer is late. The next request sees that, so it goes on with the old token and does not begin
    /// an attempt of its own: the pause holds.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AttemptIsOverAndItsTimerIsLate_BeginsNoOther()
    {
        (StorageSignIn signIn, Task<TokenResult> first, _) = await HangingAttemptAsync();
        _clock.Now += TimeSpan.FromSeconds(31);

        TokenResult next = await EnsureAsync(signIn);

        // No fetch was needed for it, so none has ended for it either.
        (next.IsThere, next.End).ShouldBe((true, null));
        (await first).End?.Reason.ShouldBe(RequestEndReason.NotNeeded);
    }

    /// <summary>The old token is good for three and a half minutes, and an attempt to renew it is under way that never ends.</summary>
    private async Task<(
        StorageSignIn SignIn,
        Task<TokenResult> Attempt,
        ScriptedCredential Credential
    )> HangingAttemptAsync()
    {
        TaskCompletionSource<AccessToken> never = new();
        ScriptedCredential credential = new(
            (call, _) =>
#pragma warning disable VSTHRD003 // No work stands behind it.
                call == 1
                    ? Task.FromResult(ScriptedCredential.Numbered(call, _clock.GetUtcNow() + TimeSpan.FromSeconds(240)))
                    : never.Task
#pragma warning restore VSTHRD003
        );
        StorageSignIn signIn = new(credential, _hub, _strategy, _clock);
        await EnsureAsync(signIn);
        _clock.Now += TimeSpan.FromSeconds(30);
        return (signIn, EnsureAsync(signIn), credential);
    }

    /// <summary>After the pause that the first short token has brought.</summary>
    private async Task<TokenResult> RenewAsync(StorageSignIn signIn)
    {
        _clock.Now += TimeSpan.FromSeconds(30);
        return await EnsureAsync(signIn);
    }

    /// <summary>Lets every try go at once, and notes what came of it.</summary>
    private sealed class Listener : IRetryStrategy
    {
        public Action? OnWaitBefore { get; set; }

        public Action? OnEnded { get; set; }

        public List<TryResult> Results { get; } = [];

        public TimeSpan? WaitBefore(RetryContext next)
        {
            OnWaitBefore?.Invoke();
            return TimeSpan.Zero;
        }

        public void Ended(RetryContext what, TryResult result)
        {
            Results.Add(result);
            OnEnded?.Invoke();
        }
    }
}
