using System.Collections.Concurrent;
using System.Threading.Channels;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tokens;
using Xunit;

#pragma warning disable VSTHRD003 // The tests answer what waits here, and wait for nothing on a thread that would have to do it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A call of the program's credential. It waits until the test answers it.</summary>
/// <param name="Context">What was asked for.</param>
/// <param name="At">When, in seconds since the clock began.</param>
/// <param name="Stop">Fires when nobody waits for the answer any more.</param>
internal sealed record AskedForToken(TokenRequestContext Context, double At, CancellationToken Stop)
{
    private readonly TaskCompletionSource<AccessToken> _answer = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<AccessToken> Answer => _answer.Task;

    /// <summary>Gives a token that runs out at this second.</summary>
    public void Give(string token, double until) =>
        _answer.SetResult(new AccessToken(token, DateTimeOffset.UnixEpoch.AddSeconds(until)));

    public void Fail(Exception? why = null) => _answer.SetException(why ?? new InvalidOperationException("made up"));
}

/// <summary>A token that went out on a connection. The hub is silent until the test answers.</summary>
/// <param name="Token">The token's text.</param>
/// <param name="At">When, in seconds since the clock began.</param>
/// <param name="Stop">Fires when nobody waits for the answer any more.</param>
internal sealed record WentOut(string Token, double At, CancellationToken Stop)
{
    private readonly TaskCompletionSource<HubEnding?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<HubEnding?> Answer => _answer.Task;

    public void Take() => _answer.SetResult(null);

    /// <summary>The same, if nobody has answered before.</summary>
    public void TryTake() => _answer.TrySetResult(null);

    public void Refuse(HubEndingKind kind = HubEndingKind.TokenRefused) =>
        _answer.SetResult(new HubEnding(kind, HubStep.SignIn));

    /// <summary>The hub refuses the token, if nobody has answered before.</summary>
    public void TryRefuse() => _answer.TrySetResult(new HubEnding(HubEndingKind.TokenRefused, HubStep.SignIn));

    public void Fail(Exception why) => _answer.SetException(why);

    /// <summary>As the real link does it when its caller gives up.</summary>
    public void GiveUp() => _answer.TrySetResult(new HubEnding(HubEndingKind.GivenUp, HubStep.SignIn));
}

/// <summary>A connection on which the test is the hub.</summary>
internal sealed class StageLine(SetClock clock)
{
    private readonly Channel<WentOut> _out = Channel.CreateUnbounded<WentOut>();

    /// <summary>So many went out in all.</summary>
    public int Count { get; private set; }

    /// <summary>Runs on the thread on which a token goes out.</summary>
    public Action? OnOut { get; set; }

    /// <summary>Hears of each token that goes out, before anything else.</summary>
    public Action<WentOut>? Hears { get; set; }

    /// <summary>The hub takes each token here at once.</summary>
    public bool TakesAtOnce { get; set; }

    /// <summary>All that went out.</summary>
    public ConcurrentQueue<WentOut> All { get; } = new();

    /// <summary>A call here goes on when it is given up, until the test ends it.</summary>
    public bool IsDeaf { get; set; }

    public async Task<HubEnding?> HandOverAsync(AccessToken token, CancellationToken stop)
    {
        WentOut one = new(token.Token, clock.GetElapsedTime(0).TotalSeconds, stop);
        await using CancellationTokenRegistration givingUp = stop.UnsafeRegister(
            _ =>
            {
                if (!IsDeaf)
                {
                    one.GiveUp();
                }
            },
            null
        );
        Count++;
        All.Enqueue(one);
        Hears?.Invoke(one);
        OnOut?.Invoke();
        if (TakesAtOnce)
        {
            // The test can see it already, and may have answered.
            one.TryTake();
        }
        await _out.Writer.WriteAsync(one, CancellationToken.None);
        return await one.Answer;
    }

    /// <summary>The next one. All before it were seen by the test.</summary>
    public Task<WentOut> NextAsync() => SignInStage.SoonAsync(_out.Reader.ReadAsync(SignInStage.Cancel).AsTask());
}

/// <summary>A sign-in to a hub, in which the test is the credential, the hub and the clock.</summary>
internal sealed class SignInStage : TokenCredential, IRetryStrategy, IOpeningTime
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private readonly Channel<AskedForToken> _asked = Channel.CreateUnbounded<AskedForToken>();
    private int _connections;

    /// <param name="clock">Another stage's clock, if both belong to one connection.</param>
    /// <param name="hub">The hub.</param>
    /// <param name="ofTheSignIn">What the sign-in takes for its clock, if that is to fail at times. It shows the time of the other one.</param>
    /// <param name="onAThread">How the sign-in puts work on a thread. Null for its own way.</param>
    public SignInStage(
        SetClock? clock = null,
        string hub = "orders",
        TimeProvider? ofTheSignIn = null,
        Action<Func<Task>>? onAThread = null
    )
    {
        Clock = clock ?? new SetClock();
        SignIn = new HubSignIn(this, hub, Memory, this, ofTheSignIn ?? Clock, onAThread);
    }

    public static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public SetClock Clock { get; }

    public StorageMemory Memory { get; } = new();

    public HubSignIn SignIn { get; }

    /// <summary>The calls of the credential that wait for the test.</summary>
    public ConcurrentQueue<AskedForToken> Pending { get; } = new();

    /// <summary>So often the credential was asked.</summary>
    public int Asked { get; private set; }

    /// <summary>What the strategy was asked and told, in order.</summary>
    public ConcurrentQueue<string> Heard { get; } = new();

    /// <summary>What the strategy says before a try. As long as a test sets nothing, there is one try.</summary>
    public Func<RetryContext, TimeSpan?> Wait { get; set; } =
        static next => next.FailedTries == 0 ? TimeSpan.Zero : null;

    /// <summary>Runs when the strategy is asked whether a try may go out. It may.</summary>
    public Action? OnMaySend { get; set; }

    /// <summary>Runs when the strategy hears how a try ended.</summary>
    public Action? OnEnded { get; set; }

    /// <summary>Runs on the thread on which the credential is asked.</summary>
    public Action? OnAsked { get; set; }

    /// <summary>If this is set, the credential gives a token with this end at once, on the thread on which it is asked.</summary>
    public double? GivesAtOnce { get; set; }

    /// <summary>Runs when a try's time begins to stand still.</summary>
    public Action? OnTryTime { get; set; }

    /// <summary>Runs as the time of a try goes on again. It can throw.</summary>
    public Action? OnTryGoesOn { get; set; }

    /// <summary>What a try's time does.</summary>
    public ConcurrentQueue<string> TryTime { get; } = new();

    public static Task<T> SoonAsync<T>(Task<T> task) => task.WaitAsync(s_longEnough, Cancel);

    public static Task SoonAsync(Task task) => task.WaitAsync(s_longEnough, Cancel);

    /// <summary>Until something is so that comes on another thread. The clock stands still meanwhile.</summary>
    public static async Task UntilAsync(Func<bool> isSo)
    {
        long began = TimeProvider.System.GetTimestamp();
        while (!isSo())
        {
            TimeProvider.System.GetElapsedTime(began).ShouldBeLessThan(s_longEnough);
            await Task.Yield();
        }
    }

    /// <summary>
    /// Until something sleeps to exactly this second. If the clock moved before, a timer could be set by the time that was, and be late by the difference.
    /// </summary>
    public Task SleepsUntilAsync(double seconds) => UntilAsync(() => Clock.WaitsFor(TimeSpan.FromSeconds(seconds)));

    public void At(double seconds) =>
        Clock.Advance(TimeSpan.FromSeconds(seconds) - Clock.GetElapsedTime(0), between: SignIn.Gate);

    public (HubSeat Seat, StageLine Line) Connection()
    {
        StageLine line = new(Clock);
        return (SignIn.On(line.HandOverAsync, ++_connections), line);
    }

    /// <summary>The next call of the credential. All before it were seen by the test.</summary>
    public Task<AskedForToken> AskedAsync() => SoonAsync(_asked.Reader.ReadAsync(Cancel).AsTask());

    /// <summary>A try gets its token. The credential is not asked.</summary>
    public async Task<HubTokenUse> WithTheHeldOneAsync()
    {
        HubTokenUse use = new();
        (await SoonAsync(SignIn.EnsureAsync(use, null, Cancel))).ShouldBe(new TokenFetch(IsThere: true));
        return use;
    }

    /// <summary>A try fetches this token.</summary>
    public async Task<HubTokenUse> WithAFetchedOneAsync(string token, double until)
    {
        HubTokenUse use = new();
        Task<TokenFetch> fetching = SignIn.EnsureAsync(use, null, Cancel);
        (await AskedAsync()).Give(token, until);
        (await SoonAsync(fetching)).IsThere.ShouldBeTrue();
        return use;
    }

    public Task<HubTokenResult> OpenAsync(HubSeat seat, HubTokenUse use, CancellationToken? stop = null) =>
        SoonAsync(seat.SignInAsync(use, this, stop ?? Cancel));

    /// <summary>The hub takes the held token on this connection, and a receiver opens there.</summary>
    public async Task<HubReceiving> ReceivingAsync(HubSeat seat, StageLine line)
    {
        Task<HubTokenResult> opening = OpenAsync(seat, await WithTheHeldOneAsync());
        (await line.NextAsync()).Take();
        (await opening).IsTaken.ShouldBeTrue();
        return seat.Receives();
    }

    /// <summary>A token that lasts an hour is held, and there are so many connections with a receiver each.</summary>
    public async Task<Reading[]> ReadingAsync(int connections, double until = 3600)
    {
        await WithAFetchedOneAsync("one", until);
        Reading[] all = new Reading[connections];
        for (int i = 0; i < connections; i++)
        {
            (HubSeat seat, StageLine line) = Connection();
            all[i] = new Reading(seat, line, await ReceivingAsync(seat, line));
        }
        return all;
    }

    /// <summary>Nothing is being handed over on this connection any more, and what follows from its end is decided.</summary>
    public Task IsOverAsync(HubSeat seat) =>
        UntilAsync(() =>
        {
            lock (SignIn.Gate)
            {
                return seat.Current is null;
            }
        });

    /// <summary>The loop has stopped, and all that it does when it fails is done.</summary>
    public Task RenewsNoMoreAsync() =>
        UntilAsync(() =>
        {
            lock (SignIn.Gate)
            {
                return !SignIn.IsRenewing;
            }
        });

    /// <summary>No receiver counts any more.</summary>
    public Task NobodyReceivesAsync() => RulesSayAsync(static rules => rules.Receivers == 0);

    /// <summary>The renewal is not fetching any more.</summary>
    public Task FetchIsOverAsync() => RulesSayAsync(static rules => rules.Renewal is null);

    /// <summary>Until the rules say so, and no step is under way. This only looks: whoever asks for the rules under the lock mends them.</summary>
    private Task RulesSayAsync(Func<HubTokenRules, bool> isSo) =>
        UntilAsync(() =>
        {
            HubTokenRules rules = SignIn.Rules;
            lock (SignIn.Gate)
            {
                return isSo(rules);
            }
        });

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Spruit must not block a thread.");

    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken
    )
    {
        AskedForToken one = new(requestContext, Clock.GetElapsedTime(0).TotalSeconds, cancellationToken);
        Asked++;
        OnAsked?.Invoke();
        if (GivesAtOnce is { } until)
        {
            return new AccessToken($"at once {Asked}", DateTimeOffset.UnixEpoch.AddSeconds(until));
        }
        Pending.Enqueue(one);
        await _asked.Writer.WriteAsync(one, CancellationToken.None);
        return await one.Answer;
    }

    TimeSpan? IRetryStrategy.WaitBefore(RetryContext next)
    {
        Heard.Enqueue($"{next.Kind} {next.FailedTries}");
        return Wait(next);
    }

    bool IRetryStrategy.MaySend(RetryContext next)
    {
        OnMaySend?.Invoke();
        return true;
    }

    void IRetryStrategy.Ended(RetryContext what, TryResult result)
    {
        Heard.Enqueue(result.ToString());
        OnEnded?.Invoke();
    }

    void IOpeningTime.StandStill()
    {
        TryTime.Enqueue("still");
        OnTryTime?.Invoke();
    }

    void IOpeningTime.GoOn()
    {
        TryTime.Enqueue("on");
        OnTryGoesOn?.Invoke();
    }
}

/// <summary>A connection with an open receiver.</summary>
internal sealed record Reading(HubSeat Seat, StageLine Line, HubReceiving Receiving);
