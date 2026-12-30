using Azure.Core;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>One connection, as the sign-in to one hub sees it. What is known of it stands in <see cref="HubSeatState"/>.</summary>
/// <param name="signIn">The sign-in.</param>
/// <param name="handOver">Hands a token over on the connection. It fails only for a lack of memory.</param>
/// <param name="connection">The connection's number.</param>
internal sealed class HubSeat(
    HubSignIn signIn,
    Func<AccessToken, CancellationToken, Task<HubEnding?>> handOver,
    long connection
) : HubSeatState
{
    /// <summary>Why it is over. Null while it is not.</summary>
    private HubEnding? _end;

    /// <summary>Wakes whoever waits here once the connection is over, or the hub was closed.</summary>
    private readonly HubOverSignal _over = new();

    /// <summary>
    /// The token that the hub has taken here has run out. If the hub ends a receiver now, that is a break, whatever it says (decision 0110, point 14).
    /// </summary>
    public bool HasRunOut
    {
        get
        {
            lock (signIn.Gate)
            {
                return Taken?.LeftAt(signIn.Now) <= TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// Makes sure that the hub lets this connection read, within a try to open. If it refuses a token that was not fetched for this try, another one
    /// goes out, and the strategy hears nothing of that (decision 0110, point 18). A good one that another opening has brought comes first. If the hub
    /// refuses that too, the credential is asked, once. So three tokens go out at most, and no read ends by a token that was fetched for another one.
    /// </summary>
    /// <param name="use">The try's token. <see cref="HubSignIn.EnsureAsync"/> has found it.</param>
    /// <param name="time">The try's time.</param>
    /// <param name="stop">Fires when the try is given up.</param>
    /// <exception cref="InvalidOperationException">The try has no token.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async Task<HubTokenResult> SignInAsync(HubTokenUse use, IOpeningTime time, CancellationToken stop)
    {
        while (true)
        {
            HubTokenResult result = await HandOverAsync(use, stop).ConfigureAwait(false);
            if (result.Ending?.Kind is not HubEndingKind.TokenRefused || use.IsFetched || use.HasAskedAgain)
            {
                return result;
            }
            if (!use.HasGoneOnWithHeld && signIn.HasTakenHeld(use))
            {
                use.HasGoneOnWithHeld = true;
                continue;
            }
            use.HasAskedAgain = true;
            if (await FetchAnotherAsync(use, time, stop).ConfigureAwait(false) is { } none)
            {
                return none;
            }
        }
    }

    /// <summary>
    /// Asks the credential for another token. The wait for it ends at once if the try is given up, or the connection or the hub is over. The credential
    /// hears of that by a call of its own: what it does then can take long or throw, and must not reach whoever has given up.
    /// </summary>
    /// <returns>Null if the try has another token, and otherwise why not.</returns>
    private async Task<HubTokenResult?> FetchAnotherAsync(HubTokenUse use, IOpeningTime time, CancellationToken stop)
    {
        WorkStop forTheCredential = new();
        bool hasAnswered = false;
        bool hasLeft = false;
        time.StandStill();
        try
        {
            if (WhyItIsOver(stop) is { } over)
            {
                return over;
            }
            Task<(HubToken? Token, bool HadRunOut, bool LacksMemory)> asking = signIn.FetchForOneTryAsync(
                () => WhyItIsOver(stop) is not null,
                forTheCredential.Token
            );
            LeftBehind.Observe(asking);
            await _over.WaitBesideAsync(asking, stop).ConfigureAwait(false);
            hasAnswered = asking.IsCompleted;
            if (!hasAnswered)
            {
                return WhyItIsOver(stop) ?? Failed(HubEndingKind.GivenUp);
            }
            (HubToken? given, bool hadRunOut, bool lacksMemory) = await asking.ConfigureAwait(false);
            if (lacksMemory)
            {
                // Memory can have been lacking just as the wait for the credential itself began, and then that is still running. So it is told in any case.
                hasLeft = true;
                return LeaveWithoutMemory(forTheCredential, hasAnswered: false, time);
            }
            if (given is null)
            {
                // The try can have been over before the credential had failed. Then that is no matter any more.
                return WhyItIsOver(stop) ?? Failed(HubEndingKind.NoToken);
            }
            use.TakeFetched(given, hadRunOut);
            return null;
        }
        catch (Exception exception) when (LackOfMemory.IsIn(exception))
        {
            // Anything else is a mistake of Spruit's own by now, and comes out: the credential is not to blame for it.
            // If memory is lacking just as this method begins to wait, the finally below may not run.
            hasLeft = true;
            return LeaveWithoutMemory(forTheCredential, hasAnswered, time);
        }
        finally
        {
            if (!hasLeft)
            {
                LeaveCredential(forTheCredential, hasAnswered, time);
            }
        }
    }

    /// <summary>The same as <see cref="LeaveCredential"/> after a lack of memory. That is what the try ends with, whatever goes wrong here.</summary>
    private static HubTokenResult LeaveWithoutMemory(WorkStop forTheCredential, bool hasAnswered, IOpeningTime time)
    {
        try
        {
            LeaveCredential(forTheCredential, hasAnswered, time);
        }
#pragma warning disable CA1031 // A best effort. An exception here would take the place of the lack of memory.
        catch (Exception)
#pragma warning restore CA1031
        {
            // The try ends all the same.
        }
        return new HubTokenResult(Ending: null, LacksMemory: true);
    }

    /// <summary>The try waits for the credential no longer. If that has not answered, it hears so.</summary>
    private static void LeaveCredential(WorkStop forTheCredential, bool hasAnswered, IOpeningTime time)
    {
        if (!hasAnswered)
        {
            HubSignIn.TellIfItCan(forTheCredential);
        }
        time.GoOn();
    }

    /// <summary>Hands the try's token over, or waits for a hand-over of the same one. If the hub has it already, nothing goes out.</summary>
    /// <exception cref="InvalidOperationException">The try has no token.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory. Nothing is reserved then.</exception>
    private async Task<HubTokenResult> HandOverAsync(HubTokenUse use, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            HubAdmission admission;
            HubHandOver? shared;
            try
            {
                lock (signIn.Gate)
                {
                    HubToken token = use.Token
                        ?? throw new InvalidOperationException("The try has no token to hand over.");
                    admission = signIn.Rules.Admit(this, ref token, signIn.Now, out shared, use.HadRunOut);
                    use.TakeHeld(token);
                }
            }
            catch (Exception)
            {
                // Nothing is reserved then, but what was over by the time alone can have been given up.
                signIn.TellAll();
                throw;
            }
            if (shared is null)
            {
                return admission switch
                {
                    HubAdmission.NotNeeded => new HubTokenResult(Ending: null),
                    HubAdmission.IsRefused => Failed(HubEndingKind.TokenRefused),
                    _ => HowItEnded(),
                };
            }
            if (admission is not HubAdmission.WaitForAnother)
            {
                if (admission is HubAdmission.Begin)
                {
                    Begin(shared);
                }
                return await JoinAsync(shared, stop).ConfigureAwait(false);
            }
            if (!await shared.IsOverAsync(stop).ConfigureAwait(false))
            {
                return Failed(HubEndingKind.GivenUp);
            }
        }
        return Failed(HubEndingKind.GivenUp);
    }

    /// <summary>Waits for a hand-over in which this opening is counted.</summary>
    private async Task<HubTokenResult> JoinAsync(HubHandOver handOver, CancellationToken stop)
    {
        bool hasLeft = false;
        try
        {
            return await handOver.IsOverAsync(stop).ConfigureAwait(false)
                ? handOver.Take()
                : Failed(HubEndingKind.GivenUp);
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run, and this opening would stay counted.
            hasLeft = true;
            try
            {
                Leave(handOver);
            }
#pragma warning disable CA1031 // A best effort. An exception here would take the place of the lack of memory.
            catch (Exception)
#pragma warning restore CA1031
            {
                // It has left all the same: that is noted also if the clock fails.
            }
            throw;
        }
        finally
        {
            if (!hasLeft)
            {
                Leave(handOver);
            }
        }
    }

    /// <summary>This opening is not counted at the hand-over any more. It is said once for each.</summary>
    private void Leave(HubHandOver handOver)
    {
        try
        {
            signIn.LeaveOpening(handOver);
        }
        finally
        {
            signIn.TellAll();
        }
    }

    /// <summary>Hands the token over that was reserved. Never under the lock.</summary>
#pragma warning disable MA0134 // Nothing comes out of it: it catches whatever is thrown in it.
    public void Begin(HubHandOver handOver) => _ = RunAsync(handOver);
#pragma warning restore MA0134

    private async Task RunAsync(HubHandOver reserved)
    {
        HubEnding? ending = null;
        Exception? failure = null;
        try
        {
            ending = await handOver(reserved.Token.Token, reserved.Stop.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The top of a task that belongs to nobody. Whoever waits for the hand-over hears it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            failure = exception;
        }
        signIn.HandOverEnded(reserved, ending, failure);
    }

    /// <summary>
    /// What is being handed over here, if nobody waits for it any more and it was not told yet. The caller tells it, once the lock is free. Only under the lock.
    /// </summary>
    public HubHandOver? TakeGivenUp()
    {
        if (Current is not { IsGivenUp: true, IsToldToStop: false } current)
        {
            return null;
        }
        current.IsToldToStop = true;
        return current;
    }

    /// <summary>
    /// A receiver is open on this connection. As long as one is, the hub's token is renewed in time, and handed over here.
    /// </summary>
    /// <returns>Whoever holds the receiver disposes of this when it is over.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. Then nothing is open.</exception>
    public HubReceiving Receives()
    {
        HubReceiving receiving = new(Stops);
        signIn.Opens(this, receiving);
        return receiving;
    }

    private void Stops(HubReceiving receiving) => signIn.Closes(this, receiving);

    /// <summary>The hub was closed. Openings that wait here wait for nothing more. Only under the lock.</summary>
    public void HubIsClosed()
    {
        Current?.Tell(Failed(HubEndingKind.GivenUp));
        _over.Tell();
    }

    /// <summary>The connection is over. What the hub has answered by then still counts, and nothing goes out any more.</summary>
    /// <param name="kind">Why.</param>
    /// <param name="condition">What the hub said.</param>
    public void End(HubEndingKind kind, HubCondition condition = HubCondition.None)
    {
        try
        {
            lock (signIn.Gate)
            {
                _end ??= new HubEnding(kind, HubStep.SignIn, condition, connection);
                try
                {
                    signIn.Leave(this);
                }
                finally
                {
                    _over.Tell();
                }
            }
        }
        finally
        {
            signIn.TellAll();
        }
    }

    /// <summary>Why this try is over by the facts: its caller has given up, or the connection is over, or the hub was closed. Null if it goes on.</summary>
    private HubTokenResult? WhyItIsOver(CancellationToken stop)
    {
        lock (signIn.Gate)
        {
            return stop.IsCancellationRequested ? Failed(HubEndingKind.GivenUp)
                : IsOver || signIn.Rules.IsClosed ? HowItEnded()
                : null;
        }
    }

    private HubTokenResult HowItEnded()
    {
        lock (signIn.Gate)
        {
            // Without an end of its own, it is the hub that was closed.
            return _end is { } end ? new HubTokenResult(end) : Failed(HubEndingKind.GivenUp);
        }
    }

    private HubTokenResult Failed(HubEndingKind kind) =>
        new(new HubEnding(kind, HubStep.SignIn, Connection: connection));
}

/// <summary>That a receiver is open. While it is, the hub's token is renewed.</summary>
/// <param name="isOver">Is called with this when the receiver is over.</param>
internal sealed class HubReceiving(Action<HubReceiving> isOver) : IDisposable
{
    /// <summary>It is made before, so that a lack of memory can be told.</summary>
    private readonly TaskCompletionSource _hasToEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Ends if the read has to end since there was not enough memory to renew the token (decision 0110, point 14). After every other failure, the read goes
    /// on: of the credential, of the strategy, at the hub, and also after a mistake of Spruit's own.
    /// </summary>
#pragma warning disable VSTHRD003 // The sign-in ends it, and needs no thread of whoever waits.
    public Task HasToEnd => _hasToEnd.Task;
#pragma warning restore VSTHRD003

    /// <summary>The read has to end.</summary>
    public void Tell() => Waiting.End(_hasToEnd);

    /// <summary>The receiver is over.</summary>
    public void Dispose() => isOver(this);
}

/// <summary>How those who wait hear that it is over.</summary>
internal static class Waiting
{
    /// <summary>
    /// Ends the wait. Whoever waits goes on elsewhere, and that can lack memory. It must not keep the others from hearing it, or what follows from being done.
    /// </summary>
    public static void End(TaskCompletionSource? waits)
    {
        try
        {
            waits?.TrySetResult();
        }
        catch (Exception exception) when (LackOfMemory.IsIn(exception))
        {
            // The wait is over all the same: whoever looks from now on finds that.
        }
    }
}
