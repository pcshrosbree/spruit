using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A credential that does what the test says, and notes what it was asked for.</summary>
/// <param name="answer">Gets the number of the call, counted from one.</param>
internal sealed class ScriptedCredential(Func<int, CancellationToken, Task<AccessToken>> answer) : TokenCredential
{
    private readonly ConcurrentQueue<TokenRequestContext> _asked = new();
    private int _calls;

    /// <summary>Gives a token that never ends: token-1, then token-2 and so on.</summary>
    public ScriptedCredential()
        : this((call, _) => Task.FromResult(Numbered(call))) { }

    public IReadOnlyList<TokenRequestContext> Asked => [.. _asked];

    public static AccessToken Numbered(int call, DateTimeOffset? expires = null) =>
        new($"token-{call}", expires ?? DateTimeOffset.MaxValue);

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Spruit must not block a thread.");

    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken
    )
    {
        _asked.Enqueue(requestContext);
        return await answer(Interlocked.Increment(ref _calls), cancellationToken);
    }
}

/// <summary>What a test asks of a sign-in, and the product does not.</summary>
internal static class SignInLooks
{
    extension(StorageSignIn signIn)
    {
        /// <summary>The text of the last token, also if storage has refused it. Null if none has come yet.</summary>
        public string? Token => signIn.ForTry?.Text;
    }
}

/// <summary>Where the token for storage comes from, how long it is used, and what happens if storage demands another one.</summary>
public sealed class StorageSignInTests
{
    private const string Scope = "https://storage.azure.com/.default";
    private const string Tenant = "00000000-0000-0000-0000-00000000002a";
    private const string Demand =
        $"WWW-Authenticate: Bearer authorization_uri=https://login.example/{Tenant}/oauth2/authorize resource_id=https://storage.azure.com\r\n";
    private static readonly Uri s_address = new("https://account.example/files");
    private static readonly DateTimeOffset s_start = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The time of day is the test's. Waits are of real time.</summary>
    private sealed class DayClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = s_start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Lets the first try go at once and allows no other. Notes what it was asked about.</summary>
    private sealed class OneTry : IRetryStrategy
    {
        public ConcurrentQueue<RequestKind> Asked { get; } = new();

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Asked.Enqueue(next.Kind);
            return next.FailedTries == 0 ? TimeSpan.Zero : null;
        }

        public void Ended(RetryContext what, TryResult result) { }
    }

    /// <summary>Notes what the time of the silence does.</summary>
    private sealed class SilenceNotes : ITryReport
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public void BeginAnew() => Seen.Enqueue("anew");

        public void StandStill() => Seen.Enqueue("still");

        public void Holds(int bytes) { }
    }

    private static StorageSignIn SignIn(
        TokenCredential credential,
        TimeProvider? clock = null,
        StorageMemory? hub = null,
        IRetryStrategy? strategy = null
    ) => new(credential, hub ?? new StorageMemory(), strategy ?? new OneTry(), clock ?? TimeProvider.System);

    private static async Task<TokenResult> EnsureAsync(StorageSignIn signIn) =>
        await signIn.EnsureAsync(null, Cancel).WaitAsync(s_longEnough, Cancel);

    [Fact]
    public async Task EnsureAsync_NoTokenYet_AsksForStorageAndTellsTheHub()
    {
        ScriptedCredential credential = new();
        StorageMemory hub = new();
        OneTry strategy = new();
        StorageSignIn signIn = SignIn(credential, hub: hub, strategy: strategy);
        (signIn.IsFresh, signIn.IsValid, signIn.Token).ShouldBe((false, false, null));

        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        TokenRequestContext asked = credential.Asked.ShouldHaveSingleItem();
        asked.Scopes.ShouldBe([Scope]);
        (asked.Claims, asked.TenantId, asked.IsCaeEnabled).ShouldBe((null, null, true));
        (signIn.IsFresh, signIn.IsValid, signIn.Token).ShouldBe((true, true, "token-1"));
        hub.HasHadToken.ShouldBeTrue();
        strategy.Asked.ShouldBe([RequestKind.GetToken]);
    }

    /// <summary>With exactly five minutes left, the token is still good enough.</summary>
    [Theory]
    [InlineData(55 * 60, 1)]
    [InlineData((55 * 60) + 1, 2)]
    public async Task EnsureAsync_LessThanFiveMinutesLeft_FetchesANewOne(int seconds, int calls)
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);

        clock.Now += TimeSpan.FromSeconds(seconds);
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        credential.Asked.Count.ShouldBe(calls);
        signIn.Token.ShouldBe($"token-{calls}");
    }

    [Theory]
    [InlineData(59, true)]
    [InlineData(60, false)]
    public async Task EnsureAsync_NoNewOneComes_TheOldOneIsGoodUntilItRunsOut(int minutes, bool isThere)
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) =>
                call == 1
                    ? Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(1)))
                    : Task.FromException<AccessToken>(new InvalidOperationException())
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);

        clock.Now += TimeSpan.FromMinutes(minutes);
        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.End?.LastFailure).ShouldBe((isThere, RetryFailure.NoToken));
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>It is used all the same, and the next attempt comes 30 seconds later (decision 0107, point 5).</summary>
    [Fact]
    public async Task EnsureAsync_CredentialGivesOneWithLittleTimeLeft_IsAskedAgainAfterAPause()
    {
        using RequestClock clock = new();
        ScriptedCredential credential = new(
            (call, _) =>
                Task.FromResult(ScriptedCredential.Numbered(call, clock.GetUtcNow().AddMinutes(call == 3 ? 60 : 4)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        await ShouldAskAgainOnlyAfterThePauseAsync(signIn, clock, credential, calls: 1);
        signIn.Token.ShouldBe("token-2");
        await ShouldAskAgainOnlyAfterThePauseAsync(signIn, clock, credential, calls: 2);

        // The third has enough time left. So it is used until it has less than five minutes.
        clock.Now += TimeSpan.FromMinutes(56);
        await EnsureAsync(signIn);
        credential.Asked.Count.ShouldBe(4);
    }

    /// <summary>The pause holds only as long as there is a good token.</summary>
    [Fact]
    public async Task EnsureAsync_TokenRunsOutInThePause_IsFollowedByAnotherAtOnce()
    {
        using RequestClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.GetUtcNow().AddSeconds(10)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        clock.Now += TimeSpan.FromSeconds(10);

        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        signIn.Token.ShouldBe("token-2");
    }

    /// <summary>
    /// The new token has already run out when it comes, and the old one is still good. So the old one stays, and the attempt has brought
    /// nothing (decision 0124).
    /// </summary>
    [Fact]
    public async Task EnsureAsync_NewTokenHasRunOutAndTheOldOneHasNot_TheOldOneStays()
    {
        using RequestClock clock = new();
        ScriptedCredential? credential = null;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.GetUtcNow())),
            made => credential = made
        );

        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        signIn.Token.ShouldBe("token-1");
        await ShouldAskAgainOnlyAfterThePauseAsync(signIn, clock, credential.ShouldNotBeNull(), calls: 2);
        signIn.Token.ShouldBe("token-1");
    }

    /// <summary>
    /// The time of day is set back while the credential is asked. So the old token has more than five minutes left again, and then a token comes that
    /// has run out. The attempt has brought nothing, so the pause begins, also if nobody needs another token at that moment.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_NewTokenHasRunOutAndTheOldOneIsFreshAgain_IsFollowedByAPause()
    {
        using RequestClock clock = new();
        ScriptedCredential? credential = null;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, _) =>
            {
                clock.SetAnewBy = TimeSpan.FromSeconds(-62);
                return Task.FromResult(ScriptedCredential.Numbered(call, DateTimeOffset.MinValue));
            },
            made => credential = made
        );

        await EnsureAsync(signIn);

        (signIn.Token, signIn.IsFresh).ShouldBe(("token-1", true));
        await ShouldAskAgainOnlyAfterThePauseAsync(signIn, clock, credential.ShouldNotBeNull(), calls: 2);
    }

    /// <summary>A token that storage has refused is none that is still good. So it keeps no other one away, however long it would last.</summary>
    [Fact]
    public async Task EnsureAsync_OldTokenIsRefusedAndTheNewOneHasRunOut_TheNewOneIsTaken()
    {
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, call == 1 ? null : DateTimeOffset.MinValue))
        );
        StorageSignIn signIn = SignIn(credential);
        await EnsureAsync(signIn);
        signIn.Refuse(1);

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.HasRunOut, signIn.Token).ShouldBe((true, true, "token-3"));
    }

    private static async Task ShouldAskAgainOnlyAfterThePauseAsync(
        StorageSignIn signIn,
        RequestClock clock,
        ScriptedCredential credential,
        int calls
    )
    {
        clock.Now += TimeSpan.FromMilliseconds(29_999);
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();
        credential.Asked.Count.ShouldBe(calls);

        clock.Now += TimeSpan.FromMilliseconds(1);
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();
        credential.Asked.Count.ShouldBe(calls + 1);
    }

    /// <summary>The pause is counted on the clock's own count. The time of day can jump, and the token is good all the while.</summary>
    [Theory]
    [InlineData(29, 60, 1)]
    [InlineData(30, -60, 2)]
    public async Task EnsureAsync_TimeOfDayIsSetAnewInThePause_ThePauseStays(int seconds, int setAnewBy, int calls)
    {
        using RequestClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.GetUtcNow().AddMinutes(3)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);

        clock.Now += TimeSpan.FromSeconds(seconds);
        clock.SetAnewBy = TimeSpan.FromSeconds(setAnewBy);
        await EnsureAsync(signIn);

        credential.Asked.Count.ShouldBe(calls);
    }

    /// <summary>It has come with enough time left. So there is no pause, however soon that ends.</summary>
    [Fact]
    public async Task EnsureAsync_TokenWithEnoughTimeForOneSecond_IsFollowedByAnotherAtOnce()
    {
        using RequestClock clock = new();
        ScriptedCredential credential = new(
            (call, _) =>
                Task.FromResult(
                    ScriptedCredential.Numbered(
                        call,
                        clock.GetUtcNow() + StorageSignIn.LeastLeft + TimeSpan.FromSeconds(1)
                    )
                )
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        clock.Now += TimeSpan.FromSeconds(2);

        await EnsureAsync(signIn);

        signIn.Token.ShouldBe("token-2");
    }

    /// <summary>Holds a token that is good for an hour, 56 minutes later. What the credential does next is the test's.</summary>
    private static async Task<StorageSignIn> WithFourMinutesLeftAsync(
        RequestClock clock,
        IRetryStrategy strategy,
        Func<int, CancellationToken, Task<AccessToken>> next,
        Action<ScriptedCredential>? take = null
    )
    {
        ScriptedCredential credential = new(
            (call, stop) =>
                call == 1
                    ? Task.FromResult(ScriptedCredential.Numbered(call, clock.GetUtcNow().AddHours(1)))
                    : next(call, stop)
        );
        StorageSignIn signIn = SignIn(credential, clock, strategy: strategy);
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();
        clock.Now += TimeSpan.FromMinutes(56);
        clock.ForgetWaits();
        take?.Invoke(credential);
        return signIn;
    }

    /// <summary>The credential is the program's code and can block its thread. The request goes on with the old token all the same.</summary>
    [Fact]
    public async Task EnsureAsync_CredentialThatBlocksItsThread_HoldsNobodyUpForLong()
    {
        using RequestClock clock = new();
        using ManualResetEventSlim goOn = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, _) =>
            {
                isAsked.TrySetResult();
                goOn.Wait(s_longEnough, CancellationToken.None);
                return Task.FromResult(ScriptedCredential.Numbered(call));
            },
            taken => credential = taken
        );
        try
        {
            Task<TokenResult> fetch = signIn.EnsureAsync(null, Cancel);
            (await clock.WaitsAnewAsync(fetch)).ShouldBeTrue();
            await isAsked.Task.WaitAsync(s_longEnough, Cancel);
            clock.Now += TimeSpan.FromSeconds(30);
            clock.Fire();

            TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);

            goOn.IsSet.ShouldBeFalse();
            (result.IsThere, result.End?.Reason).ShouldBe((true, RequestEndReason.NotNeeded));
            signIn.Token.ShouldBe("token-1");
        }
        finally
        {
            goOn.Set();
        }
        // The attempt has brought nothing. So the next one comes after a pause.
        int calls = credential.Asked.Count;
        await ShouldAskAgainOnlyAfterThePauseAsync(signIn, clock, credential, calls);
    }

    /// <summary>With no more than 30 seconds, an attempt could use up all that is left.</summary>
    [Theory]
    [InlineData(30_000, 1)]
    [InlineData(30_001, 2)]
    public async Task EnsureAsync_RequestWithLittleTimeLeft_UsesTheOldTokenAtOnce(int milliseconds, int calls)
    {
        using RequestClock clock = new();
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call)),
            taken => credential = taken
        );

        TokenResult result = await signIn
            .EnsureAsync(TimeSpan.FromMilliseconds(milliseconds), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        result.IsThere.ShouldBeTrue();
        credential.Asked.Count.ShouldBe(calls);
    }

    /// <summary>There is no old token that would do.</summary>
    [Fact]
    public async Task EnsureAsync_LittleTimeLeftAndNoToken_AsksAllTheSame()
    {
        StorageSignIn signIn = SignIn(new ScriptedCredential());

        await signIn.EnsureAsync(TimeSpan.FromSeconds(20), Cancel).WaitAsync(s_longEnough, Cancel);

        signIn.Token.ShouldBe("token-1");
    }

    /// <summary>What a strategy does with the second fetch of a token, and with all later ones.</summary>
    private sealed class Later(Func<TimeSpan?> wait) : IRetryStrategy
    {
        public int Asked { get; private set; }

        /// <summary>Of the last question.</summary>
        public TimeSpan? TimeLeft { get; private set; }

        public Action? InEnded { get; init; }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            TimeLeft = next.TimeLeft;
            return ++Asked == 1 ? TimeSpan.Zero : wait();
        }

        public void Ended(RetryContext what, TryResult result)
        {
            if (Asked > 1)
            {
                InEnded?.Invoke();
            }
        }
    }

    /// <summary>Nothing has gone out. So there is no pause, and the strategy is asked again before the next try.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task EnsureAsync_StrategyHoldsTheRenewalBack_TheOldTokenIsUsedAndTheStrategyAskedAgain(int? seconds)
    {
        using RequestClock clock = new();
        Later strategy = new(() => seconds is { } wait ? TimeSpan.FromSeconds(wait) : null);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            strategy,
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call)),
            taken => credential = taken
        );

        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();
        (await EnsureAsync(signIn)).IsThere.ShouldBeTrue();

        strategy.Asked.ShouldBe(3);
        credential.Asked.Count.ShouldBe(1);
        signIn.Token.ShouldBe("token-1");
    }

    /// <summary>It shows a mistake in the program's code (decision 0107, point 7).</summary>
    [Fact]
    public async Task EnsureAsync_StrategyThrows_TheOldTokenHidesNothing()
    {
        using RequestClock clock = new();
        InvalidOperationException mistake = new();
        StorageSignIn signIn = await WithFourMinutesLeftAsync(clock, new Later(() => throw mistake), (call, _) =>
            Task.FromResult(ScriptedCredential.Numbered(call))
        );

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.End?.Exception).ShouldBe((false, mistake));
    }

    [Fact]
    public async Task EnsureAsync_LackOfMemoryAtARenewal_TheOldTokenHidesNothing()
    {
        using RequestClock clock = new();
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        StorageSignIn signIn = await WithFourMinutesLeftAsync(clock, new OneTry(), (_, _) =>
            throw new OutOfMemoryException()
        );
#pragma warning restore CA2201, MA0012

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.Fault).ShouldBe((false, AnswerFault.NoMemory));
    }

    /// <summary>Nobody waits any more. That is no attempt that brought nothing.</summary>
    [Fact]
    public async Task EnsureAsync_CancelledRenewal_BeginsNoPause()
    {
        using RequestClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new Later(() => TimeSpan.Zero),
            (call, given) =>
            {
                isAsked.TrySetResult();
                return call == 2
                    ? new TaskCompletionSource<AccessToken>().Task.WaitAsync(given)
                    : Task.FromResult(ScriptedCredential.Numbered(call));
            },
            taken => credential = taken
        );
        Task<TokenResult> fetch = signIn.EnsureAsync(null, stop.Token);
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        await stop.CancelAsync();
        (await fetch.WaitAsync(s_longEnough, Cancel)).IsThere.ShouldBeFalse();
        int calls = credential.Asked.Count;

        await EnsureAsync(signIn);

        credential.Asked.Count.ShouldBe(calls + 1);
    }

    /// <summary>
    /// Storage refuses the old token while a new one is being fetched early. Now the new one is needed. So the fetch is not cut off after 30
    /// seconds, and the credential is asked only once (ITEM-24).
    /// </summary>
    [Fact]
    public async Task EnsureAsync_OldTokenIsRefusedDuringTheAttempt_TheAttemptGoesOn()
    {
        using RequestClock clock = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AccessToken> comes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, given) =>
            {
                isAsked.TrySetResult();
                return call == 2 ? comes.Task.WaitAsync(given) : Task.FromResult(ScriptedCredential.Numbered(call));
            },
            taken => credential = taken
        );
        Task<TokenResult> fetch = signIn.EnsureAsync(TimeSpan.FromMinutes(5), Cancel);
        (await clock.WaitsAnewAsync(fetch)).ShouldBeTrue();
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        clock.Now += TimeSpan.FromSeconds(10);
        signIn.Refuse(1);
        clock.Now += TimeSpan.FromSeconds(20);
        clock.Fire();
        (await clock.WaitsAnewAsync(fetch)).ShouldBeTrue();

        clock.Now += TimeSpan.FromSeconds(5);
        comes.SetResult(ScriptedCredential.Numbered(2));

        TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);
        (result.IsThere, result.End?.Reason, signIn.Token).ShouldBe((true, RequestEndReason.Answered, "token-2"));
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>
    /// The old token has twenty seconds left when the attempt begins, and nobody refuses it. It runs out, so the attempt goes on beyond the 30
    /// seconds (decision 0107, point 4).
    /// </summary>
    [Fact]
    public async Task EnsureAsync_OldTokenRunsOutDuringTheAttempt_TheAttemptGoesOn()
    {
        using RequestClock clock = new();
        TaskCompletionSource<AccessToken> comes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, given) =>
                call == 2 ? comes.Task.WaitAsync(given) : Task.FromResult(ScriptedCredential.Numbered(call)),
            taken => credential = taken
        );
        clock.Now += TimeSpan.FromSeconds(220);
        TimeSpan limit = TimeSpan.FromMinutes(5);
        TimeSpan until = clock.Now + limit;
        Task<TokenResult> fetch = signIn.EnsureAsync(limit, Cancel);
        (await clock.WaitsAnewAsync(fetch)).ShouldBeTrue();
        clock.Due.ShouldBe(until);

        clock.Now += TimeSpan.FromSeconds(35);
        signIn.IsValid.ShouldBeFalse();
        comes.SetResult(ScriptedCredential.Numbered(2));

        TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);
        (result.IsThere, result.End?.Reason, signIn.Token).ShouldBe((true, RequestEndReason.Answered, "token-2"));
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>
    /// The old token was refused during the attempt, and then another request comes. It joins the fetch that is under way, and does not bring the
    /// thirty seconds back. The credential is asked once for both (decision 0093, point 1).
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AnotherRequestJoinsAfterTheRefusal_TheAttemptStillGoesOn()
    {
        using RequestClock clock = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AccessToken> comes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = null!;
        StorageSignIn signIn = await WithFourMinutesLeftAsync(
            clock,
            new OneTry(),
            (call, given) =>
            {
                isAsked.TrySetResult();
                return call == 2 ? comes.Task.WaitAsync(given) : Task.FromResult(ScriptedCredential.Numbered(call));
            },
            taken => credential = taken
        );
        Task<TokenResult> first = signIn.EnsureAsync(TimeSpan.FromMinutes(5), Cancel);
        (await clock.WaitsAnewAsync(first)).ShouldBeTrue();
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        clock.Now += TimeSpan.FromSeconds(10);
        signIn.Refuse(1);
        Task<TokenResult> second = signIn.EnsureAsync(TimeSpan.FromMinutes(5), Cancel);
        // It has seen the refusal, so the fetch waits anew, without the end of the 30 seconds.
        (await clock.WaitsAnewAsync(first)).ShouldBeTrue();

        clock.Now += TimeSpan.FromSeconds(20);
        clock.Fire().ShouldBeFalse("the attempt goes on");
        comes.SetResult(ScriptedCredential.Numbered(2));

        foreach (Task<TokenResult> fetch in new[] { first, second })
        {
            TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);
            (result.IsThere, result.End?.Reason).ShouldBe((true, RequestEndReason.Answered));
        }
        (signIn.Token, credential.Asked.Count).ShouldBe(("token-2", 2));
    }

    /// <summary>The old token runs out after the failed attempt, and before it could be used. Now a new one is needed (point 4).</summary>
    [Fact]
    public async Task EnsureAsync_OldTokenRunsOutRightAfterTheAttempt_IsFetchedLikeAnyOther()
    {
        using RequestClock clock = new();
        Later strategy = new(() => TimeSpan.Zero) { InEnded = () => clock.Now += TimeSpan.FromMinutes(5) };
        StorageSignIn signIn = await WithFourMinutesLeftAsync(clock, strategy, (call, _) =>
            call == 2
                ? Task.FromException<AccessToken>(new InvalidOperationException())
                : Task.FromResult(ScriptedCredential.Numbered(call))
        );

        TokenResult result = await signIn.EnsureAsync(TimeSpan.FromMinutes(20), Cancel).WaitAsync(s_longEnough, Cancel);

        result.IsThere.ShouldBeTrue();
        signIn.Token.ShouldBe("token-3");
        strategy.TimeLeft.ShouldBe(TimeSpan.FromMinutes(15), "the five minutes until then are gone");
    }

    public enum Trouble
    {
        ThrowsAtOnce,
        ThrowsLate,
        CancelsItself,
        GivesAnEmptyOne,
        GivesNone,
    }

    private static async Task<AccessToken> MakeAsync(Trouble trouble)
    {
        switch (trouble)
        {
            case Trouble.ThrowsLate:
                await Task.Yield();
                throw new InvalidOperationException();
            case Trouble.CancelsItself:
                throw new TaskCanceledException();
            case Trouble.GivesAnEmptyOne:
                return new AccessToken("", DateTimeOffset.MaxValue);
            case Trouble.GivesNone:
                return default;
            default:
                throw new InvalidOperationException();
        }
    }

    private static ScriptedCredential Troubled(Trouble trouble, int goodCalls = 0) =>
        new(
            (call, _) =>
                call <= goodCalls ? Task.FromResult(ScriptedCredential.Numbered(call))
                : trouble is Trouble.ThrowsAtOnce ? throw new InvalidOperationException()
                : MakeAsync(trouble)
        );

    [Theory]
    [InlineData(Trouble.ThrowsAtOnce)]
    [InlineData(Trouble.ThrowsLate)]
    [InlineData(Trouble.CancelsItself)]
    [InlineData(Trouble.GivesAnEmptyOne)]
    [InlineData(Trouble.GivesNone)]
    public async Task EnsureAsync_CredentialWithoutAToken_SaysSo(Trouble trouble)
    {
        StorageMemory hub = new();
        StorageSignIn signIn = SignIn(Troubled(trouble), hub: hub);

        TokenResult result = await EnsureAsync(signIn);

        (result.IsThere, result.End?.LastFailure, result.Fault).ShouldBe((false, RetryFailure.NoToken, null));
        (signIn.Token, hub.HasHadToken).ShouldBe((null, false));
    }

    [Fact]
    public async Task EnsureAsync_LackOfMemory_HasAWordOfItsOwn()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        ScriptedCredential credential = new((_, _) => throw new OutOfMemoryException());
#pragma warning restore CA2201, MA0012

        TokenResult result = await EnsureAsync(SignIn(credential));

        (result.IsThere, result.Fault).ShouldBe((false, AnswerFault.NoMemory));
    }

    /// <summary>Some credentials work for a while before they first wait, and nobody can stop them.</summary>
    [Fact]
    public async Task EnsureAsync_CredentialThatBlocksItsThread_CanBeGivenUp()
    {
        using ManualResetEventSlim goOn = new();
        using SemaphoreSlim isAsked = new(0);
        ScriptedCredential credential = new(
            (call, _) =>
            {
                isAsked.Release();
                goOn.Wait(s_longEnough, CancellationToken.None);
                return Task.FromResult(ScriptedCredential.Numbered(call));
            }
        );
        using CancellationTokenSource stop = new();

        try
        {
            Task<TokenResult> fetch = SignIn(credential).EnsureAsync(null, stop.Token);
            (await isAsked.WaitAsync(s_longEnough, Cancel)).ShouldBeTrue();
            await stop.CancelAsync();
            TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);
            (result.IsThere, result.End?.Reason).ShouldBe((false, RequestEndReason.Cancelled));
            goOn.IsSet.ShouldBeFalse();
        }
        finally
        {
            goOn.Set();
        }
    }

    [Fact]
    public async Task EnsureAsync_NobodyWaitsAnyMore_TheCredentialHearsOfIt()
    {
        using SemaphoreSlim hears = new(0);
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = new(
            async (_, stop) =>
            {
                await using CancellationTokenRegistration told = stop.Register(() => hears.Release(2));
                isAsked.SetResult();
                await hears.WaitAsync(CancellationToken.None);
                throw new OperationCanceledException(stop);
            }
        );
        using CancellationTokenSource stop = new();

        Task<TokenResult> fetch = SignIn(credential).EnsureAsync(null, stop.Token);
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        await stop.CancelAsync();

        await fetch.WaitAsync(s_longEnough, Cancel);
        (await hears.WaitAsync(s_longEnough, Cancel)).ShouldBeTrue();
    }

    /// <summary>One request to a server that answers so, one answer after the other. At null it closes the connection.</summary>
    private static async Task<(
        TryAnswer<StorageAnswer<ListingPage>> Answer,
        IReadOnlyList<ServerRequest> Requests
    )> ListAsync(StorageSignIn signIn, ITryReport report, params ServerAnswer?[] answers)
    {
        int next = -1;
        await using StorageServer server = new(_ => answers[Interlocked.Increment(ref next)]);
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
        TryAnswer<StorageAnswer<ListingPage>> answer = await container
            .ListAsync("", null, null, report, Cancel)
            .WaitAsync(s_longEnough, Cancel);
        return (answer, server.Requests);
    }

    private static ServerAnswer Page => ServerAnswer.Of(200, ListingText.Page("", ListingText.Blob("a")));

    private static IEnumerable<string> TokensOf(IReadOnlyList<ServerRequest> requests) =>
        requests.Select(request => request.Headers["Authorization"]);

    /// <summary>The token that storage demands belongs to this try alone.</summary>
    [Fact]
    public async Task ListAsync_StorageDemandsASignIn_TheTryGetsATokenOfItsOwn()
    {
        ScriptedCredential credential = new();
        StorageSignIn signIn = await SignedIn.WithAsync(credential);
        SilenceNotes silence = new();

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            silence,
            ServerAnswer.Of(401, headers: Demand),
            Page
        );

        answer.Answer.Value().ShouldNotBeNull().Blobs.ShouldHaveSingleItem().Name.ShouldBe("a");
        TokensOf(requests).ShouldBe(["Bearer token-1", "Bearer token-2"]);
        credential.Asked.Count.ShouldBe(2);
        (credential.Asked[1].TenantId, credential.Asked[1].Claims).ShouldBe((Tenant, null));
        signIn.Token.ShouldBe("token-1");
        silence.Seen.Count(seen => seen is "still").ShouldBe(1);
        silence.Seen.SkipWhile(seen => seen is "anew").Skip(1).ShouldNotBeEmpty();
    }

    /// <summary>What the entry is stands in the last answer. The demand to sign in says nothing about it, whatever headers it has.</summary>
    [Theory]
    [InlineData("directory", "file", false)]
    [InlineData("file", "directory", true)]
    public async Task PropertiesAsync_StorageDemandsASignIn_GoesByTheSecondAnswer(
        string first,
        string second,
        bool isFolder
    )
    {
        int next = 0;
        await using StorageServer server = new(_ =>
            Interlocked.Increment(ref next) == 1
                ? ServerAnswer.Of(401, headers: $"{Demand}x-ms-resource-type: {first}\r\n")
                : ServerAnswer.Of(200, headers: $"x-ms-resource-type: {second}\r\n")
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = new(
            s_address,
            await SignedIn.WithAsync(new ScriptedCredential()),
            connection,
            TimeProvider.System
        );

        TryAnswer<StorageAnswer<EntryProperties>> said = await container
            .PropertiesAsync(container.AddressOf("a").ShouldNotBeNull(), new SilenceNotes(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        said.Outcome.Failure.ShouldBeNull();
        said.Answer.HasValue(out EntryProperties found).ShouldBeTrue();
        found.IsFolder.ShouldBe(isFolder);
        said.Answer.Head.ShouldNotBeNull().Status.ShouldBe(200);
        server.Requests.Count.ShouldBe(2);
    }

    /// <summary>If the second answer doesn't come, nothing of the first one is left, and another try can help.</summary>
    [Fact]
    public async Task PropertiesAsync_NoAnswerAfterTheDemand_KeepsNothingOfTheDemand()
    {
        int next = 0;
        await using StorageServer server = new(_ =>
            Interlocked.Increment(ref next) == 1
                ? ServerAnswer.Of(401, headers: $"{Demand}x-ms-resource-type: directory\r\n")
                : null
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = new(
            s_address,
            await SignedIn.WithAsync(new ScriptedCredential()),
            connection,
            TimeProvider.System
        );

        TryAnswer<StorageAnswer<EntryProperties>> said = await container
            .PropertiesAsync(container.AddressOf("a").ShouldNotBeNull(), new SilenceNotes(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        said.Outcome.Failure.ShouldNotBeNull();
        said.Answer.HasValue(out _).ShouldBeFalse();
        said.Answer.Head.ShouldBeNull();
        server.Requests.Count.ShouldBe(2);
    }

    /// <summary>Nobody has seen such a demand. So there is no second request inside the try, and the token stays.</summary>
    [Fact]
    public async Task ListAsync_DemandWithAnInvalidLength_KeepsTheToken()
    {
        ScriptedCredential credential = new();
        StorageSignIn signIn = await SignedIn.WithAsync(credential);

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            new ServerAnswer(401, [], $"{Demand}Content-Length: 00000000000000000000\r\n", GivesLength: false)
        );

        answer.Outcome.ShouldBe(new TryOutcome(RetryFailure.BrokenOff));
        requests.Count.ShouldBe(1);
        credential.Asked.Count.ShouldBe(1);
        signIn.IsValid.ShouldBeTrue();
    }

    /// <summary>What storage says about the sign-in can come from anybody who answers in its place.</summary>
    [Fact]
    public async Task ListAsync_DemandForAnotherService_AsksForStorageAllTheSame()
    {
        ScriptedCredential credential = new();

        await ListAsync(
            await SignedIn.WithAsync(credential),
            new SilenceNotes(),
            ServerAnswer.Of(
                401,
                headers: Demand.Replace("storage.azure.com", "vault.example", StringComparison.Ordinal)
            ),
            Page
        );

        credential.Asked.Count.ShouldBe(2);
        credential.Asked[1].Scopes.ShouldBe([Scope]);
    }

    [Fact]
    public async Task ListAsync_DemandWithClaims_HandsThemOn()
    {
        const string Claims = """{"access_token":{"nbf":{"essential":true}}}""";
        string written = Convert.ToBase64String(Encoding.UTF8.GetBytes(Claims));
        ScriptedCredential credential = new();

        (_, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            await SignedIn.WithAsync(credential),
            new SilenceNotes(),
            ServerAnswer.Of(
                401,
                headers: $"WWW-Authenticate: Bearer realm=\"\", error=\"insufficient_claims\", claims=\"{written}\"\r\n"
            ),
            Page
        );

        requests.Count.ShouldBe(2);
        credential.Asked[1].Claims.ShouldBe(Claims);
        credential.Asked[1].IsCaeEnabled.ShouldBeTrue();
    }

    [Fact]
    public async Task ListAsync_StorageDemandsAgainAndAgain_IsRefusedAfterTheSecondRequest()
    {
        ScriptedCredential credential = new();
        ServerAnswer demand = ServerAnswer.Of(401, headers: Demand);

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            await SignedIn.WithAsync(credential),
            new SilenceNotes(),
            demand,
            demand,
            demand
        );

        (answer.Outcome.Failure, answer.Answer.Fault, answer.Answer.Head?.Status).ShouldBe(
            (null, AnswerFault.Refused, 401)
        );
        requests.Count.ShouldBe(2);
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>No header, one that says nothing, one with half of an address, and claims that nobody can read.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("WWW-Authenticate: Bearer\r\n")]
    [InlineData("WWW-Authenticate: Bearer authorization_uri=nowhere\r\n")]
    [InlineData("WWW-Authenticate: Bearer error=\"insufficient_claims\", claims=\"%%%\"\r\n")]
    public async Task ListAsync_DemandThatSaysNothing_IsRefused(string header)
    {
        ScriptedCredential credential = new();
        SilenceNotes silence = new();

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            await SignedIn.WithAsync(credential),
            silence,
            ServerAnswer.Of(401, headers: header),
            Page
        );

        (answer.Outcome.Failure, answer.Answer.Fault).ShouldBe((null, AnswerFault.Refused));
        requests.Count.ShouldBe(1);
        credential.Asked.Count.ShouldBe(1);
        silence.Seen.ShouldNotContain("still", StringComparer.Ordinal);
    }

    /// <summary>The library passes over whatever the credential throws there, and gives back the answer of storage.</summary>
    [Theory]
    [InlineData(Trouble.ThrowsAtOnce)]
    [InlineData(Trouble.ThrowsLate)]
    [InlineData(Trouble.CancelsItself)]
    [InlineData(Trouble.GivesAnEmptyOne)]
    [InlineData(Trouble.GivesNone)]
    public async Task ListAsync_NoTokenForTheDemand_FailsForThatReason(Trouble trouble)
    {
        ScriptedCredential credential = Troubled(trouble, goodCalls: 1);
        StorageSignIn signIn = await SignedIn.WithAsync(credential);

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            ServerAnswer.Of(401, headers: Demand),
            Page
        );

        answer.Outcome.Failure.ShouldBe(RetryFailure.NoToken);
        requests.Count.ShouldBe(1);
        credential.Asked.Count.ShouldBe(2);
        // The request has not ended with "refused", so the token stays (decision 0124).
        signIn.IsValid.ShouldBeTrue();
    }

    /// <summary>The second request gets no answer. Nothing of the first one stays, neither its status nor its id.</summary>
    [Fact]
    public async Task ListAsync_ConnectionThatBreaksAfterTheDemand_IsBrokenOff()
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ScriptedCredential());

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            ServerAnswer.Of(401, headers: Demand),
            null
        );

        answer.ShouldBe(new(new TryOutcome(RetryFailure.BrokenOff)));
        requests.Count.ShouldBe(2);
        signIn.IsValid.ShouldBeTrue();
    }

    /// <summary>The token goes with each request. So one that leads anywhere else than to the container's own host does not go out.</summary>
    [Theory]
    [InlineData("https://account.example/files", true)]
    [InlineData("https://other.example/files", false)]
    [InlineData("https://other-account.example/files", false)]
    [InlineData("https://account.example.other/files", false)]
    [InlineData("http://account.example:443/files", false)]
    [InlineData("https://account.example:444/files", false)]
    public async Task PropertiesAsync_EntryOfAnotherContainer_DoesNotGoOut(string address, bool isSent)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);
        EntryAddress entry = EntryAddress.Of(new Uri(address), "a").ShouldNotBeNull();

        TryAnswer<StorageAnswer<EntryProperties>> answer = await container
            .PropertiesAsync(entry, new SilenceNotes(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        server.Requests.Count.ShouldBe(isSent ? 1 : 0);
        (answer.Outcome.Failure, answer.Answer.Fault).ShouldBe((null, isSent ? null : AnswerFault.Unexpected));
    }

    [Fact]
    public async Task ListAsync_LackOfMemoryAtTheDemand_HasAWordOfItsOwn()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        ScriptedCredential credential = new(
            (call, _) =>
                call == 1 ? Task.FromResult(ScriptedCredential.Numbered(call)) : throw new OutOfMemoryException()
        );
#pragma warning restore CA2201, MA0012

        StorageSignIn signIn = await SignedIn.WithAsync(credential);

        (TryAnswer<StorageAnswer<ListingPage>> answer, _) = await ListAsync(
            signIn,
            new SilenceNotes(),
            ServerAnswer.Of(401, headers: Demand)
        );

        (answer.Outcome, answer.Answer.Fault).ShouldBe((new TryOutcome(null, LacksMemory: true), AnswerFault.NoMemory));
        signIn.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ListAsync_BusyStorageAfterTheSignIn_CountsAsBusy()
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, _) = await ListAsync(
            await SignedIn.WithAsync(new ScriptedCredential()),
            new SilenceNotes(),
            ServerAnswer.Of(401, headers: Demand),
            ServerAnswer.Of(503)
        );

        answer.Outcome.ShouldBe(new TryOutcome(RetryFailure.Busy, 503));
    }

    [Fact]
    public async Task ListAsync_NoTokenYet_SendsNothing()
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            SignIn(new ScriptedCredential()),
            new SilenceNotes(),
            Page
        );

        answer.Outcome.Failure.ShouldBe(RetryFailure.NoToken);
        requests.ShouldBeEmpty();
    }

    /// <summary>The library's own store of tokens would make the second request wait for the token of the first.</summary>
    [Fact]
    public async Task ListAsync_OneWaitsForItsToken_AnotherOneGoesOn()
    {
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using SemaphoreSlim goOn = new(0);
        ScriptedCredential credential = new(
            async (call, _) =>
            {
                if (call == 2)
                {
                    isAsked.SetResult();
                    await goOn.WaitAsync(CancellationToken.None);
                }
                return ScriptedCredential.Numbered(call);
            }
        );
        StorageSignIn signIn = await SignedIn.WithAsync(credential);
        await using StorageServer server = new(request =>
            request.Query("marker") is "first" && request.Headers["Authorization"] is "Bearer token-1"
                ? ServerAnswer.Of(401, headers: Demand)
                : Page
        );
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);

        Task<TryAnswer<StorageAnswer<ListingPage>>> first = container.ListAsync(
            "",
            null,
            "first",
            new SilenceNotes(),
            Cancel
        );
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        TryAnswer<StorageAnswer<ListingPage>> second = await container
            .ListAsync("", null, "second", new SilenceNotes(), Cancel)
            .WaitAsync(s_longEnough, Cancel);
        second.Answer.Value().ShouldNotBeNull();
        first.IsCompleted.ShouldBeFalse();

        goOn.Release();
        (await first.WaitAsync(s_longEnough, Cancel)).Answer.Value().ShouldNotBeNull();
    }

    /// <summary>A whole request, from the token on.</summary>
    private static async Task<(RequestEnd End, StorageWork<ListingPage> Work, IReadOnlyList<string> Sent)> RunAsync(
        StorageSignIn signIn,
        StorageMemory hub,
        IRetryStrategy strategy,
        params ServerAnswer[] answers
    )
    {
        int next = -1;
        await using StorageServer server = new(_ => answers[Interlocked.Increment(ref next)]);
        using HttpClient connection = ToServer.Client(server.Port, hub);
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
        StorageWork<ListingPage> work = container.PageWork("", null, null);
        RequestRun<StorageAnswer<ListingPage>> run = new(
            RequestKind.ListFiles,
            work,
            strategy,
            hub,
            limit: null,
            TimeProvider.System,
            Cancel
        );
        await run.RunAsync().WaitAsync(s_longEnough, Cancel);
        return (run.Take().End, work, [.. TokensOf(server.Requests)]);
    }

    [Fact]
    public async Task RunAsync_NoTokenYet_FetchesItBeforeTheRequest()
    {
        OneTry strategy = new();
        StorageMemory hub = new();

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(
            SignIn(new ScriptedCredential(), hub: hub, strategy: strategy),
            hub,
            strategy,
            Page
        );

        (end.Reason, end.Tries, sent.Count).ShouldBe((RequestEndReason.Answered, 1, 1));
        strategy.Asked.ShouldBe([RequestKind.GetToken, RequestKind.ListFiles]);
    }

    [Fact]
    public async Task RunAsync_NoTokenComes_SendsNothingAndSaysWhy()
    {
        OneTry strategy = new();
        StorageMemory hub = new();

        (RequestEnd end, StorageWork<ListingPage> work, IReadOnlyList<string> sent) = await RunAsync(
            SignIn(Troubled(Trouble.ThrowsAtOnce), hub: hub, strategy: strategy),
            hub,
            strategy
        );

        (end.Reason, sent.Count).ShouldBe((RequestEndReason.NoToken, 0));
        (work.Token.IsThere, work.Token.End?.LastFailure).ShouldBe((false, RetryFailure.NoToken));
    }

    /// <summary>
    /// It is asked for once more before the strategy is asked about the request. Then it is sent, so that storage can say what is wrong. The
    /// request does not go round in circles.
    /// </summary>
    [Fact]
    public async Task RunAsync_CredentialGivesATokenThatHasRunOut_Ends()
    {
        OneTry strategy = new();
        StorageMemory hub = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, DateTimeOffset.MinValue))
        );

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(
            SignIn(credential, hub: hub, strategy: strategy),
            hub,
            strategy,
            ServerAnswer.Of(401)
        );

        (end.Reason, credential.Asked.Count).ShouldBe((RequestEndReason.Answered, 2));
        sent.ShouldBe(["Bearer token-2"]);
        strategy.Asked.ShouldBe([RequestKind.GetToken, RequestKind.GetToken, RequestKind.ListFiles]);
    }

    /// <summary>Lets something happen before the request itself, as a long wait would.</summary>
    /// <param name="kind">Before which request.</param>
    /// <param name="passes">What happens.</param>
    private sealed class BeforeThe(RequestKind kind, Action passes) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next)
        {
            if (next.Kind == kind)
            {
                passes();
            }
            return next.FailedTries == 0 ? TimeSpan.Zero : null;
        }

        public void Ended(RetryContext what, TryResult result) { }
    }

    /// <summary>
    /// The token has run out during the wait before the request, and the one that comes then has run out too. It is asked for once more, and
    /// the next one is sent, whether it is good or not (ITEM-24).
    /// </summary>
    /// <param name="hours">For how long the last token is good.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task RunAsync_TokenAfterTheWaitHasRunOut_IsFetchedOnceMore(int hours)
    {
        DayClock clock = new();
        BeforeThe strategy = new(RequestKind.ListFiles, () => clock.Now += TimeSpan.FromHours(2));
        StorageMemory hub = new();
        ScriptedCredential credential = new(
            (call, _) =>
                Task.FromResult(
                    ScriptedCredential.Numbered(
                        call,
                        clock.Now.AddHours(
                            call switch
                            {
                                1 => 1,
                                2 => -1,
                                _ => hours,
                            }
                        )
                    )
                )
        );
        StorageSignIn signIn = SignIn(credential, clock, hub, strategy);

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(signIn, hub, strategy, Page);

        (end.Reason, credential.Asked.Count).ShouldBe((RequestEndReason.Answered, 3));
        sent.ShouldBe(["Bearer token-3"]);
    }

    /// <summary>
    /// The first token has run out when it comes, and the second one is good. If that one runs out during the wait, it is looked for again like
    /// any other: only a second one that had run out when it came is sent all the same.
    /// </summary>
    [Fact]
    public async Task RunAsync_SecondTokenIsGoodAndRunsOutInTheWait_IsFetchedAnew()
    {
        DayClock clock = new();
        BeforeThe strategy = new(RequestKind.ListFiles, () => clock.Now += TimeSpan.FromHours(2));
        StorageMemory hub = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(call == 1 ? -1 : 1)))
        );
        StorageSignIn signIn = SignIn(credential, clock, hub, strategy);

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(signIn, hub, strategy, Page);

        (end.Reason, sent.Count, credential.Asked.Count, signIn.Token).ShouldBe(
            (RequestEndReason.Answered, 1, 3, "token-3")
        );
    }

    /// <summary>The further fetch has only the time that the first one has left over.</summary>
    [Fact]
    public async Task EnsureAsync_TokenHasRunOutWhenItComes_TheNextFetchHasTheRestOfTheTime()
    {
        using RequestClock clock = new();
        BeforeThe strategy = new(RequestKind.GetToken, () => clock.Now += TimeSpan.FromSeconds(40));
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, DateTimeOffset.MinValue))
        );

        TokenResult result = await SignIn(credential, clock, strategy: strategy)
            .EnsureAsync(TimeSpan.FromMinutes(1), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        (result.IsThere, result.End?.Reason, credential.Asked.Count).ShouldBe((false, RequestEndReason.TimeIsUp, 1));
    }

    /// <summary>
    /// The exception counts, also if the strategy has blocked beyond the request's limit or has cancelled before it throws (decision 0104, points 1 and 2). It is the
    /// program's own, and not "no token".
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task RunAsync_StrategyThrowsBeforeTheToken_EndsWithThatException(int minutes, bool cancels)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        InvalidOperationException failure = new("made up");
        BeforeThe strategy = new(RequestKind.GetToken, () =>
        {
            clock.Now += TimeSpan.FromMinutes(minutes);
            if (cancels)
            {
                program.Cancel();
            }
            throw failure;
        });
        StorageMemory hub = new();
        StorageWork<bool> work = new(
            RequestKind.ReadFile,
            new Uri("https://account.example/files/a"),
            SignIn(new ScriptedCredential(), clock, hub, strategy),
            (_, _) => throw new InvalidOperationException("Nothing may go out.")
        );
        RequestRun<StorageAnswer<bool>> run = new(
            RequestKind.ReadFile,
            work,
            strategy,
            hub,
            TimeSpan.FromMinutes(1),
            clock,
            program.Token
        );

        await run.RunAsync().WaitAsync(s_longEnough, Cancel);

        RequestEnd end = run.Take().End;
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, failure));
    }

    /// <summary>
    /// The library refuses a token over plain HTTP before this step is reached. So the step is asked here alone, below the library's own
    /// check: the scheme counts by itself.
    /// </summary>
    [Theory]
    [InlineData("https://account.example/files/a", true)]
    [InlineData("http://account.example:443/files/a", false)]
    public async Task TryPolicy_OtherSchemeOnTheSamePort_SendsNothing(string address, bool isSent)
    {
        await using StorageServer server = new(_ => ServerAnswer.Of(200));
        using HttpClient connection = ToServer.Client(server.Port);
        using HttpClientTransport transport = new(connection);
        HttpPipeline pipeline = new(transport, [new TryPolicy(s_address, TimeProvider.System)]);
        using IDisposable scope = new StorageTry(RequestKind.ReadFile, new SilenceNotes()).Begin();
        using HttpMessage message = pipeline.CreateMessage();
        message.Request.Method = RequestMethod.Get;
        message.Request.Uri.Reset(new Uri(address));

        Exception? thrown = await Record.ExceptionAsync(async () => await pipeline.SendAsync(message, Cancel));

        (thrown is null, server.Requests.Count).ShouldBe((isSent, isSent ? 1 : 0));
        thrown?.ShouldBeOfType<InvalidOperationException>();
    }

    /// <summary>
    /// After "refused" with 401, the next request asks the credential. After a 403 it doesn't, and neither if the second request of the try
    /// went well (decision 0124).
    /// </summary>
    /// <param name="first">What storage answers.</param>
    /// <param name="second">What it answers to the second request, if it has demanded a sign-in. Null for no demand.</param>
    /// <param name="isKept">The next request goes out with the same token.</param>
    /// <param name="calls">How often the credential was asked, the next request included.</param>
    [Theory]
    [InlineData(401, null, false, 2)]
    [InlineData(403, null, true, 1)]
    [InlineData(401, 401, false, 3)]
    [InlineData(401, 403, true, 2)]
    [InlineData(401, 200, true, 2)]
    public async Task RunAsync_StorageRefusesTheToken_TheNextRequestGetsANewOneOnlyAfterA401(
        int first,
        int? second,
        bool isKept,
        int calls
    )
    {
        OneTry strategy = new();
        StorageMemory hub = new();
        ScriptedCredential credential = new();
        StorageSignIn signIn = SignIn(credential, hub: hub, strategy: strategy);
        ServerAnswer[] answers = second is { } status
            ? [ServerAnswer.Of(first, headers: Demand), status == 200 ? Page : ServerAnswer.Of(status)]
            : [ServerAnswer.Of(first)];

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(signIn, hub, strategy, answers);
        (end.Reason, sent.Count, signIn.IsValid).ShouldBe((RequestEndReason.Answered, answers.Length, isKept));

        (RequestEnd next, _, IReadOnlyList<string> sentNext) = await RunAsync(signIn, hub, strategy, Page);
        (next.Reason, credential.Asked.Count).ShouldBe((RequestEndReason.Answered, calls));
        sentNext.ShouldBe([isKept ? "Bearer token-1" : $"Bearer token-{calls}"]);
    }

    /// <summary>While storage was still answering, another request has brought a newer token. That one was not refused.</summary>
    [Fact]
    public async Task ListAsync_RefusedWhileANewerTokenCame_TheNewerOneStays()
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        // The step comes before each further piece. There is only one: the second half of the headers.
        ServerAnswer refused = new(401, Body: [])
        {
            SplitsHeaders = true,
            Before = async () =>
            {
                clock.Now += TimeSpan.FromMinutes(56);
                await EnsureAsync(signIn);
            },
        };

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            refused
        );

        answer.Answer.Fault.ShouldBe(AnswerFault.Refused);
        TokensOf(requests).ShouldBe(["Bearer token-1"]);
        (signIn.Token, signIn.IsFresh).ShouldBe(("token-2", true));
    }

    /// <summary>
    /// The credential gives the very same token again, for example from a store of its own. For Spruit that is another one: only a refusal of a try that went out with
    /// this one drops it, and not a late one of a try that went out before it came.
    /// </summary>
    /// <param name="isLate">It comes while storage answers. Else it was there before the try.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListAsync_CredentialGivesTheSameTokenAgain_OnlyItsOwnRefusalDropsIt(bool isLate)
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (_, _) => Task.FromResult(new AccessToken("the-same", clock.Now.AddHours(1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        if (!isLate)
        {
            await RenewAsync();
        }
        ServerAnswer refused = new(401, Body: [])
        {
            SplitsHeaders = true,
            Before = () => isLate ? RenewAsync() : Task.CompletedTask,
        };

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            refused
        );

        answer.Answer.Fault.ShouldBe(AnswerFault.Refused);
        TokensOf(requests).ShouldBe(["Bearer the-same"]);
        (signIn.IsValid, credential.Asked.Count).ShouldBe((isLate, 2));

        async Task RenewAsync()
        {
            clock.Now += TimeSpan.FromMinutes(56);
            await EnsureAsync(signIn);
        }
    }

    /// <summary>
    /// Storage demands another token inside the try, and refuses that one too. Meanwhile a newer one has come for everybody. The refusal is about the one with which the
    /// try began, so the newer one stays.
    /// </summary>
    [Fact]
    public async Task ListAsync_SecondRequestIsRefusedWhileANewerTokenCame_TheNewerOneStays()
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        ServerAnswer refused = new(401, Body: [])
        {
            SplitsHeaders = true,
            Before = async () =>
            {
                clock.Now += TimeSpan.FromMinutes(56);
                await EnsureAsync(signIn);
            },
        };

        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<ServerRequest> requests) = await ListAsync(
            signIn,
            new SilenceNotes(),
            ServerAnswer.Of(401, headers: Demand),
            refused
        );

        answer.Answer.Fault.ShouldBe(AnswerFault.Refused);
        TokensOf(requests).ShouldBe(["Bearer token-1", "Bearer token-2"]);
        (signIn.Token, signIn.IsFresh).ShouldBe(("token-3", true));
    }

    /// <summary>
    /// While storage answers, a renewal brings a token that has already run out, so the old one stays. It is still the one with which the try went out, and the refusal
    /// drops it.
    /// </summary>
    [Fact]
    public async Task ListAsync_RefusedAfterARenewalThatChangedNothing_TheTokenIsDropped()
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(call == 1 ? 1 : -1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        await EnsureAsync(signIn);
        bool wasGood = false;
        ServerAnswer refused = new(401, Body: [])
        {
            SplitsHeaders = true,
            Before = async () =>
            {
                clock.Now += TimeSpan.FromMinutes(56);
                await EnsureAsync(signIn);
                wasGood = signIn is { Token: "token-1", IsValid: true };
            },
        };

        _ = await ListAsync(signIn, new SilenceNotes(), refused);

        (wasGood, credential.Asked.Count).ShouldBe((true, 2));
        signIn.IsValid.ShouldBeFalse();
    }

    /// <summary>Two refusals come in the wrong order: the one of the newer token first. The older one doesn't make the newer token good again.</summary>
    [Fact]
    public async Task Refuse_AnOlderTokenAfterTheOneThatIsHeld_TheHeldOneStaysRefused()
    {
        StorageSignIn signIn = await SignedIn.WithAsync(new ScriptedCredential());
        signIn.Refuse(1);
        await EnsureAsync(signIn);
        (signIn.Token, signIn.IsValid).ShouldBe(("token-2", true));

        signIn.Refuse(2);
        signIn.Refuse(1);

        signIn.IsValid.ShouldBeFalse();
    }

    /// <summary>
    /// The last look at the token is over, and the strategy is just giving leave. The token still goes out, and storage answers it. Otherwise it would fail for want of a
    /// token although nobody has asked the credential.
    /// </summary>
    [Fact]
    public async Task RunAsync_TokenIsRefusedWhileTheStrategyGivesLeave_StillGoesOut()
    {
        StorageMemory hub = new();
        ScriptedCredential credential = new();
        StorageSignIn signIn = SignIn(credential, hub: hub);

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(
            signIn,
            hub,
            new WithTheLeave(() => signIn.Refuse(1)),
            Page
        );

        (end.Reason, credential.Asked.Count, signIn.IsValid).ShouldBe((RequestEndReason.Answered, 1, false));
        sent.ShouldBe(["Bearer token-1"]);
    }

    /// <summary>Lets something happen just before the request may go.</summary>
    /// <param name="happens">What happens.</param>
    private sealed class WithTheLeave(Action happens) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;

        public bool MaySend(RetryContext next)
        {
            happens();
            return true;
        }

        public void Ended(RetryContext what, TryResult result) { }
    }

    /// <summary>
    /// Storage refuses the token for another request while this one waits. So this one looks for a new token before it may go. That holds too
    /// for a token which had run out when it came, and would else be sent all the same.
    /// </summary>
    /// <param name="held">How often the credential was asked before the wait: twice if the first token had run out, as then the second one has.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RunAsync_TokenIsRefusedDuringTheWait_IsFetchedAnew(int held)
    {
        StorageMemory hub = new();
        ScriptedCredential credential = new(
            (call, _) =>
                Task.FromResult(
                    ScriptedCredential.Numbered(call, held == 2 && call <= 2 ? DateTimeOffset.MinValue : null)
                )
        );
        StorageSignIn signIn = SignIn(credential, hub: hub);
        BeforeThe strategy = new(RequestKind.ListFiles, () => signIn.Refuse(held));

        (RequestEnd end, _, IReadOnlyList<string> sent) = await RunAsync(signIn, hub, strategy, Page);

        (end.Reason, credential.Asked.Count).ShouldBe((RequestEndReason.Answered, held + 1));
        sent.ShouldBe([$"Bearer token-{held + 1}"]);
    }

    /// <summary>
    /// Storage has refused the token, and the request ends before the try does: the program has cancelled, or the limit is up. The program
    /// hears of that and not of the refusal. The token is dropped all the same (ITEM-24).
    /// </summary>
    /// <param name="isCancelled">The program has cancelled. Else the limit is up.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_RequestEndsRightAfterTheRefusal_TheTokenIsDropped(bool isCancelled)
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        using SlowEnd body = new();
        TaskCompletionSource tryIsOver = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2000, IDISP004 // The client disposes of its handler.
        using HttpClient connection = new(new Refuses(body));
#pragma warning restore CA2000, IDISP004
        StorageSignIn signIn = await SignedIn.WithAsync(new ScriptedCredential());
        StorageContainer container = new(s_address, signIn, connection, TimeProvider.System);
        RequestRun<StorageAnswer<ListingPage>> request = new(
            RequestKind.ListFiles,
            new StorageWork<ListingPage>(RequestKind.ListFiles, s_address, signIn, async (report, stop) =>
            {
                try
                {
                    return await container.ListAsync("", null, null, report, stop);
                }
                finally
                {
                    tryIsOver.SetResult();
                }
            }),
            new OneTry(),
            new StorageMemory(),
            TimeSpan.FromSeconds(10),
            clock,
            program.Token
        );
        Task run = request.RunAsync();
        (await clock.WaitsAnewAsync(run)).ShouldBeTrue();
        await body.IsLeft.Task.WaitAsync(s_longEnough, Cancel);
        if (isCancelled)
        {
            await program.CancelAsync();
        }
        else
        {
            clock.Now += TimeSpan.FromSeconds(10);
            clock.Fire();
        }
        await run.WaitAsync(s_longEnough, Cancel);
        signIn.IsValid.ShouldBeTrue("the try has not ended yet");

        body.MayGo.SetResult();

        await tryIsOver.Task.WaitAsync(s_longEnough, Cancel);
        request.Take().End.Reason.ShouldBe(isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp);
        signIn.IsValid.ShouldBeFalse();
    }

    /// <summary>A transport whose every answer is a 401 with this body.</summary>
    private sealed class Refuses(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StreamContent(body) });
    }

    /// <summary>A body that Spruit does not read. It disposes of it once it has noted the status, and that takes as long as the test wants.</summary>
    private sealed class SlowEnd : MemoryStream
    {
        public TaskCompletionSource IsLeft { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource MayGo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A test that fails before its end must leave nobody waiting.</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                MayGo.TrySetResult();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            IsLeft.TrySetResult();
#pragma warning disable VSTHRD003 // The test ends it, and needs no thread for that.
            await MayGo.Task;
#pragma warning restore VSTHRD003
            await base.DisposeAsync();
        }
    }

    /// <summary>
    /// The strategy throws when it hears of the answer. The program gets that and not the refusal. The token is dropped all the same (ITEM-24).
    /// </summary>
    [Fact]
    public async Task RunAsync_StrategyThrowsAfterTheRefusal_TheTokenIsDropped()
    {
        StorageMemory hub = new();
        InvalidOperationException mistake = new();
        StorageSignIn signIn = SignIn(new ScriptedCredential(), hub: hub);

        (RequestEnd end, _, _) = await RunAsync(signIn, hub, new ThrowsAtTheEnd(mistake), ServerAnswer.Of(401));

        (end.Reason, end.Exception, signIn.IsValid).ShouldBe((RequestEndReason.StrategyThrew, mistake, false));
    }

    private sealed class ThrowsAtTheEnd(Exception mistake) : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => TimeSpan.Zero;

        public void Ended(RetryContext what, TryResult result) => throw mistake;
    }

    /// <summary>The fetch of the token has the time that the request has left, and no more.</summary>
    [Fact]
    public async Task RunAsync_RequestWithALimit_GivesTheFetchTheSame()
    {
        LimitNotes strategy = new();
        StorageMemory hub = new();
        StorageWork<bool> work = new(
            RequestKind.ReadFile,
            new Uri("https://account.example/files/a"),
            SignIn(new ScriptedCredential(), hub: hub, strategy: strategy),
            (_, _) =>
                Task.FromResult(
                    new TryAnswer<StorageAnswer<bool>>(new TryOutcome(null), new StorageAnswer<bool>(value: true))
                )
        );
        RequestRun<StorageAnswer<bool>> run = new(
            RequestKind.ReadFile,
            work,
            strategy,
            hub,
            TimeSpan.FromMinutes(1),
            TimeProvider.System,
            Cancel
        );

        await run.RunAsync().WaitAsync(s_longEnough, Cancel);

        run.Take().End.Reason.ShouldBe(RequestEndReason.Answered);
        strategy.Left.ShouldNotBeNull().ShouldBeInRange(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
    }

    private sealed class LimitNotes : IRetryStrategy
    {
        public TimeSpan? Left { get; private set; }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Left = next.Kind is RequestKind.GetToken ? next.TimeLeft : Left;
            return TimeSpan.Zero;
        }

        public void Ended(RetryContext what, TryResult result) { }
    }

    /// <summary>The one before it counts for one try. Before the next one, Spruit asks the credential again.</summary>
    [Fact]
    public async Task HasToken_NoNewOneHasCome_HoldsForOneTry()
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) =>
                call == 1
                    ? Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(1)))
                    : Task.FromException<AccessToken>(new InvalidOperationException())
        );
        StorageWork<bool> work = new(
            RequestKind.ReadFile,
            new Uri("https://account.example/files/a"),
            SignIn(credential, clock),
            (_, _) => Task.FromResult(default(TryAnswer<StorageAnswer<bool>>))
        );
        work.HasToken.ShouldBeFalse();
        await work.PrepareAsync(null, Cancel);
        work.HasToken.ShouldBeTrue();
        await work.SendAsync(new SilenceNotes(), Cancel);
        work.HasToken.ShouldBeTrue();

        clock.Now += TimeSpan.FromMinutes(58);
        work.HasToken.ShouldBeFalse();
        (await work.PrepareAsync(null, Cancel)).ShouldBeTrue();
        work.HasToken.ShouldBeTrue();
        await work.SendAsync(new SilenceNotes(), Cancel);
        work.HasToken.ShouldBeFalse();

        await work.PrepareAsync(null, Cancel);
        clock.Now += TimeSpan.FromMinutes(2);
        work.HasToken.ShouldBeFalse();
    }

    /// <summary>
    /// The second token had run out too when it came, so it may be sent. Then another request brings a good one, which runs out before this
    /// request goes. That is a token like any other, so a new one is looked for.
    /// </summary>
    [Fact]
    public async Task HasToken_AnotherTokenCameAndHasRunOut_IsFalse()
    {
        DayClock clock = new();
        ScriptedCredential credential = new(
            (call, _) => Task.FromResult(ScriptedCredential.Numbered(call, clock.Now.AddHours(call <= 2 ? -1 : 1)))
        );
        StorageSignIn signIn = SignIn(credential, clock);
        StorageWork<bool> work = new(RequestKind.ReadFile, new Uri("https://account.example/files/a"), signIn, (_, _) =>
            Task.FromResult(default(TryAnswer<StorageAnswer<bool>>))
        );
        await work.PrepareAsync(null, Cancel);
        work.HasToken.ShouldBeTrue();

        await EnsureAsync(signIn);
        clock.Now += TimeSpan.FromHours(2);

        (signIn.Token, work.HasToken).ShouldBe(("token-3", false));
    }

    [Fact]
    public void StorageTry_ThatIsOver_TellsNobodyOfFurtherBytes()
    {
        SilenceNotes silence = new();
        StorageTry current = new(RequestKind.ListFiles, silence);
        current.Hears();
        current.Ends();
        current.Hears();
        silence.Seen.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ListAsync_WhenItIsOver_TheTryIsToo()
    {
        SilenceNotes silence = new();
        StorageTry? last = null;
#pragma warning disable CA2000, IDISP004 // The client disposes of its handler.
        using HttpClient connection = new(new Looks(() => last = StorageTry.OnItsWay));
#pragma warning restore CA2000, IDISP004
        StorageContainer container = await SignedIn.ContainerAsync(s_address, connection);

        await container.ListAsync("", null, null, silence, Cancel);

        int before = silence.Seen.Count;
        last.ShouldNotBeNull().Hears();
        silence.Seen.Count.ShouldBe(before);
    }

    /// <summary>A transport that looks at the try and answers nothing.</summary>
    private sealed class Looks(Action look) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            look();
            return Task.FromException<HttpResponseMessage>(new HttpRequestException());
        }
    }

    /// <summary>The credential never answers and does not listen. Whoever asked it goes on all the same.</summary>
    [Fact]
    public async Task AskAsync_CredentialThatNeverAnswers_CanBeGivenUp()
    {
        using SemaphoreSlim never = new(0);
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = new(
            async (call, _) =>
            {
                isAsked.SetResult();
                await never.WaitAsync(CancellationToken.None);
                return ScriptedCredential.Numbered(call);
            }
        );
        using CancellationTokenSource stop = new();

        Task<AccessToken> asked = SignIn(credential).AskAsync(null, stop.Token);
        // Otherwise the credential might never hear of the call, and nobody would have to give it up.
        await isAsked.Task.WaitAsync(s_longEnough, Cancel);
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => asked.WaitAsync(s_longEnough, Cancel));
        never.Release();
    }

    /// <summary>The library runs steps of the program too. None of them sees what the credential has thrown.</summary>
    [Fact]
    public async Task TryCredential_CredentialThrows_NothingOfItReachesTheLibrary()
    {
        const string Secret = "the password is 1234";
        ScriptedCredential credential = new(
            (call, _) =>
                call == 1
                    ? Task.FromResult(ScriptedCredential.Numbered(call))
                    : Task.FromException<AccessToken>(new InvalidOperationException(Secret))
        );
        StorageTry current = new(RequestKind.ListFiles, new SilenceNotes());
        TryCredential tried = new(current, "held", await SignedIn.WithAsync(credential));
        TokenRequestContext context = new([Scope]);
        await tried.GetTokenAsync(context, Cancel);
        current.Begins(new AnswerHead(401, null, null), null);

        InvalidOperationException thrown = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await tried.GetTokenAsync(context, Cancel)
        );

        thrown.ToString().ShouldNotContain(Secret);
        (current.HasNoToken, credential.Asked.Count).ShouldBe((true, 2));
    }

    /// <summary>The credential throws something else when it is told to stop. The library hears of the cancellation all the same.</summary>
    [Fact]
    public async Task TryCredential_NobodyWaitsForTheDemandedToken_IsCancelled()
    {
        using CancellationTokenSource stop = new();
        ScriptedCredential credential = new(
            async (call, _) =>
            {
                if (call == 1)
                {
                    return ScriptedCredential.Numbered(call);
                }
                await stop.CancelAsync();
                throw new InvalidOperationException();
            }
        );
        StorageTry current = new(RequestKind.ListFiles, new SilenceNotes());
        TryCredential tried = new(current, "held", await SignedIn.WithAsync(credential));
        TokenRequestContext context = new([Scope]);
        await tried.GetTokenAsync(context, stop.Token);
        current.Begins(new AnswerHead(401, null, null), null);

        await Should.ThrowAsync<OperationCanceledException>(async () => await tried.GetTokenAsync(context, stop.Token));
    }

    /// <summary>A call can wait for a thread. If nobody waits for the token any more by then, the credential is left alone.</summary>
    [Fact]
    public async Task AskAsync_NobodyWaitsBeforeItBegins_AsksNobody()
    {
        ScriptedCredential credential = new();

        await Should.ThrowAsync<OperationCanceledException>(
            SignIn(credential).AskAsync(null, new CancellationToken(canceled: true))
        );

        credential.Asked.ShouldBeEmpty();
    }

    /// <summary>The library asks for one. If it asked again, neither another token nor another request would come of it.</summary>
    [Fact]
    public async Task TryCredential_AfterTheDemandedToken_GivesNoFurtherOne()
    {
        ScriptedCredential credential = new();
        StorageTry current = new(RequestKind.ListFiles, new SilenceNotes());
        TryCredential tried = new(current, "held", await SignedIn.WithAsync(credential));
        TokenRequestContext context = new([Scope]);
        await tried.GetTokenAsync(context, Cancel);
        current.MaySend().ShouldBeTrue();
        current.GoesOut();
        current.Begins(new AnswerHead(401, null, null), null);
        (await tried.GetTokenAsync(context, Cancel)).Token.ShouldBe("token-2");
        current.MaySend().ShouldBeTrue();
        current.GoesOut();
        current.Begins(new AnswerHead(401, null, null), null);

        await Should.ThrowAsync<InvalidOperationException>(async () => await tried.GetTokenAsync(context, Cancel));

        current.MaySend().ShouldBeFalse();
        credential.Asked.Count.ShouldBe(2);
    }

    /// <summary>A credential that changes what it gets changes nothing for the next call.</summary>
    [Fact]
    public async Task AskAsync_CredentialChangesTheScope_TheNextCallHasItsOwn()
    {
        ScriptedCredential credential = new();
        StorageSignIn signIn = SignIn(credential);
        await signIn.AskAsync(null, Cancel);
        credential.Asked[0].Scopes[0] = "https://other.example/.default";

        await signIn.AskAsync(null, Cancel);

        credential.Asked[1].Scopes.ShouldBe([Scope]);
    }

    /// <summary>Only an answer that demands a sign-in lets the library have another token.</summary>
    [Theory]
    [InlineData(401, true)]
    [InlineData(200, false)]
    [InlineData(403, false)]
    [InlineData(503, false)]
    public async Task TryCredential_SecondCall_NeedsADemand(int status, bool isAsked)
    {
        ScriptedCredential credential = new();
        StorageSignIn signIn = await SignedIn.WithAsync(credential);
        StorageTry current = new(RequestKind.ListFiles, new SilenceNotes());
        TryCredential tried = new(current, "held", signIn);
        TokenRequestContext context = new([Scope]);
        await tried.GetTokenAsync(context, Cancel);
        current.Begins(new AnswerHead(status, null, null), null);

        if (isAsked)
        {
            (await tried.GetTokenAsync(context, Cancel)).Token.ShouldBe("token-2");
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(async () => await tried.GetTokenAsync(context, Cancel));
        }

        credential.Asked.Count.ShouldBe(isAsked ? 2 : 1);
    }

    [Fact]
    public async Task TryCredential_CallNobodyHasDemanded_IsRefused()
    {
        ScriptedCredential credential = new();
        StorageSignIn signIn = await SignedIn.WithAsync(credential);
        TryCredential current = new(new StorageTry(RequestKind.ListFiles, new SilenceNotes()), "held", signIn);
        TokenRequestContext context = new([Scope]);

        (await current.GetTokenAsync(context, Cancel)).ShouldBe(new AccessToken("held", DateTimeOffset.MaxValue));
        await Should.ThrowAsync<InvalidOperationException>(async () => await current.GetTokenAsync(context, Cancel));
        Should.Throw<NotSupportedException>(() => current.GetToken(context, Cancel));
        credential.Asked.Count.ShouldBe(1);
    }
}

/// <summary>.NET tells the whole process of an exception that nobody has looked at. So no other test runs beside this one.</summary>
[Collection(WholeProcessTests.Name)]
public sealed class LateCredentialTests
{
    private const string Late = "too late";

    /// <param name="isTheCall">The call itself fails late. Otherwise the credential throws when it is told to stop.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskAsync_CredentialFailsAfterNobodyWaits_NobodyIsTold(bool isTheCall)
    {
        (await UnseenFailures.IsToldAsync(Late, isTheCall ? FailLateAsync : FailWhenToldAsync)).ShouldBeFalse();
    }

    /// <summary>In a method of its own, so that nothing holds its tasks afterwards.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FailLateAsync()
    {
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AccessToken> answer = new();
        TaskCompletionSource hasFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedCredential credential = new(
            async (_, _) =>
            {
                isAsked.SetResult();
                try
                {
#pragma warning disable VSTHRD003 // The test ends it, on its own thread.
                    return await answer.Task;
#pragma warning restore VSTHRD003
                }
                finally
                {
                    hasFailed.SetResult();
                }
            }
        );
        using CancellationTokenSource stop = new();
        StorageSignIn signIn = new(credential, new StorageMemory(), Backoff.Default, TimeProvider.System);
        Task<AccessToken> call = signIn.AskAsync(null, stop.Token);
        await isAsked.Task.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        // Once this has come back, nobody waits any more. Otherwise that wait could still see the exception.
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            call.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken)
        );
        answer.SetException(new InvalidOperationException(Late));
        await hasFailed.Task.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        UnseenFailures.FailAfter(hasFailed.Task);
    }

    /// <summary>The request gives up. The credential hears of that, and throws at whoever tells it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FailWhenToldAsync()
    {
        using RequestClock clock = new();
        TaskCompletionSource isAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource isTold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AccessToken> never = new();
        ScriptedCredential credential = new(
            async (_, stop) =>
            {
                stop.Register(() =>
                {
                    isTold.SetResult();
                    throw new InvalidOperationException(Late);
                });
                isAsked.SetResult();
#pragma warning disable VSTHRD003 // It never ends.
                return await never.Task;
#pragma warning restore VSTHRD003
            }
        );
        StorageSignIn signIn = new(credential, new StorageMemory(), Backoff.Default, clock);
        TimeSpan limit = TimeSpan.FromMinutes(1);

        Task<TokenResult> fetch = signIn.EnsureAsync(limit, TestContext.Current.CancellationToken);
        await isAsked.Task.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        (await clock.WaitsAnewAsync(fetch)).ShouldBeTrue();
        clock.Now += limit;
        clock.Fire().ShouldBeTrue();
        TokenResult result = await fetch;

        (result.End?.Reason).ShouldBe(RequestEndReason.TimeIsUp);
        await isTold.Task.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
        UnseenFailures.FailAfter(isTold.Task);
    }
}
