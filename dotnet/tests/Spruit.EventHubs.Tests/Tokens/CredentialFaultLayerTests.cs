using System.Collections.Concurrent;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Retries;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Tokens;

/// <summary>
/// A test can make the program's sign-in fail, and the hub takes that for a real failure (decision 0118, points 1 to 3). The sign-in to storage
/// stands for every service here.
/// </summary>
public sealed class CredentialFaultLayerTests
{
    private const string Demand =
        "WWW-Authenticate: Bearer authorization_uri=https://login.example/00000000-0000-0000-0000-00000000002a/oauth2/authorize resource_id=https://storage.azure.com\r\n";

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StorageSignIn SignIn(TokenCredential credential, StorageMemory hub, TimeProvider? clock = null) =>
        new(credential, hub, Backoff.Default, clock ?? TimeProvider.System);

    /// <summary>
    /// A token that was refused or thrown away has never come. So the hub does not remember one, and does not try again as it would after a
    /// first success.
    /// </summary>
    /// <param name="fault">What happens.</param>
    /// <param name="asked">How often the program's credential is asked.</param>
    [Theory]
    [InlineData(RequestFault.Refuse, 0)]
    [InlineData(RequestFault.CutOff, 1)]
    public async Task EnsureAsync_FaultAtTheFirstToken_IsAFailureLikeARealOne(RequestFault fault, int asked)
    {
        ScriptedCredential program = new();
        StorageMemory hub = new();
        StorageSignIn signIn = SignIn(new CredentialFaultLayer(program, (_, _) => fault), hub);

        TokenResult result = await signIn.EnsureAsync(null, Cancel).WaitAsync(s_longEnough, Cancel);

        (result.IsThere, result.End?.LastFailure, result.End?.Tries).ShouldBe((false, RetryFailure.NoToken, 1));
        (hub.HasHadToken, signIn.Token, program.Asked.Count).ShouldBe((false, null, asked));
    }

    [Fact]
    public async Task EnsureAsync_TokenIsDelayed_WaitsAndGoesOn()
    {
        ScriptedCredential program = new();
        StorageMemory hub = new();
        CredentialFaultLayer layer = new(program, (_, _) => RequestFault.Delay);
        StorageSignIn signIn = SignIn(layer, hub);

        Task<TokenResult> fetch = signIn.EnsureAsync(null, Cancel);
        await layer.Holds.WaitAsync(s_longEnough, Cancel);
        (fetch.IsCompleted, program.Asked.Count).ShouldBe((false, 0));

        layer.LetThrough();
        (await fetch.WaitAsync(s_longEnough, Cancel)).IsThere.ShouldBeTrue();
        (hub.HasHadToken, signIn.Token).ShouldBe((true, "token-1"));
    }

    /// <summary>The program's credential has given a token, and nobody ever hears of it. The layer does not stand in the way of the end.</summary>
    [Fact]
    public async Task EnsureAsync_TokenIsLost_NobodyHearsOfItAndTheFetchCanBeGivenUp()
    {
        ScriptedCredential program = new();
        StorageMemory hub = new();
        CredentialFaultLayer layer = new(program, (_, _) => RequestFault.LoseReply);
        StorageSignIn signIn = SignIn(layer, hub);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        Task<TokenResult> fetch = signIn.EnsureAsync(null, stop.Token);
        await layer.Holds.WaitAsync(s_longEnough, Cancel);
        (fetch.IsCompleted, program.Asked.Count).ShouldBe((false, 1));
        await stop.CancelAsync();

        TokenResult result = await fetch.WaitAsync(s_longEnough, Cancel);
        (result.IsThere, result.End?.Reason).ShouldBe((false, RequestEndReason.Cancelled));
        (hub.HasHadToken, signIn.Token).ShouldBe((false, null));
    }

    /// <summary>The sign-in service is down while the old token is still good. So the read goes on with that.</summary>
    [Fact]
    public async Task EnsureAsync_FaultAtARenewal_TheOldTokenStays()
    {
        using RequestClock clock = new();
        ScriptedCredential program = new(
            (call, _) =>
                Task.FromResult(ScriptedCredential.Numbered(call, RequestClock.Start + TimeSpan.FromMinutes(10)))
        );
        int calls = 0;
        CredentialFaultLayer layer = new(program, (_, call) =>
        {
            calls = call;
            return call == 1 ? RequestFault.None : RequestFault.Refuse;
        });
        StorageSignIn signIn = SignIn(layer, new StorageMemory(), clock);
        await signIn.EnsureAsync(null, Cancel).WaitAsync(s_longEnough, Cancel);
        clock.Now = TimeSpan.FromMinutes(6);

        TokenResult result = await signIn.EnsureAsync(null, Cancel).WaitAsync(s_longEnough, Cancel);

        (result.IsThere, result.End?.Reason).ShouldBe((true, RequestEndReason.NotNeeded));
        // Otherwise the strategy could have held the attempt back, and nobody would have asked.
        (calls, result.End?.Tries, result.End?.LastFailure).ShouldBe((2, 1, RetryFailure.NoToken));
        (signIn.Token, program.Asked.Count).ShouldBe(("token-1", 1));
    }

    /// <summary>Storage demands a sign-in in the middle of a try. That call goes through the same place, and the layer knows what it is for.</summary>
    /// <param name="fault">What happens to that call.</param>
    /// <param name="asked">How often the program's credential is asked in all.</param>
    [Theory]
    [InlineData(RequestFault.Refuse, 1)]
    [InlineData(RequestFault.CutOff, 2)]
    public async Task ListAsync_FaultAtTheTokenThatStorageDemands_FailsForWantOfAToken(RequestFault fault, int asked)
    {
        ConcurrentQueue<(string Scope, int Call)> seen = new();
        ScriptedCredential program = new();
        CredentialFaultLayer layer = new(program, (scope, call) =>
        {
            seen.Enqueue((scope, call));
            return call == 1 ? RequestFault.None : fault;
        });
        await using StorageServer server = new(_ => ServerAnswer.Of(401, headers: Demand));
        using HttpClient connection = ToServer.Client(server.Port);
        StorageContainer container = new(
            new Uri("https://account.example/files"),
            await SignedIn.WithAsync(layer).WaitAsync(s_longEnough, Cancel),
            connection,
            TimeProvider.System
        );

        TryAnswer<StorageAnswer<ListingPage>> answer = await container
            .ListAsync("", null, null, new Quiet(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        (answer.Outcome.Failure, server.Requests.Count, program.Asked.Count).ShouldBe((RetryFailure.NoToken, 1, asked));
        seen.ShouldBe([("https://storage.azure.com/.default", 1), ("https://storage.azure.com/.default", 2)]);
    }

    /// <summary>A real failure goes before the planned one, and comes at once.</summary>
    [Theory]
    [InlineData(RequestFault.CutOff)]
    [InlineData(RequestFault.LoseReply)]
    public async Task GetTokenAsync_CredentialFailsByItself_ThatComesOut(RequestFault fault)
    {
        InvalidOperationException real = new("made up");
        CredentialFaultLayer layer = new(
            new ScriptedCredential((_, _) => Task.FromException<AccessToken>(real)),
            (_, _) => fault
        );

        Exception thrown = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await layer
                .GetTokenAsync(new TokenRequestContext(["made-up"]), Cancel)
                .AsTask()
                .WaitAsync(s_longEnough, Cancel)
        );

        thrown.ShouldBeSameAs(real);
    }

    /// <summary>An empty token is none, and Spruit says so at once. The layer must not turn that into a wait.</summary>
    [Theory]
    [InlineData(RequestFault.CutOff)]
    [InlineData(RequestFault.LoseReply)]
    public async Task GetTokenAsync_CredentialGivesAnEmptyToken_ThatComesOut(RequestFault fault)
    {
        CredentialFaultLayer layer = new(
            new ScriptedCredential((_, _) => Task.FromResult(default(AccessToken))),
            (_, _) => fault
        );

        AccessToken token = await layer
            .GetTokenAsync(new TokenRequestContext(["made-up"]), Cancel)
            .AsTask()
            .WaitAsync(s_longEnough, Cancel);

        token.Token.ShouldBeNull();
    }

    /// <summary>
    /// The layer holds the call, and stands in nobody's way who gives it up. Spruit would go on without its answer, so this looks at the layer
    /// alone. The credential here answers at once, so all that can go on has gone on when the call comes back.
    /// </summary>
    /// <param name="fault">What holds it.</param>
    /// <param name="asked">How often the program's credential is asked.</param>
    [Theory]
    [InlineData(RequestFault.Delay, 0)]
    [InlineData(RequestFault.LoseReply, 1)]
    public async Task GetTokenAsync_GivenUpWhileItIsHeld_Ends(RequestFault fault, int asked)
    {
        ScriptedCredential program = new();
        CredentialFaultLayer layer = new(program, (_, _) => fault);
        using CancellationTokenSource stop = new();

        Task<AccessToken> call = layer.GetTokenAsync(new TokenRequestContext(["made-up"]), stop.Token).AsTask();
        (call.IsCompleted, layer.Holds.IsCompleted, program.Asked.Count).ShouldBe((false, true, asked));
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(s_longEnough, Cancel));
        program.Asked.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task GetTokenAsync_LetThroughAndGivenUp_AsksNobody()
    {
        ScriptedCredential program = new();
        CredentialFaultLayer layer = new(program, (_, _) => RequestFault.Delay);
        layer.LetThrough();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await layer.GetTokenAsync(new TokenRequestContext(["made-up"]), new CancellationToken(canceled: true))
        );

        program.Asked.ShouldBeEmpty();
    }

    /// <summary>Nobody asks here how long the silence is.</summary>
    private sealed class Quiet : ITryReport
    {
        public void BeginAnew() { }

        public void StandStill() { }

        public void Holds(int bytes) { }
    }
}
