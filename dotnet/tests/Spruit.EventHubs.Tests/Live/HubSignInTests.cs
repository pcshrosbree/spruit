using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tokens;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.
#pragma warning disable CA2201 // They stand for a lack of memory. Only the runtime throws a real one.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What an opening does about its token: before the strategy is asked, and within the try. The clock stands still.</summary>
public sealed class HubSignInTests
{
    private readonly SignInStage _stage = new();

    private static CancellationToken Cancel => SignInStage.Cancel;

    private static HubTokenResult Failed(HubEndingKind kind, long connection = 1) =>
        new(new HubEnding(kind, HubStep.SignIn, Connection: connection));

    /// <summary>What the stage's own hub says carries no connection.</summary>
    private static HubTokenResult Said(HubEndingKind kind) => new(new HubEnding(kind, HubStep.SignIn));

    [Fact]
    public async Task EnsureAsync_NoTokenYet_AsksForEventHubsAndTellsTheMemory()
    {
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        AskedForToken asked = await _stage.AskedAsync();
        _stage.Memory.HasHadToken.ShouldBeFalse();
        asked.Give("one", 3600);

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);

        (fetch.IsThere, fetch.LacksMemory, fetch.End?.Reason).ShouldBe((true, false, RequestEndReason.Answered));
        asked.Context.Scopes.ShouldBe(["https://eventhubs.azure.net/.default"]);
        (use.Token?.Token.Token, use.IsFetched, _stage.Memory.HasHadToken).ShouldBe(("one", true, true));
        _stage.Heard.ShouldBe(["GetToken 0", "Answered"]);
    }

    /// <summary>Before an opening, a token is enough until it runs out. The renewal looks at the five minutes.</summary>
    [Theory]
    [InlineData(3599, 1)]
    [InlineData(3600, 2)]
    public async Task EnsureAsync_TokenIsHeld_IsEnoughUntilItRunsOut(int seconds, int calls)
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        _stage.At(seconds);
        HubTokenUse use = new();

        Task<TokenFetch> looking = _stage.SignIn.EnsureAsync(use, null, Cancel);
        if (calls > 1)
        {
            (await _stage.AskedAsync()).Give("two", 7200);
        }

        (await SignInStage.SoonAsync(looking)).IsThere.ShouldBeTrue();
        (_stage.Asked, use.IsFetched, use.Token?.Token.Token).ShouldBe((calls, calls > 1, calls > 1 ? "two" : "one"));
    }

    /// <summary>The credential gives only tokens that have run out. One more fetch, and then the hub decides. A look after a wait fetches nothing.</summary>
    [Fact]
    public async Task EnsureAsync_TokenHasRunOutWhenItComes_IsFetchedOnceMoreAndGoesOut()
    {
        _stage.At(100);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        (await _stage.AskedAsync()).Give("two", 60);

        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        (await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel))).ShouldBe(new TokenFetch(true));

        (_stage.Asked, use.Token?.Token.Token, use.IsFetched).ShouldBe((2, "two", true));
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);
        WentOut sent = await line.NextAsync();
        sent.Token.ShouldBe("two");
        sent.Take();
        (await opening).IsTaken.ShouldBeTrue();
    }

    /// <summary>
    /// The first token has run out when it comes, and one more is fetched. A second opening joins only that fetch, and its token has run out too. The first opening
    /// goes out with it. For the second one, it is the first such token, so it has one more fetched for itself.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_JoinsOnlyAtTheSecondFetch_FetchesOnceMoreForItself()
    {
        _stage.At(100);
        HubTokenUse first = new();
        HubTokenUse late = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(first, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        AskedForToken second = await _stage.AskedAsync();
        Task<TokenFetch> joining = _stage.SignIn.EnsureAsync(late, null, Cancel);

        second.Give("two", 60);

        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        (first.Token?.Token.Token).ShouldBe("two");
        (await _stage.AskedAsync()).Give("three", 70);
        (await SignInStage.SoonAsync(joining)).IsThere.ShouldBeTrue();
        (late.Token?.Token.Token, _stage.Asked).ShouldBe(("three", 3));
    }

    /// <summary>
    /// A try has chosen the token that a renewal had just brought, and waits. Meanwhile the hub refuses that one to the renewal, and the old one has run out. It was
    /// not fetched for this try, and nobody holds it any more. So another one is fetched.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_TheChosenOneWasInVainMeanwhile_FetchesAnother()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut renewed = await all[0].Line.NextAsync();
        _stage.At(3600);
        HubTokenUse use = await _stage.WithTheHeldOneAsync();
        (use.Token?.Token.Token).ShouldBe("two");
        renewed.Refuse();
        await _stage.IsOverAsync(all[0].Seat);

        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);

        (await _stage.AskedAsync()).Give("three", 7300);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token).ShouldBe("three");
    }

    /// <summary>
    /// An opening has fetched a token and waits. The last receiver goes, so nobody holds that token any more. It was fetched for this try and is good, so the opening
    /// goes on with it, and nobody is asked.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_NobodyHoldsItsOwnOneAnyMore_GoesOnWithIt()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        _stage.At(3600);
        HubTokenUse use = await _stage.WithAFetchedOneAsync("two", 7200);
        all[0].Receiving.Dispose();
        int asked = _stage.Asked;
        _stage.SignIn.HasTakenHeld(new HubTokenUse()).ShouldBeFalse();

        TokenFetch fetch = await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel));

        (fetch, use.Token?.Token.Token, _stage.Asked).ShouldBe((new TokenFetch(IsThere: true), "two", asked));
    }

    /// <summary>
    /// One token had run out when it came, and then the try took a good one of another. That is not all that it may ask for: if the hub refuses the good one, the
    /// credential is asked again.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OneHadRunOutBeforeAndAnotherIsRefused_AsksAgain()
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("good", 3600);
        HubTokenUse use = new();
        use.TakeFetched(RunOut("old", 50), hadRunOut: true);
        (await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel))).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token, use.HasAskedAgain).ShouldBe(("good", false));
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);

        (await line.NextAsync()).Refuse();

        (await _stage.AskedAsync()).Give("own", 7200);
        WentOut last = await line.NextAsync();
        last.Token.ShouldBe("own");
        last.Take();
        (await opening).IsTaken.ShouldBeTrue();
    }

    /// <summary>
    /// The try took the held token while it was good, and it runs out before the hand-over. This connection has taken that very token, so nothing goes out: that is
    /// only for a token that had run out when it came.
    /// </summary>
    [Fact]
    public async Task SignInAsync_TheHeldOneRunsOutBeforeTheHandOver_IsNotNeededWhereItWasTaken()
    {
        await _stage.WithAFetchedOneAsync("one", 100);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await first;
        HubTokenUse use = await _stage.WithTheHeldOneAsync();
        _stage.At(100);

        (await _stage.OpenAsync(seat, use)).IsTaken.ShouldBeTrue();

        (line.Count, _stage.Asked).ShouldBe((1, 1));
    }

    /// <summary>
    /// One token had run out when it came, and then the try took a good one of another, which has run out by now as well. The next one that has run out when it comes is
    /// the first in a row again, so one more is fetched.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AGoodOneOfAnotherCameInBetween_CountsAnew()
    {
        await _stage.WithAFetchedOneAsync("good", 100);
        HubTokenUse use = new();
        use.TakeFetched(RunOut("old", -50), hadRunOut: true);
        await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel));
        (use.Token?.Token.Token).ShouldBe("good");
        _stage.At(100);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("two", 90);

        (await _stage.AskedAsync()).Give("three", 95);

        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token, _stage.Asked).ShouldBe(("three", 3));
    }

    /// <summary>
    /// The hub refuses the token in the middle of a try, and the credential then gives two that have run out. This connection had taken one that ended later, and that is
    /// over too. The second one goes out all the same, and the hub decides.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OwnOneHasRunOutBeforeTheTakenOne_GoesOut()
    {
        HubTokenUse early = await _stage.WithAFetchedOneAsync("long", 500);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, early);
        (await line.NextAsync()).Take();
        await first;
        _stage.At(600);
        await _stage.WithAFetchedOneAsync("one", 3600);
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("a", 440);
        (await _stage.AskedAsync()).Give("b", 450);

        WentOut last = await line.NextAsync();

        last.Token.ShouldBe("b");
        last.Take();
        (await opening).IsTaken.ShouldBeTrue();
    }

    private static HubToken RunOut(string token, double until) =>
        new(new AccessToken(token, DateTimeOffset.UnixEpoch.AddSeconds(until)));

    /// <summary>Before there was a token for the live hub, a failure ends the fetch without a question. A token for storage doesn't count.</summary>
    [Theory]
    [InlineData(false, nameof(RequestEndReason.Failed))]
    [InlineData(true, nameof(RequestEndReason.GivenUp))]
    public async Task EnsureAsync_CredentialFails_SaysHowTheFetchEnded(bool hasHadOne, string reason)
    {
        if (hasHadOne)
        {
            await _stage.WithAFetchedOneAsync("one", 3600);
            _stage.At(3600);
        }
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Fail();

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);

        fetch.LacksMemory.ShouldBeFalse();
        (fetch.IsThere, fetch.End?.Reason, fetch.End?.LastFailure).ShouldBe(
            (false, Enum.Parse<RequestEndReason>(reason), RetryFailure.NoToken)
        );
        use.Token.ShouldBeNull();
    }

    /// <summary>
    /// The token was good when it came, and ran out while the strategy let the try wait. The next one has run out when it comes. It is the first such one, so
    /// one more is fetched.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_GoodOneRunsOutDuringTheWait_CountsOnlyThoseThatCameTooLate()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 100);
        _stage.At(100);
        Task<TokenFetch> again = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("two", 90);

        (await _stage.AskedAsync()).Give("three", 95);

        (await SignInStage.SoonAsync(again)).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token, _stage.Asked).ShouldBe(("three", 3));
    }

    /// <summary>A good token came between two that had run out. So the second of those is again the first one in a row, and is fetched once more.</summary>
    [Fact]
    public async Task EnsureAsync_GoodOneCameInBetween_CountsAnew()
    {
        _stage.At(100);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        (await _stage.AskedAsync()).Give("two", 200);
        await SignInStage.SoonAsync(fetching);
        _stage.At(200);
        Task<TokenFetch> again = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("three", 190);

        (await _stage.AskedAsync()).Give("four", 195);

        (await SignInStage.SoonAsync(again)).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token).ShouldBe("four");
    }

    /// <summary>
    /// The hub took a token on this connection, and that has run out. Then the credential gives two that have run out as well, and earlier. The hub decides
    /// about the second one all the same: this machine's clock can be wrong.
    /// </summary>
    [Fact]
    public async Task SignInAsync_FetchedOneHasRunOutEarlierThanTheTakenOne_GoesOut()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await first;
        _stage.At(3700);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("two", 3500);
        (await _stage.AskedAsync()).Give("three", 3550);
        await SignInStage.SoonAsync(fetching);

        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);

        WentOut sent = await line.NextAsync();
        sent.Token.ShouldBe("three");
        sent.Refuse();
        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
    }

    /// <summary>The credential keeps its token and gives the same one twice, and that has run out. The hub decides about it all the same.</summary>
    [Fact]
    public async Task SignInAsync_FetchedOneIsTheTakenOneAndHasRunOut_GoesOut()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await first;
        _stage.At(3700);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 3600);
        (await _stage.AskedAsync()).Give("one", 3600);
        await SignInStage.SoonAsync(fetching);

        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);

        WentOut sent = await line.NextAsync();
        sent.Token.ShouldBe("one");
        sent.Refuse();
        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
    }

    /// <summary>
    /// The try is over while the credential is asked in its middle, and what that gives has run out. Nobody waits for a token any more, so it is not asked
    /// once more.
    /// </summary>
    [Theory]
    [InlineData("given up")]
    [InlineData("connection")]
    [InlineData("hub")]
    public async Task SignInAsync_OverWhileItAsks_AsksNotOnceMore(string what)
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), stop.Token);
        WentOut sent = await line.NextAsync();
        _stage.GivesAtOnce = 50;
        _stage.OnAsked = () =>
        {
            switch (what)
            {
                case "given up":
                    stop.Cancel();
                    break;
                case "connection":
                    seat.End(HubEndingKind.Other);
                    break;
                default:
                    _stage.SignIn.Close();
                    break;
            }
        };

        sent.Refuse();

        (await opening).IsTaken.ShouldBeFalse();
        _stage.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The hub is closed, or the try given up, before the try looks at the refusal. Then nobody asks the credential any more. A try that asked all the same
    /// would do it on another thread and stop it at once, so that it is up to the threads whether the credential hears of it. That's why it happens many times.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_OverBeforeItAsks_AsksNobody(bool givesUp)
    {
        SignInStage[] all = [.. Enumerable.Range(0, 200).Select(_ => new SignInStage())];
        foreach (SignInStage stage in all)
        {
            await stage.WithAFetchedOneAsync("one", 3600);
            (HubSeat seat, _) = stage.Connection();
            HubTokenUse use = await stage.WithTheHeldOneAsync();
            using CancellationTokenSource stop = new();
            lock (stage.SignIn.Gate)
            {
                use.Token.ShouldNotBeNull().IsRefused = true;
            }
            stage.OnTryTime = () =>
            {
                if (givesUp)
                {
                    stop.Cancel();
                }
                else
                {
                    stage.SignIn.Close();
                }
            };

            (await stage.OpenAsync(seat, use, stop.Token)).ShouldBe(Failed(HubEndingKind.GivenUp));

            // What was put on another thread before gets its turn.
            await Task.Run(static () => { }, Cancel);
            stage.TryTime.ShouldBe(["still", "on"]);
        }

        all.ShouldAllBe(static stage => stage.Asked == 1);
    }

    /// <summary>The hub is closed while a try waits that has a token which has run out. It does not go on with that one.</summary>
    [Fact]
    public async Task EnsureAsync_ClosedAfterTwoHaveRunOut_IsNotThere()
    {
        _stage.At(100);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        (await _stage.AskedAsync()).Give("two", 60);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();

        _stage.SignIn.Close();

        (await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel))).IsThere.ShouldBeFalse();
    }

    [Fact]
    public async Task EnsureAsync_CredentialLacksMemory_SaysSo()
    {
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, Cancel);
        (await _stage.AskedAsync()).Fail(new OutOfMemoryException());

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);

        (fetch.IsThere, fetch.LacksMemory).ShouldBe((false, true));
    }

    [Fact]
    public async Task EnsureAsync_TimeIsUp_EndsThePart()
    {
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), TimeSpan.FromSeconds(20), Cancel);
        await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(20);

        _stage.At(20);

        ((await SignInStage.SoonAsync(fetching)).End?.Reason).ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The first token has run out when it comes, so one more is fetched. That one has only the rest of the try's time.</summary>
    [Fact]
    public async Task EnsureAsync_SecondFetch_HasTheRestOfTheTime()
    {
        _stage.At(100);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), TimeSpan.FromSeconds(20), Cancel);
        AskedForToken first = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(120);
        _stage.At(115);
        first.Give("one", 50);
        await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(120);

        _stage.At(120);

        ((await SignInStage.SoonAsync(fetching)).End?.Reason).ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>
    /// A try may send its second token although that has run out. While the strategy lets it wait, the hub refuses that very token at another opening. So it is
    /// no longer enough, and one more is fetched.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_LastOneIsRefusedDuringTheWait_IsFetchedAgain()
    {
        _stage.At(100);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        (await _stage.AskedAsync()).Give("two", 60);
        await SignInStage.SoonAsync(fetching);
        lock (_stage.SignIn.Gate)
        {
            use.Token.ShouldNotBeNull().IsRefused = true;
        }

        Task<TokenFetch> again = _stage.SignIn.EnsureAsync(use, null, Cancel);

        (await _stage.AskedAsync()).Give("three", 3600);
        (await SignInStage.SoonAsync(again)).IsThere.ShouldBeTrue();
        use.Token.Token.Token.ShouldBe("three");
    }

    /// <summary>
    /// Two tokens had run out when they came. Then another opening brings a good one, and this try takes that. It runs out during the wait, and is no token that
    /// may go out all the same.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_GoodOneOfAnotherRunsOutDuringTheWait_IsFetchedAgain()
    {
        _stage.At(100);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 50);
        (await _stage.AskedAsync()).Give("two", 60);
        await SignInStage.SoonAsync(fetching);
        await _stage.WithAFetchedOneAsync("three", 200);
        await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(use, null, Cancel));
        (use.Token?.Token.Token).ShouldBe("three");
        _stage.At(200);

        Task<TokenFetch> again = _stage.SignIn.EnsureAsync(use, null, Cancel);

        (await _stage.AskedAsync()).Give("four", 3600);
        (await SignInStage.SoonAsync(again)).IsThere.ShouldBeTrue();
        (use.Token?.Token.Token).ShouldBe("four");
    }

    /// <summary>Two tries fetch together, and both have fetched their token then.</summary>
    [Fact]
    public async Task EnsureAsync_TwoAtTheSameTime_ShareOneFetch()
    {
        HubTokenUse one = new();
        HubTokenUse two = new();
        Task<TokenFetch> first = _stage.SignIn.EnsureAsync(one, null, Cancel);
        Task<TokenFetch> second = _stage.SignIn.EnsureAsync(two, null, Cancel);
        (await _stage.AskedAsync()).Give("one", 3600);

        await SignInStage.SoonAsync(Task.WhenAll(first, second));

        (_stage.Asked, one.IsFetched, two.IsFetched).ShouldBe((1, true, true));
        two.Token.ShouldBeSameAs(one.Token);
    }

    /// <summary>One hand-over covers all partitions of the hub on a connection. Another connection needs one of its own.</summary>
    [Fact]
    public async Task SignInAsync_ConnectionHasTheToken_SendsNothing()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);
        WentOut sent = await line.NextAsync();
        sent.Take();
        (await opening).IsTaken.ShouldBeTrue();

        (await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())).IsTaken.ShouldBeTrue();
        // That call is over, so nobody gives it up.
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        seat.Current.ShouldBeNull();
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Take();

        (await elsewhere).IsTaken.ShouldBeTrue();
        (line.Count, another.Count, _stage.Asked).ShouldBe((1, 1, 1));
    }

    /// <summary>Many partitions open at once on one connection. One token goes out, and all hear what comes of it.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(nameof(HubEndingKind.Other))]
    [InlineData(nameof(HubEndingKind.NotFound))]
    public async Task SignInAsync_ManyAtTheSameTime_ShareOneHandOver(string? kind)
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult>[] openings = new Task<HubTokenResult>[5];
        for (int i = 0; i < openings.Length; i++)
        {
            openings[i] = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        }
        WentOut sent = await line.NextAsync();
        if (kind is null)
        {
            sent.Take();
        }
        else
        {
            sent.Refuse(Enum.Parse<HubEndingKind>(kind));
        }

        HubTokenResult[] results = await SignInStage.SoonAsync(Task.WhenAll(openings));

        results.ShouldAllBe(one =>
            one == (kind == null ? new HubTokenResult(null) : Said(Enum.Parse<HubEndingKind>(kind)))
        );
        line.Count.ShouldBe(1);
        // A refusal of the hub's own is a failed try like any other, and says nothing about the token.
        _stage.SignIn.Rules.Held.ShouldNotBeNull();
    }

    [Fact]
    public async Task SignInAsync_RefusedAndFetchedForThisTry_Ends()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);

        (await line.NextAsync()).Refuse();

        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count, _stage.SignIn.Rules.Held).ShouldBe((1, 1, null));
        _stage.TryTime.ShouldBeEmpty();
    }

    /// <summary>
    /// The hub refuses an older token. The try gets another one, and the strategy hears nothing of it. Its time stands still meanwhile. Once the hub has
    /// taken that one, all others use it too.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OlderTokenIsRefused_AnotherOneGoesOutAndIsHeld()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        string[] heard = [.. _stage.Heard];
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        _stage.TryTime.ShouldBe(["still"]);
        asked.Give("two", 7200);
        WentOut second = await line.NextAsync();
        _stage.TryTime.ShouldBe(["still", "on"]);
        _stage.SignIn.Rules.Held.ShouldBeNull();
        second.Token.ShouldBe("two");
        second.Take();

        (await opening).IsTaken.ShouldBeTrue();

        _stage.Heard.ShouldBe(heard);
        HubTokenUse next = await _stage.WithTheHeldOneAsync();
        (next.Token?.Token.Token, next.IsFetched).ShouldBe(("two", false));
        using HubReceiving receiving = seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(6900);
        (await _stage.AskedAsync()).At.ShouldBe(6900);
    }

    [Fact]
    public async Task SignInAsync_SecondOneIsRefusedToo_EndsWithoutAThird()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);

        (await line.NextAsync()).Refuse();

        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count).ShouldBe((2, 2));
    }

    /// <summary>In the middle of a try too, a token that has run out is fetched once more, and then the hub decides.</summary>
    [Fact]
    public async Task SignInAsync_RefusedAndTheNextOnesHaveRunOut_AsksTwiceAndHandsOver()
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 50);
        (await _stage.AskedAsync()).Give("three", 60);

        WentOut last = await line.NextAsync();
        last.Token.ShouldBe("three");
        last.Refuse();

        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count).ShouldBe((3, 2));
    }

    /// <summary>The fetch in the middle of the try fails. The refused token does not go out again on the next try.</summary>
    [Fact]
    public async Task SignInAsync_RefusedAndTheFetchFails_TheNextTryFetches()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Fail();
        (await opening).ShouldBe(Failed(HubEndingKind.NoToken));
        _stage.TryTime.ShouldBe(["still", "on"]);

        Task<HubTokenResult> next = _stage.OpenAsync(seat, await _stage.WithAFetchedOneAsync("two", 7200));

        (await line.NextAsync()).Token.ShouldBe("two");
        next.IsCompleted.ShouldBeFalse();
    }

    /// <summary>After an ordinary failure of the credential, one of the try's own time comes out. Only a lack of memory goes before it.</summary>
    [Fact]
    public async Task SignInAsync_RefusedAndNoTokenAndTheTimeFails_SaysThatTheTimeFailed()
    {
        InvalidOperationException ofTheTime = new("made up");
        _stage.OnTryGoesOn = () => throw ofTheTime;
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();

        (await _stage.AskedAsync()).Fail();

        (await Should.ThrowAsync<InvalidOperationException>(opening)).ShouldBeSameAs(ofTheTime);
    }

    /// <summary>It says so also if the time of the try can't go on again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_RefusedAndTheFetchLacksMemory_SaysSo(bool doesTheTimeFailToo)
    {
        if (doesTheTimeFailToo)
        {
            _stage.OnTryGoesOn = static () => throw new InvalidOperationException("made up");
        }
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();

        AskedForToken asked = await _stage.AskedAsync();
        asked.Fail(new OutOfMemoryException());

        (await opening).ShouldBe(new HubTokenResult(null, LacksMemory: true));
        _stage.TryTime.ShouldBe(["still", "on"]);
        // Memory can have been lacking to wait for it. So it is told in any case.
        asked.Stop.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>What the credential gives for this try goes out, also if another opening has brought a token meanwhile. Then all others use it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_RefusedAndAsked_HandsOverWhatWasFetchedForIt(bool anotherComesMeanwhile)
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        HubTokenUse late = await _stage.WithTheHeldOneAsync();
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        if (anotherComesMeanwhile)
        {
            await _stage.WithAFetchedOneAsync("another", 7200);
        }
        asked.Give("two", 9000);
        WentOut second = await line.NextAsync();
        second.Token.ShouldBe("two");
        second.Take();
        (await opening).IsTaken.ShouldBeTrue();
        // It has answered, so nobody tells it to stop.
        asked.Stop.IsCancellationRequested.ShouldBeFalse();
        int before = _stage.Asked;

        // This one had chosen the refused token before.
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, late);

        (await another.NextAsync()).Token.ShouldBe("two");
        _stage.Asked.ShouldBe(before);
        elsewhere.IsCompleted.ShouldBeFalse();
    }

    /// <summary>The hub refuses an old token when a new one is held already. The try takes that one, and nobody asks the credential.</summary>
    [Fact]
    public async Task SignInAsync_RefusedWhenAnotherOneIsHeldAlready_FetchesNothing()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> slow = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut old = await line.NextAsync();
        Task<HubTokenResult> quick = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        (await another.NextAsync()).Take();
        (await quick).IsTaken.ShouldBeTrue();

        old.Refuse();

        WentOut next = await line.NextAsync();
        next.Token.ShouldBe("two");
        next.Take();
        (await slow).IsTaken.ShouldBeTrue();
        _stage.Asked.ShouldBe(2);
        // The first try's time stood still for its fetch, and the second one's never did.
        _stage.TryTime.ShouldBe(["still", "on"]);
    }

    /// <summary>
    /// The hub refuses the old token, and then one that another opening has brought. That one was not fetched for this try, so it does not end the
    /// read: the credential is asked, once. It is asked even if yet another token is held by then, so no more than three go out.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_TokenOfAnotherIsRefusedToo_AsksOnce(bool isTaken)
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        (HubSeat third, StageLine quick) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        Task<HubTokenResult> first = _stage.OpenAsync(third, await _stage.WithTheHeldOneAsync());
        (await quick.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        (await quick.NextAsync()).Take();
        (await first).IsTaken.ShouldBeTrue();
        (await line.NextAsync()).Refuse();
        WentOut second = await line.NextAsync();
        second.Token.ShouldBe("two");
        (await another.NextAsync()).Refuse();
        (await another.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("three", 8000);
        (await another.NextAsync()).Take();
        (await elsewhere).IsTaken.ShouldBeTrue();

        second.Refuse();

        (await _stage.AskedAsync()).Give("four", 9000);
        WentOut last = await line.NextAsync();
        last.Token.ShouldBe("four");
        if (isTaken)
        {
            last.Take();
        }
        else
        {
            last.Refuse();
        }
        (await opening).ShouldBe(isTaken ? new HubTokenResult(null) : Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count, another.Count).ShouldBe((4, 3, 3));
    }

    /// <summary>
    /// A token was good when it came for this try, and has run out while the connection was busy. The hub has taken one there meanwhile that runs out later. That
    /// is no token that had run out when it came, so it does not go out.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OwnOneRunsOutWhileItWaits_GoesOnWithTheTakenOne()
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("longer", 103);
        WentOut longer = await line.NextAsync();
        HubTokenUse use = await _stage.WithAFetchedOneAsync("shorter", 102);
        Task<HubTokenResult> second = _stage.OpenAsync(seat, use);
        second.IsCompleted.ShouldBeFalse();
        _stage.At(103);

        longer.Take();

        (await first).IsTaken.ShouldBeTrue();
        (await SignInStage.SoonAsync(second)).IsTaken.ShouldBeTrue();
        (_stage.Asked, line.Count).ShouldBe((3, 2));
    }

    /// <summary>
    /// The credential gives two tokens for this try that have run out, and another opening has brought a good one by then. That one goes out in their
    /// place. If the hub refuses it, the try ends, and nobody is asked again.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OwnOnesHaveRunOutAndAnotherIsRefused_Ends()
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 50);
        AskedForToken last = await _stage.AskedAsync();
        await _stage.WithAFetchedOneAsync("good", 7200);
        last.Give("three", 60);
        WentOut good = await line.NextAsync();
        good.Token.ShouldBe("good");

        good.Refuse();

        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count).ShouldBe((4, 2));
    }

    /// <summary>The same, but both have run out before the try. It has asked by then, so it does not ask again either.</summary>
    [Fact]
    public async Task SignInAsync_TwoHadRunOutBeforeAndAnotherIsRefused_Ends()
    {
        _stage.At(100);
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Refuse();
        AskedForToken theirs = await _stage.AskedAsync();
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, Cancel);
        (await _stage.AskedAsync()).Give("two", 50);
        AskedForToken last = await _stage.AskedAsync();
        theirs.Give("good", 7200);
        (await another.NextAsync()).Take();
        await elsewhere;
        last.Give("three", 60);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);
        WentOut good = await line.NextAsync();
        good.Token.ShouldBe("good");

        good.Refuse();

        (await opening).ShouldBe(Said(HubEndingKind.TokenRefused));
        (_stage.Asked, line.Count).ShouldBe((4, 1));
    }

    /// <summary>
    /// A token was fetched for this try, and the hub has refused it elsewhere before it went out here. Another opening's token goes out in its place. That
    /// one was not fetched for this try, so if the hub refuses it, the credential is asked.
    /// </summary>
    [Fact]
    public async Task SignInAsync_OwnOneWasRefusedElsewhereAndAnotherIsRefused_Asks()
    {
        HubTokenUse own = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        (await another.NextAsync()).Take();
        await elsewhere;
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, own);
        WentOut second = await line.NextAsync();
        second.Token.ShouldBe("two");

        second.Refuse();

        (await _stage.AskedAsync()).Give("three", 9000);
        WentOut last = await line.NextAsync();
        last.Token.ShouldBe("three");
        last.Take();
        (await opening).IsTaken.ShouldBeTrue();
    }

    /// <summary>The strategy throws when it hears that the credential has answered. The fetch fails with that, and nobody uses its token.</summary>
    [Fact]
    public async Task EnsureAsync_StrategyThrowsAfterTheAnswer_TheTokenIsNotHeld()
    {
        InvalidOperationException failure = new("made up");
        _stage.OnEnded = () => throw failure;
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, Cancel);

        (await _stage.AskedAsync()).Give("one", 3600);

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);
        fetch.IsThere.ShouldBeFalse();
        fetch.End.ShouldNotBeNull().Exception.ShouldBeSameAs(failure);
        _stage.SignIn.Rules.Held.ShouldBeNull();
    }

    /// <summary>What a call has brought is said once. Those who wait for it can look later than somebody says something else.</summary>
    [Fact]
    public async Task Tell_ASecondTime_ChangesNothing()
    {
        HubHandOver call = new(
            new HubSeatState(),
            new HubToken(new AccessToken("one", DateTimeOffset.UnixEpoch.AddSeconds(3600)))
        );
        HubTokenResult first = new(null, LacksMemory: true);
        call.Tell(first);

        call.Tell(new HubTokenResult(null), new InvalidOperationException("made up"));

        (await call.IsOverAsync(Cancel)).ShouldBeTrue();
        call.Take().ShouldBe(first);
    }

    /// <summary>The hub is closed while an opening waits until another token's call is over. It does not have to wait for that.</summary>
    [Fact]
    public async Task Close_WhileAnotherTokenIsUnderWay_EndsTheWaitForItsPlace()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        line.IsDeaf = true;
        Task<HubTokenResult> first = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut deaf = await line.NextAsync();
        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        (await another.NextAsync()).Take();
        await elsewhere;
        Task<HubTokenResult> second = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        second.IsCompleted.ShouldBeFalse();

        _stage.SignIn.Close();

        (await first).ShouldBe(Failed(HubEndingKind.GivenUp));
        (await second).ShouldBe(Failed(HubEndingKind.GivenUp));
        line.Count.ShouldBe(1);
        deaf.GiveUp();
    }

    /// <summary>
    /// An opening has gone on with a token that ends sooner than the held one. The connection lives on it only until its receiver is open: the held one
    /// goes out there at once, so the renewal, which goes by the held one, does not come too late for it.
    /// </summary>
    [Fact]
    public async Task Receives_OpenedWithATokenThatEndsSooner_GetsTheHeldOneAtOnce()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.WithAFetchedOneAsync("longer", 7200);
        asked.Give("shorter", 600);
        WentOut second = await line.NextAsync();
        second.Token.ShouldBe("shorter");
        second.Take();
        (await opening).IsTaken.ShouldBeTrue();
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("longer");

        using HubReceiving receiving = seat.Receives();

        WentOut held = await line.NextAsync();
        (held.Token, held.At).ShouldBe(("longer", 0));
        held.Take();
        await _stage.IsOverAsync(seat);
        _stage.At(600);
        seat.HasRunOut.ShouldBeFalse();
    }

    /// <summary>An opening has chosen a token that the hub refuses elsewhere meanwhile, and there is no other one. It asks for another at once.</summary>
    [Fact]
    public async Task SignInAsync_ChosenTokenWasRefusedElsewhere_DoesNotGoOut()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        HubTokenUse late = await _stage.WithTheHeldOneAsync();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Fail();
        await opening;

        Task<HubTokenResult> elsewhere = _stage.OpenAsync(other, late);
        (await _stage.AskedAsync()).Give("two", 7200);

        (await another.NextAsync()).Token.ShouldBe("two");
        elsewhere.IsCompleted.ShouldBeFalse();
    }

    /// <summary>One opening gives up. The hand-over goes on as long as another one waits for it.</summary>
    [Fact]
    public async Task SignInAsync_GivenUp_EndsTheCallOnlyWithTheLast()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        using CancellationTokenSource first = new();
        using CancellationTokenSource second = new();
        Task<HubTokenResult> one = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), first.Token);
        Task<HubTokenResult> two = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), second.Token);
        WentOut sent = await line.NextAsync();

        await first.CancelAsync();
        (await one).ShouldBe(Failed(HubEndingKind.GivenUp));
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        await second.CancelAsync();
        (await two).ShouldBe(Failed(HubEndingKind.GivenUp));

        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        await _stage.IsOverAsync(seat);
        _stage.SignIn.Rules.Held.ShouldNotBeNull();
    }

    /// <summary>The try is given up before it hands anything over. So nothing goes out, on a free connection or after another token.</summary>
    [Fact]
    public async Task SignInAsync_GivenUpBefore_SendsNothing()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();

        (await _stage.OpenAsync(seat, use, new CancellationToken(canceled: true))).ShouldBe(
            Failed(HubEndingKind.GivenUp)
        );

        (line.Count, seat.Current).ShouldBe((0, null));
    }

    /// <summary>The program gives up while the credential is asked in the middle of the try.</summary>
    [Fact]
    public async Task SignInAsync_GivenUpDuringTheFetch_SaysSo()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), stop.Token);
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();

        await stop.CancelAsync();

        (await opening).ShouldBe(Failed(HubEndingKind.GivenUp));
        asked.Stop.IsCancellationRequested.ShouldBeTrue();
        _stage.TryTime.ShouldBe(["still", "on"]);
    }

    /// <summary>
    /// The credential throws when it is told that nobody waits any more, with a secret in the text. Whoever gives the try up must not get that: it can be a
    /// timer, where it would end the program. The control: the credential was told.
    /// </summary>
    [Fact]
    public async Task SignInAsync_CredentialThrowsWhenItIsTold_DoesNotReachWhoeverGivesUp()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), stop.Token);
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        TaskCompletionSource told = new();
        await using CancellationTokenRegistration throws = asked.Stop.Register(() =>
        {
            told.SetResult();
            throw new InvalidOperationException("a secret");
        });

#pragma warning disable VSTHRD103 // It has to be told on this thread, as a timer would do it.
        Should.NotThrow(stop.Cancel);
#pragma warning restore VSTHRD103

        (await opening).ShouldBe(Failed(HubEndingKind.GivenUp));
        await told.Task.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
    }

    /// <summary>The connection ends while the credential is asked in the middle of a try, and the credential never answers. The try hears why it ended.</summary>
    [Fact]
    public async Task SignInAsync_ConnectionEndsDuringTheFetch_SaysHowItEnded()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();

        seat.End(HubEndingKind.ConnectionFailed);

        (await opening).ShouldBe(Failed(HubEndingKind.ConnectionFailed));
        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        _stage.TryTime.ShouldBe(["still", "on"]);
    }

    /// <summary>On one connection, one token goes out at a time. Whoever has another one waits, and can give that up.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_AnotherTokenIsUnderWay_WaitsForItsEnd(bool givesUp)
    {
        HubTokenUse old = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> first = _stage.OpenAsync(seat, old);
        WentOut sent = await line.NextAsync();
        _stage.At(3600);
        HubTokenUse next = await _stage.WithAFetchedOneAsync("two", 7200);
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> second = _stage.OpenAsync(seat, next, stop.Token);
        second.IsCompleted.ShouldBeFalse();
        line.Count.ShouldBe(1);
        if (givesUp)
        {
            await stop.CancelAsync();
            (await second).ShouldBe(Failed(HubEndingKind.GivenUp));
            sent.Stop.IsCancellationRequested.ShouldBeFalse();
            return;
        }

        sent.Take();

        (await first).IsTaken.ShouldBeTrue();
        WentOut after = await line.NextAsync();
        after.Token.ShouldBe("two");
        after.Take();
        (await second).IsTaken.ShouldBeTrue();
    }

    /// <summary>The link lacks memory. All openings that wait for this token hear it, also on a connection where the hub is still silent.</summary>
    [Fact]
    public async Task SignInAsync_HandOverLacksMemory_AllThatWaitForItHearIt()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> one = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        Task<HubTokenResult> two = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());

        (await line.NextAsync()).Fail(new OutOfMemoryException());

        (await one, await two).ShouldBe((new HubTokenResult(null, true), new HubTokenResult(null, true)));
        _stage.SignIn.Rules.Held.ShouldNotBeNull();
    }

    /// <summary>A mistake in Spruit itself. It is not taken for something that the hub has said.</summary>
    [Fact]
    public async Task SignInAsync_HandOverFailsByItself_ThrowsThat()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);
        NotSupportedException failure = new("made up");

        (await line.NextAsync()).Fail(failure);

        (await Should.ThrowAsync<NotSupportedException>(() => opening)).ShouldBeSameAs(failure);
        await _stage.IsOverAsync(seat);
    }

    /// <summary>The connection is over. What the hub has answered by then counts, and nobody hands anything over any more.</summary>
    [Fact]
    public async Task SignInAsync_ConnectionIsOver_SaysHowItEnded()
    {
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        seat.End(HubEndingKind.Busy, HubCondition.ServerBusy);
        seat.End(HubEndingKind.ConnectionFailed);

        (await _stage.OpenAsync(seat, use)).ShouldBe(
            new HubTokenResult(new HubEnding(HubEndingKind.Busy, HubStep.SignIn, HubCondition.ServerBusy, 1))
        );

        line.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Close_WhileOpeningsWait_AllHearItAndNothingGoesOn()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        (HubSeat other, StageLine another) = _stage.Connection();
        Task<HubTokenResult> handing = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        Task<HubTokenResult> asking = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        (await another.NextAsync()).Refuse();
        AskedForToken inTheMiddle = await _stage.AskedAsync();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, Cancel);
        AskedForToken before = await _stage.AskedAsync();

        _stage.SignIn.Close();

        (await handing).ShouldBe(Failed(HubEndingKind.GivenUp));
        (await asking).ShouldBe(Failed(HubEndingKind.GivenUp, connection: 2));
        TokenFetch fetch = await SignInStage.SoonAsync(fetching);
        (fetch.IsThere, fetch.End?.Reason).ShouldBe((false, RequestEndReason.Cancelled));
        await SignInStage.UntilAsync(() =>
            sent.Stop.IsCancellationRequested
            && inTheMiddle.Stop.IsCancellationRequested
            && before.Stop.IsCancellationRequested
        );
        // Later calls get no further either.
        (
            await SignInStage.SoonAsync(_stage.SignIn.EnsureAsync(new HubTokenUse(), null, Cancel))
        ).IsThere.ShouldBeFalse();
        _stage.Asked.ShouldBe(3);
    }

    [Fact]
    public async Task HasRunOut_OnlyOnceTheTakenTokenIsOver()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        seat.HasRunOut.ShouldBeFalse();
        using HubReceiving receiving = await _stage.ReceivingAsync(seat, line);

        _stage.At(3599);
        seat.HasRunOut.ShouldBeFalse();
        _stage.At(3600);

        seat.HasRunOut.ShouldBeTrue();
    }
}
