using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The cases in <c>testdata/retry/looks.json</c>: when Spruit looks for a token before a try, and how often it calls the credential. Each goes through the
/// library's own sign-in and request. Only the credential, the strategy, the clock and storage's answer are the test's. That the token goes out in the
/// request's header is a matter of <see cref="StorageSignInTests"/>.
/// </summary>
public sealed class LookCaseTests
{
    private static readonly JsonElement[] s_cases = [.. RetryCase.Read("looks.json")];

    /// <summary>The limit of each request in the cases.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(5);

    public static TheoryData<string> Names() => RetryCase.NamesOf(s_cases);

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => Names().Count.ShouldBeGreaterThanOrEqualTo(9);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task RunAsync_SharedCase_LooksForATokenAsWritten(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        JsonElement given = one.GetProperty("given");
        Player player = new(given);

        await player.PlayAsync();

        JsonNode expected = JsonNode.Parse(one.GetProperty("expected").GetRawText()).ShouldNotBeNull();
        player.Written().ToJsonString().ShouldBe(expected.ToJsonString());
        player.Fetches.ShouldBe(given.GetProperty("tokens").GetArrayLength());
    }

    /// <summary>Plays one case. It is the credential, the strategy and storage.</summary>
    private sealed class Player : TokenCredential, IRetryStrategy
    {
        /// <summary>When each token runs out, in milliseconds after the start. Null for never.</summary>
        private readonly int?[] _tokens;

        private readonly TimeSpan _wait;
        private readonly string? _breaker;

        /// <summary>The number of the fetch on which the strategy gives up. Null for none.</summary>
        private readonly int? _givesUpOn;
        private readonly JsonArray _calls = [];

        /// <summary>The time of the case.</summary>
        private TimeSpan _now;

        /// <summary>When the wait ends that the strategy has asked for before the request.</summary>
        private TimeSpan? _waitsUntil;

        /// <summary>The numbers that the fetches have for the strategy, in their order.</summary>
        private readonly List<long> _numbers = [];

        /// <summary>The one request that the breaker has let through, and that has not ended yet.</summary>
        private long? _picked;
        private string? _sent;

        /// <param name="given">The case.</param>
        public Player(JsonElement given)
        {
            _tokens = given.GetProperty("tokens").Deserialize<int?[]>().ShouldNotBeNull();
            _wait = TimeSpan.FromMilliseconds(given.GetProperty("wait").GetInt32());
            _breaker = given.TryGetProperty("breaker", out JsonElement breaker) ? breaker.GetString() : null;
            _givesUpOn = given.TryGetProperty("gives_up_on", out JsonElement fetch) ? fetch.GetInt32() : null;
        }

        public int Fetches { get; private set; }

        public RequestEnd End { get; private set; }

        public JsonObject Written() =>
            new()
            {
                ["calls"] = _calls.DeepClone(),
                ["sent"] = _sent is null ? null : int.Parse(_sent, CultureInfo.InvariantCulture),
                ["end"] = RetryCase.Snake<RequestEndReason>(End.Reason),
            };

        public async Task PlayAsync()
        {
            using RequestClock clock = new();
            StorageMemory hub = new();
            StorageSignIn signIn = new(this, hub, this, clock);
            StorageWork<int> work = new(
                RequestKind.ListFiles,
                new Uri("https://account.example/files"),
                signIn,
                (_, _) =>
                {
                    _sent.ShouldBeNull("the request goes out once");
                    _sent = signIn.Token;
                    return Task.FromResult(
                        new TryAnswer<StorageAnswer<int>>(new TryOutcome(null), new StorageAnswer<int>(1))
                    );
                }
            );
            RequestRun<StorageAnswer<int>> request = new(
                RequestKind.ListFiles,
                work,
                this,
                hub,
                s_limit,
                clock,
                TestContext.Current.CancellationToken
            );
            Task run = request.RunAsync();
            while (await clock.WaitsAnewAsync(run))
            {
                // The case's own wait, or the pause after a no. Any other is the time of a try, which is over at once here.
                if (clock.Due is { } due && (due == _waitsUntil || due == _now + RequestSteps.PauseAfterNo))
                {
                    clock.Now = _now = due;
                    clock.Fire();
                }
            }
            await run;
            End = request.Take().End;
        }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        )
        {
            int? until = _tokens[Fetches++];
            return new(
                new AccessToken(
                    RetryCase.Show(Fetches),
                    until is { } end ? RequestClock.Start + TimeSpan.FromMilliseconds(end) : DateTimeOffset.MaxValue
                )
            );
        }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            Note("wait_before", next);
            if (_breaker is "wait_before")
            {
                _picked ??= next.RequestNumber;
            }
            if (next.Kind is not RequestKind.GetToken)
            {
                _waitsUntil = _now + _wait;
                // Each case has one try. A second one would go on without end, since it can have no wait.
                return next.FailedTries == 0 ? _wait : null;
            }
            if (_numbers.IndexOf(next.RequestNumber) + 1 == _givesUpOn)
            {
                return null;
            }
            // A fetch that the case doesn't have ends the request. Else it would be tried for ever, since no time goes by for it.
            return Fetches < _tokens.Length ? TimeSpan.Zero : null;
        }

        public bool MaySend(RetryContext next)
        {
            if (_breaker is "may_send")
            {
                _picked ??= next.RequestNumber;
            }
            bool says = _breaker is null || _picked == next.RequestNumber;
            Note("may_send", next)["says"] = says;
            return says;
        }

        public void Ended(RetryContext what, TryResult result)
        {
            Note("ended", what)["result"] = RetryCase.Snake<TryResult>(result);
            if (_picked == what.RequestNumber)
            {
                _picked = null;
            }
        }

        private JsonObject Note(string call, RetryContext context)
        {
            JsonObject noted = new() { ["call"] = call };
            if (context.Kind is RequestKind.GetToken)
            {
                if (!_numbers.Contains(context.RequestNumber))
                {
                    _numbers.Add(context.RequestNumber);
                }
                noted["about"] = "fetch";
                noted["fetch"] = _numbers.IndexOf(context.RequestNumber) + 1;
            }
            else
            {
                noted["about"] = "request";
            }
            _calls.Add(noted);
            return noted;
        }
    }
}
