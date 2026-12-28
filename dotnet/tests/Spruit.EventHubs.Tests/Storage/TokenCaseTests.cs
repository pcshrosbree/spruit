using System.Text.Json;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The retry cases in <c>testdata/retry/</c> about the fetch of a token. Each goes through the sign-in that the reader uses, so it is the library that
/// looks at when a token runs out. Only the program's credential, its strategy and the clock are the test's.
/// </summary>
public sealed class TokenCaseTests
{
    private static readonly JsonElement[] s_cases =
    [
        .. RetryCase.Read("renewals.json"),
        .. RetryCase.Read("cases.json").Where(RetryCase.IsAboutAToken),
    ];

    public static TheoryData<string> Names() => RetryCase.NamesOf(s_cases);

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere()
    {
        Names().Count.ShouldBeGreaterThanOrEqualTo(42);
        RetryCase.Read("renewals.json").ShouldAllBe(one => RetryCase.IsAboutAToken(one));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task EnsureAsync_SharedCase_AsksTellsFetchesAndEndsAsWritten(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        using Player player = new(one.GetProperty("given"));

        string end = await player.PlayAsync();

        player.ShouldBeAsWritten(one, end);
    }

    /// <summary>Plays a case in the credential's place.</summary>
    private sealed class Player(JsonElement given) : CasePlayer(given, RequestKind.GetToken)
    {
        private const string OldToken = "the old one";

        private readonly TimeSpan? _oldTokenUntil = RetryCase.Time(given, "old_token_until");

        /// <summary>The case has begun. What comes before only fetches the old token.</summary>
        private bool _hasBegun;

        /// <summary>The credential is called on a thread of the pool, so the fetch can make its timer first.</summary>
        private readonly SemaphoreSlim _called = new(0);
        private bool _isToBeCalled;

        /// <summary>The strategy hears what came of each wait that it has granted. A request that leaves does not wait for that.</summary>
        private readonly SemaphoreSlim _told = new(0);
        private int _granted;

        /// <summary>When the last fetch began, and how many tries there had been before it.</summary>
        private TimeSpan _fetchBegan;
        private int _triesBefore;

        /// <summary>When the strategy had heard that the last fetch was answered. Null if it was asked about another one since, or has not heard that.</summary>
        private TimeSpan? _answeredAt;

        public async Task<string> PlayAsync()
        {
            StorageSignIn signIn = new(new Credential(this), Hub, this, Clock);
            if (_oldTokenUntil is not null)
            {
                // It is long enough before the case that the pause after a token with little time left is over.
                Clock.Now = TimeSpan.FromMinutes(-1);
                TokenResult old = await signIn
                    .EnsureAsync(null, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
                old.IsThere.ShouldBeTrue();
                signIn.Token.ShouldBe(OldToken);
                Clock.Now = TimeSpan.Zero;
                Clock.ForgetWaits();
            }
            else if (!Given.TryGetProperty("had_token", out JsonElement had) || had.GetBoolean())
            {
                Hub.TokenCame();
            }
            _hasBegun = true;

            Task<TokenResult> fetch = signIn.EnsureAsync(RetryCase.Time(Given, "limit"), Program.Token);
            await GoThroughAsync(fetch);

            await IsPlayedToTheEndAsync();
            for (int told = 0; told < _granted; told++)
            {
                await ComesAsync(_told);
            }
            return Show(await fetch, signIn);
        }

        private async Task<AccessToken> GetTokenAsync(CancellationToken stop)
        {
            if (!_hasBegun)
            {
                return new AccessToken(OldToken, RequestClock.Start + _oldTokenUntil.ShouldNotBeNull());
            }
            // The fetch hears of the outcome at once, and not only after a cancellation at the same moment.
            TaskCompletionSource<AccessToken> outcome = new();
            Sent sent = Send(outcome.Task, stop);
            string token = NameOf(Tries.Count);
            ComeToAnEnd(sent, () =>
            {
                sent.To = Clock.Now;
                return RetryCase.Has(sent.Script, "token")
                    ? outcome.TrySetResult(new AccessToken(token, EndOf(sent)))
                    : outcome.TrySetException(new InvalidOperationException("no token"));
            });
            _called.Release();
            return await outcome.Task;
        }

        protected override bool CancelsRightAfterAnOutcome => false;

        private static async Task ComesAsync(SemaphoreSlim what) =>
            (await what.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken)).ShouldBeTrue();

        protected override async Task HasBegunToWaitAsync()
        {
            if (_isToBeCalled)
            {
                _isToBeCalled = false;
                await ComesAsync(_called);
            }
        }

        private static string NameOf(int call) => $"token-{RetryCase.Show(call)}";

        private static DateTimeOffset EndOf(Sent sent) =>
            RetryCase.Time(sent.Script, "new_token_until") is { } until
                ? RequestClock.Start + until
                : DateTimeOffset.MaxValue;

        /// <summary>By the case itself, neither the last token nor the old one was good then. Only so may another fetch begin.</summary>
        private bool HadAllRunOut(TimeSpan at) => EndOf(Tries[^1]) <= RequestClock.Start + at && !(_oldTokenUntil > at);

        private string Show(TokenResult result, StorageSignIn signIn)
        {
            if (result.End is { } last)
            {
                if (
                    _answeredAt is { } at
                    && HadAllRunOut(at)
                    && last.Reason is (RequestEndReason.TimeIsUp or RequestEndReason.Cancelled)
                )
                {
                    // The token had run out, so another fetch began right then. It was over before the strategy could be asked.
                    (_fetchBegan, _triesBefore) = (at, Tries.Count);
                }
                // It is about the last fetch alone.
                (last.Elapsed, last.Tries).ShouldBe((Clock.Now - _fetchBegan, Tries.Count - _triesBefore));
            }
            (string outcome, string more) = result switch
            {
                { IsThere: true } when string.Equals(signIn.Token, OldToken, StringComparison.Ordinal) => (
                    "old_token",
                    ""
                ),
                { IsThere: true } => ("answered", "-"),
                { End: { Reason: RequestEndReason.Failed } end } => (
                    "not_tried_again",
                    RetryCase.Snake(end.LastFailure)
                ),
                { End: { Reason: RequestEndReason.GivenUp } end } => ("gave_up", RetryCase.Snake(end.LastFailure)),
                { End.Reason: RequestEndReason.TimeIsUp or RequestEndReason.WaitTooLong } => ("time_up", ""),
                { End: { Reason: RequestEndReason.StrategyThrew } end } => (
                    "threw",
                    end.Exception.ShouldNotBeNull().Message
                ),
                { End.Reason: RequestEndReason.Cancelled } => ("cancelled", ""),
                { End.Reason: RequestEndReason.Refused } => ("refused", ""),
                _ => ($"{result.End?.Reason}", ""),
            };
            bool isNew = outcome is "answered";
            result.HasRunOut.ShouldBe(isNew && EndOf(Tries[^1]) <= Clock.GetUtcNow());
            if (isNew)
            {
                signIn.Token.ShouldBe(NameOf(Tries.Count));
            }
            return $"{outcome} at {RetryCase.Show(Clock.Now)} after {RetryCase.Show(Tries.Count)}: {more}";
        }

        public override TimeSpan? WaitBefore(RetryContext next)
        {
            if (!_hasBegun)
            {
                return TimeSpan.Zero;
            }
            if (!Numbers.Contains(next.RequestNumber))
            {
                (_fetchBegan, _triesBefore) = (Clock.Now, Tries.Count);
            }
            _answeredAt = null;
            TimeSpan? wait = base.WaitBefore(next);
            _granted += wait is null ? 0 : 1;
            return wait;
        }

        public override bool MaySend(RetryContext next)
        {
            if (_hasBegun)
            {
                _isToBeCalled = base.MaySend(next);
                return _isToBeCalled;
            }
            return true;
        }

        public override void Ended(RetryContext what, TryResult result)
        {
            if (!_hasBegun)
            {
                return;
            }
            try
            {
                base.Ended(what, result);
                _answeredAt = result is TryResult.Answered ? Clock.Now : null;
                if (CancelAt <= Clock.Now)
                {
                    // It comes at the moment of the outcome, and just after it. The fetch could be over before the player gets to it.
                    Program.Cancel();
                }
            }
            finally
            {
                _told.Release();
            }
        }

        public override void Dispose()
        {
            base.Dispose();
            _called.Dispose();
            _told.Dispose();
        }

        private sealed class Credential(Player player) : TokenCredential
        {
            public override AccessToken GetToken(
                TokenRequestContext requestContext,
                CancellationToken cancellationToken
            ) => throw new NotSupportedException("Spruit must not block a thread.");

            public override async ValueTask<AccessToken> GetTokenAsync(
                TokenRequestContext requestContext,
                CancellationToken cancellationToken
            ) => await player.GetTokenAsync(cancellationToken);
        }
    }
}
