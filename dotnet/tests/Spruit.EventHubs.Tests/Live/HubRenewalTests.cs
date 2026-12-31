using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tokens;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.
#pragma warning disable CA2201, MA0012 // They stand for a lack of memory. Only the runtime throws a real one.
#pragma warning disable IDISP016, IDISP017 // When a receiver goes is what these tests are about, also if it goes twice.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// How the hub's token is renewed while receivers are open. Each call notes the clock's time, so a test sees that something came at its time and
/// nothing came before it.
/// </summary>
public sealed class HubRenewalTests
{
    private readonly SignInStage _stage = new();

    /// <summary>The hub does what a test wants of it with a new token on a connection.</summary>
    private async Task HearsAsync(Reading reading, string token, double at, HubEndingKind? kind)
    {
        WentOut sent = await reading.Line.NextAsync();
        (sent.Token, sent.At).ShouldBe((token, at));
        if (kind is { } no)
        {
            sent.Refuse(no);
        }
        else
        {
            sent.Take();
        }
        await _stage.IsOverAsync(reading.Seat);
    }

    private async Task GivesAsync(string token, double at, double until)
    {
        AskedForToken asked = await _stage.AskedAsync();
        asked.At.ShouldBe(at);
        asked.Give(token, until);
    }

    [Fact]
    public async Task Renewal_FiveMinutesAreLeft_FetchesOnceAndHandsOverOnEachConnection()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        (HubSeat idle, StageLine unused) = _stage.Connection();
        await _stage.SleepsUntilAsync(60);

        _stage.At(3300);

        await GivesAsync("two", at: 3300, until: 7200);
        WentOut first = await all[0].Line.NextAsync();
        WentOut second = await all[1].Line.NextAsync();
        (first.Token, second.Token, _stage.SignIn.Rules.Held?.Token.Token).ShouldBe(("two", "two", "one"));
        first.Take();
        await _stage.IsOverAsync(all[0].Seat);
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("two");
        second.Take();
        await _stage.IsOverAsync(all[1].Seat);
        await _stage.SleepsUntilAsync(3360);
        _stage.At(6900);
        (await _stage.AskedAsync()).At.ShouldBe(6900);
        // Nobody receives there, so nothing goes out.
        (unused.Count, idle.HasRunOut, all[0].Seat.HasRunOut).ShouldBe((0, false, false));
    }

    /// <summary>
    /// One of two connections doesn't take the new token: it refuses it, or is silent. It gets the same one again 30 seconds later, without a fetch, and the
    /// other one gets nothing more. No read ends.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_OneOfTwoDoesNotTakeIt_IsRepeatedThereAlone(bool isSilent)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        double again;
        if (isSilent)
        {
            WentOut sent = await all[1].Line.NextAsync();
            await _stage.SleepsUntilAsync(3330);
            _stage.At(3329);
            sent.Stop.IsCancellationRequested.ShouldBeFalse();
            _stage.At(3330);
            await _stage.IsOverAsync(all[1].Seat);
            sent.Stop.IsCancellationRequested.ShouldBeTrue();
            again = 3360;
        }
        else
        {
            await HearsAsync(all[1], "two", at: 3300, HubEndingKind.TokenRefused);
            again = 3330;
        }
        await _stage.SleepsUntilAsync(again);

        _stage.At(again);

        await HearsAsync(all[1], "two", at: again, kind: null);
        await _stage.SleepsUntilAsync(again + 60);
        _stage.At(6900);
        (await _stage.AskedAsync()).At.ShouldBe(6900);
        (_stage.Asked, all[0].Line.Count, all[1].Line.Count).ShouldBe((3, 2, 3));
        all.ShouldAllBe(one => !one.Receiving.HasToEnd.IsCompleted);
    }

    /// <summary>No connection takes it, so the attempt has brought nothing, and the next one fetches. The old token stays, also after its end.</summary>
    [Fact]
    public async Task Renewal_NobodyTakesIt_FetchesAgainAndReadsOn()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3580);
        await GivesAsync("two", at: 3580, until: 7200);
        await HearsAsync(all[0], "two", at: 3580, HubEndingKind.TokenRefused);
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("one");
        await _stage.SleepsUntilAsync(3610);

        _stage.At(3610);

        await GivesAsync("three", at: 3610, until: 7300);
        await HearsAsync(all[0], "three", at: 3610, kind: null);
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("three");
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>The credential fails or is silent, or the strategy holds the fetch back. The next attempt comes 30 seconds after that, and no read ends.</summary>
    /// <param name="how">What happens.</param>
    /// <param name="next">When the next attempt begins.</param>
    [Theory]
    [InlineData("fails", 3330)]
    [InlineData("is silent", 3360)]
    [InlineData("is held back", 3330)]
    [InlineData("brings the same token", 3330)]
    [InlineData("fails by itself", 3330)]
    public async Task Renewal_FetchBringsNothing_ComesAgainAfterThePause(string how, double next)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        if (string.Equals(how, "is held back", StringComparison.Ordinal))
        {
            int asked = 0;
            _stage.Wait = _ => asked++ == 0 ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
        }
        else if (string.Equals(how, "fails by itself", StringComparison.Ordinal))
        {
            // The fetch gets no timer.
            _stage.Clock.FailsAt = _stage.Clock.Made + 1;
        }
        int heard = _stage.Heard.Count;
        _stage.At(3300);
        if (string.Equals(how, "fails", StringComparison.Ordinal))
        {
            (await _stage.AskedAsync()).Fail();
        }
        else if (string.Equals(how, "brings the same token", StringComparison.Ordinal))
        {
            (await _stage.AskedAsync()).Give("one", 3600);
        }
        else if (string.Equals(how, "is silent", StringComparison.Ordinal))
        {
            AskedForToken silent = await _stage.AskedAsync();
            await _stage.SleepsUntilAsync(3330);
            _stage.At(3330);
            await SignInStage.UntilAsync(() => silent.Stop.IsCancellationRequested);
        }
        else if (string.Equals(how, "fails by itself", StringComparison.Ordinal))
        {
            // The credential may have been asked before that was known, or not at all.
            await SignInStage.UntilAsync(() => _stage.Heard.Count > heard);
            await _stage.FetchIsOverAsync();
            await _stage.SleepsUntilAsync(next);
            _stage.At(next);
            AskedForToken asked = await _stage.AskedAsync();
            if (asked.At < next)
            {
                asked = await _stage.AskedAsync();
            }
            asked.At.ShouldBe(next);
            all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
            return;
        }
        await SignInStage.UntilAsync(() => _stage.Heard.Count > heard);
        await _stage.FetchIsOverAsync();
        if (string.Equals(how, "brings the same token", StringComparison.Ordinal))
        {
            // The credential has given one. That it is of no use is nothing that the strategy has to know.
            _stage.Heard.Last().ShouldBe("Answered");
        }
        await _stage.SleepsUntilAsync(next);

        _stage.At(next);

        await GivesAsync("two", at: next, until: 7200);
        await HearsAsync(all[0], "two", at: next, kind: null);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// The program's strategy throws while the token is renewed in the background. The reads go on with the old token, and the next attempt comes 30 seconds later. If
    /// it throws when it hears that a token has come, nobody uses that token.
    /// </summary>
    /// <param name="when">In which of its methods, and after what.</param>
    [Theory]
    [InlineData("WaitBefore")]
    [InlineData("MaySend")]
    [InlineData("Ended, after a token")]
    [InlineData("Ended, after none")]
    public async Task Renewal_StrategyThrows_TheReadsGoOn(string when)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        int thrown = 0;
        void Throw()
        {
            Interlocked.Increment(ref thrown);
            throw new InvalidOperationException("made up");
        }
        switch (when)
        {
            case "WaitBefore":
                _stage.Wait = _ =>
                {
                    Throw();
                    return null;
                };
                break;
            case "MaySend":
                _stage.OnMaySend = Throw;
                break;
            default:
                _stage.OnEnded = Throw;
                break;
        }
        _stage.At(3300);
        if (when.StartsWith("Ended", StringComparison.Ordinal))
        {
            AskedForToken asked = await _stage.AskedAsync();
            if (when.EndsWith("a token", StringComparison.Ordinal))
            {
                asked.Give("unused", 7200);
            }
            else
            {
                asked.Fail();
            }
        }
        await SignInStage.UntilAsync(() => Volatile.Read(ref thrown) == 1);
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3330);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        (_stage.SignIn.Rules.Held?.Token.Token, all[0].Line.Count).ShouldBe(("one", 1));
        (_stage.OnMaySend, _stage.OnEnded, _stage.Wait) = (null, null, static _ => TimeSpan.Zero);

        _stage.At(3330);

        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>The same, and an opening waits for that token, since the old one has run out. It gets the exception, and the read that is open goes on.</summary>
    [Fact]
    public async Task Renewal_StrategyThrowsWhileAnOpeningWaits_OnlyTheOpeningHearsIt()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3600);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        InvalidOperationException failure = new("made up");
        _stage.OnEnded = () => throw failure;

        asked.Give("unused", 7200);

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);
        fetch.IsThere.ShouldBeFalse();
        fetch.End.ShouldNotBeNull().Exception.ShouldBeSameAs(failure);
        await _stage.FetchIsOverAsync();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.SignIn.IsRenewing.ShouldBeTrue();
    }

    /// <summary>
    /// The strategy does not return while the token is renewed, and the old one runs out. An opening that needs the new one waits until the strategy returns, past its
    /// limit and past a cancellation, as a request to storage does. So it hears what the strategy throws in the end. The read that is open goes on.
    /// </summary>
    [Fact]
    public async Task Renewal_StrategyHangs_AnOpeningWaitsForIt()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        using Blocked goesOn = new();
        using CancellationTokenSource stop = new();
        InvalidOperationException failure = new("made up");
        int asked = 0;
        _stage.Wait = _ =>
        {
            Interlocked.Increment(ref asked);
            goesOn.Wait();
            throw failure;
        };
        _stage.At(3590);
        await SignInStage.UntilAsync(() => Volatile.Read(ref asked) == 1);
        await _stage.SleepsUntilAsync(3650);
        _stage.At(3600);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), TimeSpan.FromSeconds(5), stop.Token);

        _stage.At(3610);
        await SignInStage.SoonAsync(stop.CancelAsync());

        fetching.IsCompleted.ShouldBeFalse();
        goesOn.LetGo();
        TokenFetch fetch = await SignInStage.SoonAsync(fetching);
        fetch.End.ShouldNotBeNull().Exception.ShouldBeSameAs(failure);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>Each token comes with three minutes left, or has run out by a clock that is far ahead. There is one fetch in 30 seconds, and no more.</summary>
    [Theory]
    [InlineData(180)]
    [InlineData(-3600)]
    public async Task Renewal_TokensWithLittleTimeLeft_FetchesOnceInThirtySeconds(int lasts)
    {
        _stage.At(5000);
        Reading[] all = await _stage.ReadingAsync(connections: 1, until: 5100);
        await _stage.SleepsUntilAsync(5030);
        _stage.Clock.DayIsAhead = TimeSpan.FromSeconds(Math.Max(0, -lasts));
        for (int i = 0; i < 5; i++)
        {
            double now = 5030 + (30 * i);
            _stage.At(now);
            // Each one runs out later than the last one, so the hub gets it.
            await GivesAsync($"next {i}", now, until: Math.Max(5101 + i, now + lasts));
            await HearsAsync(all[0], $"next {i}", now, kind: null);
            await _stage.SleepsUntilAsync(now + 30);
        }
        _stage.Asked.ShouldBe(6);
    }

    /// <summary>The time of day is set anew. No timer hears of that, so the look comes within a minute.</summary>
    [Fact]
    public async Task Renewal_TimeOfDayIsSetAhead_IsNoticedWithinAMinute()
    {
        await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(10);
        await _stage.SleepsUntilAsync(60);
        _stage.Clock.DayIsAhead = TimeSpan.FromMinutes(57);

        _stage.At(60);

        (await _stage.AskedAsync()).At.ShouldBe(60);
    }

    /// <summary>
    /// There is not enough memory for the renewal: in the credential, on a connection, or in one of the strategy's methods. Every read
    /// of this hub ends, on each connection, also while the old token is good. A read of another hub goes on.
    /// </summary>
    [Theory]
    [InlineData("credential")]
    [InlineData("connection")]
    [InlineData("WaitBefore")]
    [InlineData("MaySend")]
    [InlineData("Ended")]
    public async Task Renewal_LacksMemory_EndsAllReadsOfThisHubAlone(string where)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        HubReceiving[] reads = [all[0].Receiving, all[0].Seat.Receives(), all[1].Receiving];
        SignInStage elsewhere = new();
        Reading[] others = await elsewhere.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        switch (where)
        {
            case "WaitBefore":
                _stage.Wait = static _ => throw new OutOfMemoryException();
                break;
            case "MaySend":
                _stage.OnMaySend = static () => throw new OutOfMemoryException();
                break;
            case "Ended":
                _stage.OnEnded = static () => throw new OutOfMemoryException();
                break;
            default:
                break;
        }
        _stage.At(3300);
        WentOut? silent = null;
        switch (where)
        {
            case "credential":
                (await _stage.AskedAsync()).Fail(new OutOfMemoryException());
                break;
            case "Ended":
                (await _stage.AskedAsync()).Give("two", 7200);
                break;
            case "connection":
                (await _stage.AskedAsync()).Give("two", 7200);
                silent = await all[1].Line.NextAsync();
                (await all[0].Line.NextAsync()).Fail(new OutOfMemoryException());
                break;
            default:
                break;
        }

        await SignInStage.SoonAsync(Task.WhenAll(reads.Select(static one => one.HasToEnd)));

        others[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        if (silent is not null)
        {
            // Nobody waits for the connection that has not answered yet.
            await SignInStage.UntilAsync(() => silent.Stop.IsCancellationRequested);
        }
        await _stage.NobodyReceivesAsync();
        // The next read is not told of what is over. That was no failed attempt, so its token is renewed at once.
        (_stage.OnMaySend, _stage.OnEnded, _stage.Wait) = (null, null, static _ => TimeSpan.Zero);
        using HubReceiving next = all[0].Seat.Receives();
        await GivesAsync("three", at: 3300, until: 7300);
        next.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// Memory is lacking on the only connection. That was no failed attempt, so no pause follows, and the next receiver's token is renewed at once.
    /// </summary>
    [Fact]
    public async Task Renewal_LacksMemoryOnTheOnlyConnection_LeavesNoPause()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);

        (await all[0].Line.NextAsync()).Fail(new OutOfMemoryException());

        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
        await _stage.NobodyReceivesAsync();
        using HubReceiving next = all[0].Seat.Receives();
        await GivesAsync("three", at: 3300, until: 7300);
        await HearsAsync(all[0], "three", at: 3300, kind: null);
    }

    /// <summary>
    /// A hand-over for the renewal fails by itself, which stands for a mistake of Spruit's own. The hub has not taken the token then. The read goes on with the old
    /// one, and the next attempt comes 30 seconds later.
    /// </summary>
    [Fact]
    public async Task Renewal_HandOverFailsByItself_ComesAgainAfterThePause()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);

        (await all[0].Line.NextAsync()).Fail(new InvalidOperationException("made up"));

        await _stage.IsOverAsync(all[0].Seat);
        await _stage.SleepsUntilAsync(3330);
        (_stage.SignIn.Rules.Held?.Token.Token, all[0].Seat.Taken?.Token.Token).ShouldBe(("one", "one"));
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.At(3330);
        await GivesAsync("three", at: 3330, until: 7300);
        await HearsAsync(all[0], "three", at: 3330, kind: null);
    }

    /// <summary>
    /// Memory is lacking for a hand-over that only an opening waits for. Its read ends, and one that receives on another connection goes on.
    /// </summary>
    [Fact]
    public async Task SignInAsync_LacksMemoryForAnOpeningAlone_LeavesTheReads()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat other, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());

        (await line.NextAsync()).Fail(new OutOfMemoryException());

        (await opening).LacksMemory.ShouldBeTrue();
        await _stage.IsOverAsync(other);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.SignIn.Rules.Receivers.ShouldBe(1);
    }

    /// <summary>
    /// The old token has run out, and a renewal has just failed. So the next one is not due yet when an opening fetches for itself, and memory is lacking for
    /// that. The opening hears it. The read that is open goes on, and so does the renewal.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_LacksMemoryForAnOpeningAlone_LeavesTheReads()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        (await _stage.AskedAsync()).Fail();
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3601);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);

        (await _stage.AskedAsync()).Fail(new OutOfMemoryException());

        (await SignInStage.SoonAsync(fetching)).LacksMemory.ShouldBeTrue();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.At(3620);
        (await _stage.AskedAsync()).At.ShouldBe(3620);
    }

    /// <summary>
    /// The last receiver of a connection goes during a hand-over, and that call doesn't react when it is told to stop. It is told once. The renewal then goes on
    /// for the others and sleeps, and does not turn round and round until that call has ended.
    /// </summary>
    [Fact]
    public async Task Renewal_CallDoesNotReactToItsStop_IsToldOnceAndSleeps()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        all[0].Line.IsDeaf = true;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut deaf = await all[0].Line.NextAsync();
        WentOut other = await all[1].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);

        all[0].Receiving.Dispose();
        await SignInStage.UntilAsync(() => deaf.Stop.IsCancellationRequested);
        other.Take();

        await _stage.SleepsUntilAsync(3360);
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("two");
        deaf.GiveUp();
        await _stage.IsOverAsync(all[0].Seat);
    }

    /// <summary>
    /// A connection has taken the old token, and gets its first receiver when the renewal is over elsewhere. It gets the new token at once, and not only when
    /// the loop would look again.
    /// </summary>
    [Fact]
    public async Task Receives_ConnectionHasAnOlderToken_GetsTheNewOneAtOnce()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat late, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(late, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await opening;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        await _stage.SleepsUntilAsync(3360);

        using HubReceiving receiving = late.Receives();

        WentOut sent = await line.NextAsync();
        (sent.Token, sent.At).ShouldBe(("two", 3300));
    }

    /// <summary>
    /// An opening hands the same token over on another connection. The lack of memory did not hit that hand-over, so it goes on, although every open read
    /// ends.
    /// </summary>
    [Fact]
    public async Task Renewal_LacksMemoryOnOneConnection_LeavesAnOpeningOnAnother()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3600);
        // The old token has run out, so the opening waits for the same fetch.
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel);
        asked.Give("two", 7200);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
        (HubSeat other, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(other, use);
        WentOut sent = await line.NextAsync();

        (await all[0].Line.NextAsync()).Fail(new OutOfMemoryException());

        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        sent.Take();
        (await opening).IsTaken.ShouldBeTrue();
    }

    /// <summary>
    /// A renewal has failed, and the strategy takes its time when it hears of that. Meanwhile an opening fetches on its own, and that fetch is over first.
    /// Then the strategy lacks memory. The two fetches are told apart, so the reads hear it.
    /// </summary>
    [Fact]
    public async Task Renewal_StrategyLacksMemoryAfterAnotherFetch_EndsTheReads()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        using Blocked goesOn = new();
        int ends = 0;
        _stage.OnEnded = () =>
        {
            if (Interlocked.Increment(ref ends) == 1)
            {
                goesOn.Wait();
                throw new OutOfMemoryException();
            }
        };
        asked.Fail();
        await SignInStage.UntilAsync(() => Volatile.Read(ref ends) == 1);
        _stage.At(3600);
        await _stage.WithAFetchedOneAsync("two", 7200);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();

        goesOn.LetGo();

        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
    }

    /// <summary>A renewal and an opening need a token at the same moment. Whichever is first, there is one fetch, and it serves both.</summary>
    [Fact]
    public async Task Renewal_AnOpeningFetchesAtTheSameMoment_AsksForOneToken()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3600);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3660);
        asked.Give("two", 7200);
        (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();

        await HearsAsync(all[0], "two", at: 3600, kind: null);

        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3660);
        _stage.At(6900);
        (await _stage.AskedAsync()).At.ShouldBe(6900);
        _stage.Asked.ShouldBe(3);
    }

    /// <summary>
    /// The clock gives no timer, and stands for a mistake of Spruit's own. Nothing renews the token then, but the old one is good, so the read goes on. The next
    /// receiver begins the renewal again, for both.
    /// </summary>
    [Fact]
    public async Task Renewal_CannotBegin_BeginsWithTheNextReceiver()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await opening;
        _stage.Clock.FailsAt = _stage.Clock.Made + 1;

        using HubReceiving first = seat.Receives();

        await _stage.RenewsNoMoreAsync();
        first.HasToEnd.IsCompleted.ShouldBeFalse();
        using HubReceiving second = seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(new Reading(seat, line, first), "two", at: 3300, kind: null);
        (first.HasToEnd.IsCompleted, second.HasToEnd.IsCompleted).ShouldBe((false, false));
        _stage.SignIn.Rules.Receivers.ShouldBe(2);
    }

    /// <summary>
    /// The loop fails while a token is being handed over for the renewal alone. Nobody waits for that call any more. The read goes on, and with the next receiver
    /// the renewal begins again at once.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsDuringAHandOver_GivesTheCallUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut renewed = await all[0].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await SignInStage.UntilAsync(() => renewed.Stop.IsCancellationRequested);
        await _stage.RenewsNoMoreAsync();
        await _stage.IsOverAsync(all[0].Seat);
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.Clock.FailsToSet = false;
        using HubReceiving next = all[0].Seat.Receives();
        await GivesAsync("three", at: 3300, until: 7300);
        await HearsAsync(all[0], "three", at: 3300, kind: null);
    }

    /// <summary>
    /// The loop fails while the credential is being asked for the renewal alone. Nobody waits for that token any more, so the credential is told. The read goes
    /// on. That attempt has brought nothing, so the next one comes 30 seconds later, with the next receiver.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsDuringItsFetch_GivesTheFetchUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        // The loop's timer, and the fetch's own.
        await _stage.SleepsUntilAsync(3360);
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        await _stage.FetchIsOverAsync();
        await _stage.RenewsNoMoreAsync();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        _stage.Clock.FailsToSet = false;
        using HubReceiving next = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
    }

    /// <summary>
    /// The loop fails while an opening waits for the same fetch, or for the same hand-over. What the opening waits for goes on, and nothing goes out a second time.
    /// So it opens, and with its receiver the loop begins anew. The read that was open goes on too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignInAsync_TheLoopFailsMeanwhile_GoesOn(bool isAtTheHub)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3600);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel);
        WentOut? sent = null;
        Task<HubTokenResult>? opening = null;
        if (isAtTheHub)
        {
            asked.Give("two", 7200);
            await SignInStage.SoonAsync(fetching);
            sent = await all[0].Line.NextAsync();
            opening = _stage.OpenAsync(all[0].Seat, use);
            await SignInStage.UntilAsync(() => all[0].Seat.Current is { Openings: 1 });
            await _stage.SleepsUntilAsync(3630);
        }
        _stage.Clock.FailsToSet = true;
        _stage.SignIn.Wake();
        await _stage.RenewsNoMoreAsync();
        _stage.Clock.FailsToSet = false;

        if (!isAtTheHub)
        {
            asked.Stop.IsCancellationRequested.ShouldBeFalse();
            asked.Give("two", 7200);
            (await SignInStage.SoonAsync(fetching)).IsThere.ShouldBeTrue();
            opening = _stage.OpenAsync(all[0].Seat, use);
            sent = await all[0].Line.NextAsync();
        }
        sent.ShouldNotBeNull().Stop.IsCancellationRequested.ShouldBeFalse();
        sent.Take();
        (await opening.ShouldNotBeNull()).IsTaken.ShouldBeTrue();
        all[0].Line.Count.ShouldBe(2);

        using HubReceiving next = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(3660);
        _stage.At(6900);
        (await _stage.AskedAsync()).At.ShouldBe(6900);
        (all[0].Receiving.HasToEnd.IsCompleted, next.HasToEnd.IsCompleted).ShouldBe((false, false));
    }

    /// <summary>
    /// The loop fails, and has left some notes half changed. They are written anew from the old token, from what each connection has taken, and from the
    /// receivers that are open. So the next receiver finds nothing of it, and the connection that had refused the token gets it again at once.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsAndLeavesNotesHalfChanged_WritesThemAnew()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        using HubReceiving more = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        await HearsAsync(all[1], "two", at: 3300, kind: HubEndingKind.TokenRefused);
        await _stage.SleepsUntilAsync(3330);
        lock (_stage.SignIn.Gate)
        {
            HubToken held = _stage.SignIn.Rules.Held.ShouldNotBeNull();
            all[1].Seat.InVain.Add((held, TimeSpan.FromDays(1)));
            all[1].Seat.LastAttemptInVain = 99;
        }
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await _stage.RenewsNoMoreAsync();
        lock (_stage.SignIn.Gate)
        {
            HubTokenRules rules = _stage.SignIn.Rules;
            (rules.Receivers, all[0].Seat.Receivers, all[1].Seat.Receivers).ShouldBe((3, 2, 1));
            (rules.Held?.Token.Token, all[0].Seat.Taken?.Token.Token, all[1].Seat.Taken?.Token.Token).ShouldBe(
                ("two", "two", "one")
            );
            (all[1].Seat.Current, all[1].Seat.InVain.Count, all[1].Seat.LastAttemptInVain).ShouldBe((null, 0, 0));
        }
        Array.TrueForAll(all, static one => !one.Receiving.HasToEnd.IsCompleted).ShouldBeTrue();
        _stage.Clock.FailsToSet = false;
        using HubReceiving next = all[0].Seat.Receives();
        await HearsAsync(all[1], "two", at: 3300, kind: null);
        _stage.Asked.ShouldBe(2);
    }

    /// <summary>
    /// The loop fails while two openings and the renewal wait for the same hand-over. The hand-over stays, with those two, and the renewal waits no longer. So the call is given up when the second opening leaves, and not before.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsWhileOpeningsWait_KeepsTheirHandOver()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        await GivesAsync("two", at: 3590, until: 7200);
        WentOut sent = await all[0].Line.NextAsync();
        _stage.At(3600);
        using CancellationTokenSource first = new();
        using CancellationTokenSource second = new();
        Task<HubTokenResult>[] openings =
        [
            _stage.OpenAsync(all[0].Seat, await _stage.WithTheHeldOneAsync(), first.Token),
            _stage.OpenAsync(all[0].Seat, await _stage.WithTheHeldOneAsync(), second.Token),
        ];
        await SignInStage.UntilAsync(() => all[0].Seat.Current is { Openings: 2 });
        await _stage.SleepsUntilAsync(3620);
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await _stage.RenewsNoMoreAsync();
        HubHandOver current = all[0].Seat.Current.ShouldNotBeNull();
        (current.Token.Token.Token, current.Openings, current.BackgroundUntil, current.IsGivenUp).ShouldBe(
            ("two", 2, null, false)
        );
        await first.CancelAsync();
        await openings[0];
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        await second.CancelAsync();
        await openings[1];
        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        all[0].Line.Count.ShouldBe(2);
    }

    /// <summary>
    /// The mistake is not made by the loop, but in the step in which a hand-over ends, a token comes, or the fetch is over. The read goes on, the loop ends, and the
    /// next receiver begins it again. If it was during a fetch, or at its end, the pause comes first. And what the hub has said counts: if it has taken
    /// the token, that is held from then on.
    /// </summary>
    /// <param name="where">In which step.</param>
    /// <param name="held">The token that is held afterwards.</param>
    /// <param name="next">When the credential is asked again.</param>
    [Theory]
    [InlineData("hand-over", "two", 6900)]
    [InlineData("token", "one", 3330)]
    [InlineData("fetch", "one", 3330)]
    public async Task Renewal_FailsInAStepElsewhere_BeginsWithTheNextReceiver(string where, string held, double next)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3360);
        if (string.Equals(where, "hand-over", StringComparison.Ordinal))
        {
            asked.Give("two", 7200);
            WentOut sent = await all[0].Line.NextAsync();
            await _stage.FetchIsOverAsync();
            await _stage.SleepsUntilAsync(3330);
            _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);
            sent.Take();
        }
        else
        {
            _stage.Clock.LookFailsIn = string.Equals(where, "token", StringComparison.Ordinal) ? "Came" : "NoteOver";
            if (string.Equals(where, "token", StringComparison.Ordinal))
            {
                asked.Give("two", 7200);
            }
            else
            {
                asked.Fail();
            }
        }

        await _stage.RenewsNoMoreAsync();

        await _stage.FetchIsOverAsync();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        (_stage.SignIn.Rules.Held?.Token.Token, all[0].Seat.Taken?.Token.Token).ShouldBe((held, held));
        (_stage.SignIn.Rules.Attempt, all[0].Seat.Current).ShouldBe((null, null));
        using HubReceiving another = all[0].Seat.Receives();
        if (next > 3300)
        {
            await _stage.SleepsUntilAsync(Math.Min(next, 3360));
            _stage.At(next);
        }
        await GivesAsync("three", at: next, until: 9000);
        await HearsAsync(all[0], "three", at: next, kind: null);
        _stage.SignIn.Rules.Receivers.ShouldBe(2);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// A receiver opens after the mistake, and the loop has not looked since. The loop ends all the same, and begins again for this receiver: it must not take the
    /// one that is about to end for one that goes on.
    /// </summary>
    [Fact]
    public async Task Receives_AfterTheMistakeAndBeforeTheLoopEnds_BeginsItAgain()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        HubSeat seat = all[0].Seat;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut sent = await all[0].Line.NextAsync();
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3330);
        HubReceiving next;
        // The loop waits for this lock, so it sees both at once.
        lock (_stage.SignIn.Gate)
        {
            _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);
            _stage.SignIn.HandOverEnded(
                seat.Current.ShouldNotBeNull(),
                new HubEnding(HubEndingKind.Other, HubStep.SignIn),
                failure: null
            );
            next = seat.Receives();
        }
        using HubReceiving later = next;

        await GivesAsync("three", at: 3300, until: 7300);

        await HearsAsync(all[0], "three", at: 3300, kind: null);
        _stage.SignIn.Rules.Receivers.ShouldBe(2);
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// A step breaks off in its middle. Whoever makes the next one finds the notes whole. If it was the loop, the renewal begins again with the next receiver. If it was
    /// an opening, that one hears it, and the renewal goes on by itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewal_AStepBreaksOff_NobodyGoesOnWithHalfOfIt(bool isTheLoops)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        MiscountedSeat step = TheNextStepBreaks(isTheLoops ? "BeginWhatIsDue" : "Need");
        if (isTheLoops)
        {
            _stage.SignIn.Wake();
            await _stage.RenewsNoMoreAsync();
        }
        else
        {
            await Should.ThrowAsync<InvalidOperationException>(
                _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel)
            );
        }

        step.HasFailed.ShouldBeTrue();
        ((await _stage.WithTheHeldOneAsync()).Token?.Token.Token).ShouldBe("one");

        _stage.SignIn.Rules.IsStopped.ShouldBe(isTheLoops);
        (_stage.SignIn.Rules.Receivers, all[0].Receiving.HasToEnd.IsCompleted).ShouldBe((1, false));
        using HubReceiving? next = isTheLoops ? all[0].Seat.Receives() : null;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
    }

    /// <summary>
    /// One connection has taken the new token, and on the other an opening waits for it too when the renewal stops. Then that opening gives up. Nobody waits for the
    /// call any more, so it is given up as well: a renewal that has stopped must not wait for it again.
    /// </summary>
    [Fact]
    public async Task Renewal_HasStoppedAndTheOpeningGivesUp_TheCallIsGivenUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut silent = await all[1].Line.NextAsync();
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> opening = _stage.OpenAsync(all[1].Seat, await _stage.WithTheHeldOneAsync(), stop.Token);
        await SignInStage.UntilAsync(() => all[1].Seat.Current is { Openings: 1 });
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.FailsToSet = true;
        _stage.SignIn.Wake();
        await _stage.RenewsNoMoreAsync();
        silent.Stop.IsCancellationRequested.ShouldBeFalse();

        await stop.CancelAsync();

        await opening;
        await SignInStage.UntilAsync(() => silent.Stop.IsCancellationRequested);
        all[1].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>
    /// Memory is lacking in the strategy, and when the reads are told of it, the clock fails too. All reads hear it, and the renewal is not stuck: the next receiver's
    /// token is renewed.
    /// </summary>
    [Fact]
    public async Task Renewal_AMistakeWhileMemoryIsLacking_IsNotStuck()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3360);
        _stage.OnEnded = () =>
        {
            _stage.Clock.LookFailsIn = "EndReads";
            throw new OutOfMemoryException();
        };

        asked.Fail();

        await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
        await _stage.FetchIsOverAsync();
        await _stage.NobodyReceivesAsync();
        _stage.OnEnded = null;
        using HubReceiving next = all[0].Seat.Receives();
        AskedForToken again = await _stage.AskedAsync();
        again.Give("two", 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// Two mistakes, one after the other. The first one came during a fetch, which has brought nothing. Its pause outlasts the second one, or a receiver after the other
    /// could have the credential asked again and again.
    /// </summary>
    [Fact]
    public async Task Renewal_FailsTwice_KeepsThePause()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3360);
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.FailsToSet = true;
        _stage.SignIn.Wake();
        await _stage.RenewsNoMoreAsync();
        await _stage.FetchIsOverAsync();
        _stage.Clock.FailsToSet = false;
        _stage.At(3301);
        _stage.Clock.FailsAt = _stage.Clock.Made + 1;
        using HubReceiving second = all[0].Seat.Receives();
        await _stage.RenewsNoMoreAsync();

        using HubReceiving third = all[0].Seat.Receives();

        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
    }

    /// <summary>
    /// A renewed token is being handed over on one connection when a mistake is made with the answer to an opening on another. That opening goes on with the answer. The
    /// notes on the renewal are gone with all others, so its call is given up. But it has not stopped: it begins again at once, without a new receiver.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeBesideARenewal_BeginsThatAgain()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat other, StageLine line) = _stage.Connection();
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut renewed = await all[0].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);
        Task<HubTokenResult> opening = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        sent.Token.ShouldBe("one");
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        sent.Take();

        (await opening).IsTaken.ShouldBeTrue();
        await SignInStage.UntilAsync(() => renewed.Stop.IsCancellationRequested);
        await GivesAsync("three", at: 3300, until: 7300);
        await HearsAsync(all[0], "three", at: 3300, kind: null);
        (_stage.SignIn.Rules.Held?.Token.Token, _stage.SignIn.IsRenewing, _stage.Asked).ShouldBe(("three", true, 3));
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The loop's step has failed, and the loop has not come to its end yet. A receiver that opens now comes after the mistake, so the renewal begins again for it. It
    /// must not be stopped once more by the end of the old loop.
    /// </summary>
    [Fact]
    public async Task Receives_WhileTheFailedLoopEnds_BeginsItAgain()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        TaskCompletionSource came = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HubReceiving? late = null;
        // The loop disposes of its timer between its failure and its end.
        _stage.Clock.OnDispose = () =>
        {
            _stage.Clock.OnDispose = null;
            _stage.Clock.FailsToSet = false;
#pragma warning disable IDISP003 // This runs once, so there is none before it.
            late = all[0].Seat.Receives();
#pragma warning restore IDISP003
            came.SetResult();
        };
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await SignInStage.SoonAsync(came.Task);
        using HubReceiving? next = late;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        (_stage.SignIn.IsRenewing, _stage.SignIn.Rules.IsStopped, _stage.SignIn.Rules.Receivers).ShouldBe(
            (true, false, 2)
        );
    }

    /// <summary>
    /// The mistake is made when the hub refuses the token to an opening. That is noted all the same: nobody gets this token any more. So the opening asks for another
    /// one, as after every refusal, and the renewal does too, for the read on the other connection.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeWhenTheNoComes_AsksForAnother()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        (HubSeat other, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        sent.Refuse();

        AskedForToken asked = await _stage.AskedAsync();
        AskedForToken another = await _stage.AskedAsync();
        // It was the first hand-over that met it: the next one can't have begun yet.
        _stage.Clock.LookFailsIn.ShouldBeNull();
        _stage.SignIn.HasTakenHeld(new HubTokenUse()).ShouldBeFalse();
        _stage.SignIn.Rules.Held.ShouldBeNull();
        asked.Give("two", 7200);
        another.Give("two", 7200);
        WentOut next = await line.NextAsync();
        next.Token.ShouldBe("two");
        next.Take();
        (await opening).IsTaken.ShouldBeTrue();
        await HearsAsync(all[0], "two", at: 0, kind: null);
        _stage.SignIn.IsRenewing.ShouldBeTrue();
    }

    /// <summary>
    /// The mistake is made when the hub has refused the renewed token to the renewal alone, and has taken it elsewhere. That is no refusal at an opening, so the token
    /// stays the one that is held.
    /// </summary>
    [Fact]
    public async Task Renewal_AMistakeWhenTheNoComes_KeepsTheTokenThatIsTakenElsewhere()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        WentOut refused = await all[1].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        refused.Refuse();

        await _stage.RenewsNoMoreAsync();
        await _stage.IsOverAsync(all[1].Seat);
        ((await _stage.WithTheHeldOneAsync()).Token?.Token.Token).ShouldBe("two");
        (all[0].Seat.Taken?.Token.Token, all[1].Seat.Taken?.Token.Token).ShouldBe(("two", "one"));
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// An opening has fetched a token of its own in the middle of its try. The hub takes it, and a mistake is made when that is noted. It is held all the same: every
    /// other opening gets it.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeWhenItsOwnOneIsTaken_HoldsIt()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut own = await line.NextAsync();
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        own.Take();

        (await opening).IsTaken.ShouldBeTrue();
        (await _stage.WithTheHeldOneAsync()).Token.ShouldNotBeNull().Token.Token.ShouldBe("two");
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>The same on a connection that is over by then. So the token cannot be found again there: it has to be held in the very step in which the yes comes.</summary>
    [Fact]
    public async Task SignInAsync_AMistakeWhenItsOwnOneIsTakenAndTheConnectionIsOver_HoldsIt()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        (await _stage.AskedAsync()).Give("two", 7200);
        WentOut own = await line.NextAsync();
        seat.End(HubEndingKind.Other);
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        own.Take();

        await opening;
        _stage.SignIn.Rules.Seats.ShouldBeEmpty();
        (await _stage.WithTheHeldOneAsync()).Token.ShouldNotBeNull().Token.Token.ShouldBe("two");
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// A step has broken off, and the first thing that happens then is that somebody leaves: a receiver, an opening that waits for the hub, or a whole connection. That
    /// counts once, and those who stay are still counted.
    /// </summary>
    [Theory]
    [InlineData("receiver")]
    [InlineData("opening")]
    [InlineData("connection")]
    public async Task Rules_SomebodyLeavesFirstAfterABrokenStep_CountsOnce(string who)
    {
        // The loop's thread has not begun yet. Otherwise the loop could come before whoever leaves, and then this would show nothing.
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchedThreads threads = new() { Holds = _ => goesOn.Task };
        SignInStage stage = new(onAThread: threads.Run);
        Reading[] all = await stage.ReadingAsync(connections: 2);
        using HubReceiving more = all[0].Seat.Receives();
        (HubSeat other, StageLine line) = stage.Connection();
        using CancellationTokenSource first = new();
        using CancellationTokenSource second = new();
        Task<HubTokenResult> leaves = stage.OpenAsync(other, await stage.WithTheHeldOneAsync(), first.Token);
        Task<HubTokenResult> stays = stage.OpenAsync(other, await stage.WithTheHeldOneAsync(), second.Token);
        WentOut sent = await line.NextAsync();
        await SignInStage.UntilAsync(() => other.Current is { Openings: 2 });
        BreakAStep(stage);

        switch (who)
        {
            case "receiver":
                more.Dispose();
                break;
            case "opening":
                await first.CancelAsync();
                await leaves;
                break;
            default:
                all[0].Seat.End(HubEndingKind.Other);
                break;
        }

        lock (stage.SignIn.Gate)
        {
            int left =
                string.Equals(who, "receiver", StringComparison.Ordinal) ? 2
                : string.Equals(who, "opening", StringComparison.Ordinal) ? 3
                : 1;
            stage.SignIn.Rules.Receivers.ShouldBe(left);
            other
                .Current.ShouldNotBeNull()
                .Openings.ShouldBe(string.Equals(who, "opening", StringComparison.Ordinal) ? 1 : 2);
        }
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        sent.Take();
        (await stays).IsTaken.ShouldBeTrue();
        stage.SignIn.IsRenewing.ShouldBeTrue();
        second.Token.IsCancellationRequested.ShouldBeFalse();
        goesOn.SetResult();
        await stage.SleepsUntilAsync(60);
    }

    /// <summary>
    /// Somebody leaves, and the clock fails before the rules have heard of it. Whoever leaves hears that. But nobody counts it any more: neither the receiver nor the
    /// connection with all that is on it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rules_TheClockFailsWhenSomebodyLeaves_ItIsGoneAllTheSame(bool isTheConnection)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        await _stage.SleepsUntilAsync(60);
        _stage.Clock.LookFailsIn = isTheConnection ? nameof(HubSignIn.Leave) : nameof(HubSignIn.Closes);

        Should.Throw<InvalidOperationException>(() =>
        {
            if (isTheConnection)
            {
                all[0].Seat.End(HubEndingKind.Other);
            }
            else
            {
                all[0].Receiving.Dispose();
            }
        });

        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.Receivers.ShouldBe(1);
        }
        // If it goes once more, that is nobody's loss.
        all[0].Receiving.Dispose();
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.Receivers.ShouldBe(1);
        }
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[1], "two", at: 3300, kind: null);
        all[0].Line.Count.ShouldBe(1);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The hub refuses the token to an opening, and the step for that breaks off by a mistake. The opening hears the hub's answer all the same, and asks for another token.
    /// </summary>
    [Fact]
    public async Task SignInAsync_TheNoComesAndTheStepBreaksOff_AsksForAnother()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        MiscountedSeat step = TheNextStepBreaks(nameof(HubSignIn.HandOverEnded));

        sent.Refuse();

        AskedForToken asked = await _stage.AskedAsync();
        step.HasFailed.ShouldBeTrue();
        asked.Give("two", 7200);
        WentOut next = await line.NextAsync();
        next.Token.ShouldBe("two");
        next.Take();
        (await opening).IsTaken.ShouldBeTrue();
        ((await _stage.WithTheHeldOneAsync()).Token?.Token.Token).ShouldBe("two");
    }

    /// <summary>
    /// The renewal has stopped, and the next receiver would begin it again. But the step for that breaks off, so that receiver never opens. The renewal is still
    /// stopped then, and the one after it begins it.
    /// </summary>
    [Fact]
    public async Task Receives_BreaksOffAfterAStop_LeavesItStopped()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.Clock.FailsToSet = true;
        _stage.SignIn.Wake();
        await _stage.RenewsNoMoreAsync();
        _stage.Clock.FailsToSet = false;
        MiscountedSeat step = TheNextStepBreaks(nameof(HubSignIn.Opens));

        Should.Throw<InvalidOperationException>(() => all[0].Seat.Receives().Dispose());

        step.HasFailed.ShouldBeTrue();
        lock (_stage.SignIn.Gate)
        {
            (_stage.SignIn.Rules.IsStopped, _stage.SignIn.Rules.Receivers).ShouldBe((true, 1));
        }
        using HubReceiving next = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
    }

    /// <summary>
    /// The mistake is made when the renewed token comes, and an opening waits for that too, since the old one has run out. The opening hears it, and not a lack of
    /// memory or of a token. The read goes on, and the renewal begins again with the next receiver, after the pause.
    /// </summary>
    [Fact]
    public async Task EnsureAsync_AMistakeWhenTheTokenComes_IsHeard()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        // The fetch's timer, and the loop's own.
        await _stage.SleepsUntilAsync(3620);
        await _stage.SleepsUntilAsync(3650);
        _stage.At(3600);
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, SignInStage.Cancel);
        _stage.Clock.LookFailsIn = "Came";

        asked.Give("two", 7200);

        (await Should.ThrowAsync<InvalidOperationException>(fetching)).Message.ShouldBe(SetClock.NoTimer);
        await _stage.RenewsNoMoreAsync();
        await _stage.FetchIsOverAsync();
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        using HubReceiving next = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(3630);
        _stage.At(3630);
        await GivesAsync("three", at: 3630, until: 7300);
        await HearsAsync(all[0], "three", at: 3630, kind: null);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The mistake is made when a renewed token comes, while the one before is still being handed over on another connection. Only the renewal waits for that call,
    /// so it is given up at once, and not only when the time for it is up.
    /// </summary>
    [Fact]
    public async Task Renewal_AMistakeWhenTheTokenComes_GivesUpAHandOverAtOnce()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        (HubSeat late, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(late, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        await opening;
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 4500);
        await HearsAsync(all[0], "two", at: 3300, kind: null);
        await _stage.SleepsUntilAsync(3360);
        _stage.At(4200);
        AskedForToken asked = await _stage.AskedAsync();
        using HubReceiving receiving = late.Receives();
        WentOut sent = await line.NextAsync();
        sent.Token.ShouldBe("two");
        await _stage.SleepsUntilAsync(4230);
        _stage.Clock.LookFailsIn = "Came";

        asked.Give("three", 7800);

        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        await _stage.IsOverAsync(late);
        (all[0].Receiving.HasToEnd.IsCompleted, receiving.HasToEnd.IsCompleted).ShouldBe((false, false));
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The hub refuses the token in the middle of a try, the credential gives another one, and then Spruit makes a mistake. The opening hears that. It must not hear that
    /// there was no token, as if the credential were to blame.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeAfterTheCredentialHasAnswered_IsNotCalledNoToken()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync());
        (await line.NextAsync()).Refuse();
        AskedForToken asked = await _stage.AskedAsync();
        _stage.Clock.LookFailsIn = nameof(HubSignIn.FetchForOneTryAsync);

        asked.Give("two", 7200);

        (await Should.ThrowAsync<InvalidOperationException>(opening)).Message.ShouldBe(SetClock.NoTimer);
        _stage.TryTime.ShouldBe(["still", "on"]);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// A step breaks off just before a renewal's fetch is over. Its end is not missed all the same: after a lack of memory the read hears it, and after anything else the
    /// pause follows.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Renewal_AStepBreaksOffBeforeTheFetchIsOver_ItsEndCounts(bool lacksMemory)
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3360);
        MiscountedSeat? step = null;
        _stage.OnEnded = () =>
        {
            step = BreakAStep(_stage);
            throw lacksMemory ? new OutOfMemoryException() : new InvalidOperationException("made up");
        };

        asked.Fail();

        if (lacksMemory)
        {
            await SignInStage.SoonAsync(all[0].Receiving.HasToEnd);
            step.ShouldNotBeNull().HasFailed.ShouldBeTrue();
            return;
        }
        await _stage.FetchIsOverAsync();
        step.ShouldNotBeNull().HasFailed.ShouldBeTrue();
        _stage.OnEnded = null;
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
    }

    /// <summary>A step breaks off in its middle, and nobody has come since.</summary>
    private static MiscountedSeat BreakAStep(SignInStage stage)
    {
        MiscountedSeat breaks = new() { FailsAt = 1 };
        lock (stage.SignIn.Gate)
        {
            HubTokenRules rules = stage.SignIn.Rules;
            rules.AddSeat(breaks);
            Should.Throw<InvalidOperationException>(() => rules.Settle(stage.SignIn.Now));
        }
        return breaks;
    }

    /// <summary>The next step that counts receivers in the method with this name breaks off there, by a mistake that nobody foresaw.</summary>
    /// <returns>It says whether that has happened.</returns>
    private MiscountedSeat TheNextStepBreaks(string method)
    {
        MiscountedSeat breaks = new() { FailsAt = 1, CountsIn = method };
        lock (_stage.SignIn.Gate)
        {
            _stage.SignIn.Rules.AddSeat(breaks);
        }
        return breaks;
    }

    /// <summary>
    /// The renewal has stopped, and the last opening that waits for a call of it gives up. The clock fails just then. The opening hears that, and the call is given up
    /// all the same: nobody else would ever do it.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeWhenItGivesUp_GivesTheCallUpToo()
    {
        await _stage.WithAFetchedOneAsync("one", 3600);
        (HubSeat seat, StageLine line) = _stage.Connection();
        using CancellationTokenSource stop = new();
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync(), stop.Token);
        WentOut sent = await line.NextAsync();
        // Its next look is the one as it leaves. The runtime can merge the methods below this one into it, and their names are gone from the stack then.
        _stage.Clock.LookFailsIn = "JoinAsync";

        await stop.CancelAsync();

        await Should.ThrowAsync<InvalidOperationException>(opening);
        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        await _stage.IsOverAsync(seat);
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>
    /// The loop fails during its fetch, and before it has left that, a receiver begins the renewal again. The old fetch is given up all the same. It has brought nothing,
    /// so the next one comes after the pause.
    /// </summary>
    [Fact]
    public async Task Receives_WhileTheFailedLoopHasAFetch_GivesThatUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3360);
        await _stage.SleepsUntilAsync(3330);
        TaskCompletionSource came = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HubReceiving? late = null;
        _stage.Clock.OnDispose = () =>
        {
            _stage.Clock.OnDispose = null;
            _stage.Clock.FailsToSet = false;
#pragma warning disable IDISP003 // This runs once, so there is none before it.
            late = all[0].Seat.Receives();
#pragma warning restore IDISP003
            came.SetResult();
        };
        _stage.Clock.FailsToSet = true;

        _stage.SignIn.Wake();

        await SignInStage.SoonAsync(came.Task);
        using HubReceiving? next = late;
        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
    }

    /// <summary>
    /// The mistake is made when the hub's yes to an opening comes. The hub has said it all the same, so the opening goes on, and the connection has that token. The
    /// renewal has no part in it, and goes on for the read on the other connection.
    /// </summary>
    [Fact]
    public async Task SignInAsync_AMistakeWhenTheYesComes_GoesOn()
    {
        await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        (HubSeat other, StageLine line) = _stage.Connection();
        Task<HubTokenResult> opening = _stage.OpenAsync(other, await _stage.WithTheHeldOneAsync());
        WentOut sent = await line.NextAsync();
        _stage.Clock.LookFailsIn = nameof(HubSignIn.HandOverEnded);

        sent.Take();

        (await opening).IsTaken.ShouldBeTrue();
        (other.Current, other.Taken?.Token.Token).ShouldBe((null, "one"));
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        (await _stage.AskedAsync()).At.ShouldBe(3300);
        _stage.SignIn.IsRenewing.ShouldBeTrue();
        _stage.Clock.LookFailsIn.ShouldBeNull();
    }

    /// <summary>The last receiver goes. The fetch is given up, and nothing more is due. A new one begins it all again.</summary>
    [Fact]
    public async Task Renewal_LastReceiverGoes_IsGivenUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        HubReceiving second = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(60);
        // One loop does it for all, and has one timer.
        _stage.Clock.TimersFor(TimeSpan.FromSeconds(60)).ShouldBe(1);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();

        second.Dispose();
        second.Dispose();
        _stage.SignIn.Rules.Receivers.ShouldBe(1);
        asked.Stop.IsCancellationRequested.ShouldBeFalse();
        all[0].Receiving.Dispose();

        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        await _stage.FetchIsOverAsync();
        await SignInStage.UntilAsync(() => _stage.Clock.Waiting == 0);
        using HubReceiving next = all[0].Seat.Receives();
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await GivesAsync("two", at: 3330, until: 7200);
        await HearsAsync(all[0], "two", at: 3330, kind: null);
    }

    /// <summary>The last receiver of a connection goes while a token is handed over for it. The call is given up.</summary>
    [Fact]
    public async Task Renewal_LastReceiverGoesDuringAHandOver_GivesTheCallUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut sent = await all[0].Line.NextAsync();

        all[0].Receiving.Dispose();

        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        await _stage.IsOverAsync(all[0].Seat);
        (_stage.SignIn.Rules.Held?.Token.Token).ShouldBe("one");
    }

    /// <summary>
    /// The old token has run out when the renewal brings a new one. The last receiver goes before the hub has taken that. Nobody waits for it any more, so
    /// it is not kept: the next opening asks the credential.
    /// </summary>
    [Fact]
    public async Task Renewal_LastReceiverGoesAfterTheOldTokensEnd_KeepsNoUntakenToken()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3601);
        asked.Give("two", 7200);
        WentOut sent = await all[0].Line.NextAsync();
        sent.Token.ShouldBe("two");

        all[0].Receiving.Dispose();

        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        HubTokenUse use = await _stage.WithAFetchedOneAsync("three", 9000);
        (use.Token?.Token.Token, use.IsFetched).ShouldBe(("three", true));
    }

    /// <summary>
    /// The old token runs out while the renewal fetches, and an opening needs the new one. It joins that fetch, which is not cut off any more. The hand-over
    /// has its 30 seconds from when the token came.
    /// </summary>
    [Fact]
    public async Task Renewal_OpeningNeedsTheToken_TakesTheFetchOver()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        asked.At.ShouldBe(3590);
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3600);
        HubTokenUse use = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(use, null, SignInStage.Cancel);
        _stage.At(3625);
        asked.Stop.IsCancellationRequested.ShouldBeFalse();
        asked.Give("two", 7200);

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);

        (fetch.IsThere, use.IsFetched, _stage.Asked).ShouldBe((true, true, 2));
        WentOut sent = await all[0].Line.NextAsync();
        await _stage.SleepsUntilAsync(3655);
        _stage.At(3654);
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        _stage.At(3655);
        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
    }

    /// <summary>
    /// The same, and then the opening gives up. From the moment when somebody needed it, the renewal no longer kept that fetch alive. So it is given up although a
    /// receiver is open. It has brought nothing, and the next one comes 30 seconds later.
    /// </summary>
    [Fact]
    public async Task Renewal_OpeningTakesTheFetchOverAndGivesUp_ComesAgainAfterThePause()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3590);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3620);
        _stage.At(3600);
        using CancellationTokenSource gone = new();
        Task<TokenFetch> fetching = _stage.SignIn.EnsureAsync(new HubTokenUse(), null, gone.Token);
        _stage.At(3605);

        await gone.CancelAsync();

        TokenFetch fetch = await SignInStage.SoonAsync(fetching);
        (fetch.IsThere, fetch.End?.Reason).ShouldBe((false, RequestEndReason.Cancelled));
        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        await _stage.FetchIsOverAsync();
        await _stage.SleepsUntilAsync(3635);
        _stage.At(3635);
        await GivesAsync("two", at: 3635, until: 7200);
        await HearsAsync(all[0], "two", at: 3635, kind: null);
    }

    /// <summary>Alone, a renewal has 30 seconds for both: what the fetch has taken is missing for the hand-over.</summary>
    [Fact]
    public async Task Renewal_FetchTakesItsTime_LeavesTheRestForTheHandOver()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3325);
        asked.Give("two", 7200);
        WentOut sent = await all[0].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);

        _stage.At(3329);
        sent.Stop.IsCancellationRequested.ShouldBeFalse();
        _stage.At(3330);

        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
    }

    /// <summary>The hub is silent on the new token until its time is over. The held one stays, and no read ends.</summary>
    [Fact]
    public async Task Renewal_HubIsSilentToTheEnd_KeepsTheHeldToken()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        await GivesAsync("two", at: 3300, until: 7200);
        WentOut sent = await all[0].Line.NextAsync();
        await _stage.SleepsUntilAsync(3330);
        _stage.At(3330);
        await SignInStage.UntilAsync(() => sent.Stop.IsCancellationRequested);
        await _stage.IsOverAsync(all[0].Seat);

        _stage.SignIn.Rules.Held.ShouldNotBeNull().Token.Token.ShouldBe("one");
        all[0].Receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        ((await _stage.WithTheHeldOneAsync()).Token?.Token.Token).ShouldBe("one");
    }

    /// <summary>One of two connections ends. The renewal goes on with the other one, and doesn't wait for the one that is gone.</summary>
    [Fact]
    public async Task Renewal_AConnectionEnds_GoesOnWithTheOther()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 2);
        await _stage.SleepsUntilAsync(60);
        all[0].Seat.End(HubEndingKind.ConnectionFailed);
        all[0].Receiving.Dispose();
        using HubReceiving late = all[0].Seat.Receives();
        _stage.SignIn.Rules.Receivers.ShouldBe(1);

        _stage.At(3300);

        await GivesAsync("two", at: 3300, until: 7200);
        await HearsAsync(all[1], "two", at: 3300, kind: null);
        all[0].Line.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Close_DuringARenewal_GivesItUp()
    {
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        await _stage.SleepsUntilAsync(60);
        _stage.At(3300);
        AskedForToken asked = await _stage.AskedAsync();

        _stage.SignIn.Close();

        await SignInStage.UntilAsync(() => asked.Stop.IsCancellationRequested);
        await SignInStage.UntilAsync(() => _stage.Clock.Waiting == 0);
        asked.Give("two", 7200);
        (_stage.SignIn.Rules.Held, all[0].Line.Count).ShouldBe((null, 1));
        all[0].Receiving.Dispose();
    }

    /// <summary>The renewal outlives the call in which the first receiver opened. So neither the credential nor a hand-over finds anything of that call around it.</summary>
    [Fact]
    public async Task Renewal_BeganInAnotherCall_TakesNothingOfItAlong()
    {
        AsyncLocal<string?> around = new() { Value = "of the first call" };
        List<string?> seen = [];
        _stage.OnAsked = () => seen.Add(around.Value);
        Reading[] all = await _stage.ReadingAsync(connections: 1);
        all[0].Line.OnOut = () => seen.Add(around.Value);
        await _stage.SleepsUntilAsync(60);
        around.Value = null;

        _stage.At(3300);

        (await _stage.AskedAsync()).Give("two", 7200);
        await all[0].Line.NextAsync();
        // The control: the first fetch was the caller's own.
        seen.ShouldBe(["of the first call", null, null]);
    }
}
