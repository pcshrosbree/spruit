using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>What is to be done next to get a receiver.</summary>
internal enum HubTryStep
{
    /// <summary>Open one, or go on with the one that this try has opened.</summary>
    Open,

    /// <summary>Wait for <see cref="HubTries.ToWait"/>, and ask again.</summary>
    Wait,

    /// <summary>Nothing. <see cref="HubTries.End"/> says why there is no other try.</summary>
    Over,
}

/// <summary>
/// The tries of one read to have a receiver: when the next one may go out, and when it is enough (decision 0110). It asks the program's strategy, looks at the clock and
/// waits for nothing.
/// </summary>
/// <remarks>
/// One request goes from the first need of a receiver until the connection is repaired. A try of it goes from the opening until then, and not only until the receiver is
/// open. The next break begins another request, with the full time. For one caller at a time.
/// </remarks>
/// <param name="strategy">The program's, or Spruit's own.</param>
/// <param name="limit">So long Spruit tries. Null for no limit.</param>
/// <param name="worked">
/// Whether a name and a token have ever worked for this hub. Without that, there is no other try for want of them. All reads of the hub share it: one that begins after
/// another has worked need not find it out anew.
/// </param>
/// <param name="clock">The clock.</param>
internal sealed class HubTries(IRetryStrategy strategy, TimeSpan? limit, StorageMemory worked, TimeProvider clock)
{
    /// <summary>Null as long as no receiver is needed.</summary>
    private RequestSteps? _steps;

    /// <summary>The request's time without the stretch that runs now.</summary>
    private TimeSpan _ran;

    /// <summary>Since when its time runs, on the clock's own count. Null while it stands still.</summary>
    private long? _runsSince;

    /// <summary>When the wait that is under way began, on the same count. Null if there is none.</summary>
    private long? _waitsSince;

    /// <summary>What is left of the wait, after <see cref="HubTryStep.Wait"/>.</summary>
    public TimeSpan ToWait { get; private set; }

    /// <summary>Why there is no other try, after <see cref="HubTryStep.Over"/>.</summary>
    public RequestEnd? End { get; private set; }

    /// <summary>The time that is left for all tries. Null if there is no limit.</summary>
    public TimeSpan? Left => LeftAfter(Elapsed);

    private TimeSpan Elapsed =>
        _runsSince is { } since ? TimeSpan.FromTicks(_ran.Ticks + clock.GetElapsedTime(since).Ticks) : _ran;

    private TimeSpan? LeftAfter(TimeSpan elapsed) =>
        limit is { } all ? TimeSpan.FromTicks(all.Ticks - elapsed.Ticks) : null;

    private RequestTime Now
    {
        get
        {
            TimeSpan elapsed = Elapsed;
            return new RequestTime(elapsed, LeftAfter(elapsed));
        }
    }

    /// <summary>
    /// Goes on until something is to be opened or waited for. Asked again without anything in between, it says the same, and a wait has less left. So a caller that gives
    /// up and comes back loses no try and begins none twice.
    /// </summary>
    public HubTryStep Next()
    {
        if (End is not null)
        {
            return HubTryStep.Over;
        }
        RequestSteps steps = _steps ??= Begin();
        while (true)
        {
            switch (steps.Step)
            {
                case RequestStep.Prepare:
                    steps.Ready(Now);
                    break;
                case RequestStep.Wait:
                    if (!HasPassed(steps.Wait))
                    {
                        return HubTryStep.Wait;
                    }
                    steps.WaitIsOver(Now);
                    break;
                case RequestStep.Pause:
                    if (!HasPassed(RequestSteps.PauseAfterNo))
                    {
                        return HubTryStep.Wait;
                    }
                    steps.PauseIsOver(Now);
                    break;
                case RequestStep.Send:
                    return HubTryStep.Open;
                case RequestStep.Done:
                    Finish(steps);
                    return HubTryStep.Over;
                default:
                    Ask(steps);
                    break;
            }
        }
    }

    /// <summary>The receiver is open, and nothing has to come back, or all has come back. From here on the time stands still.</summary>
    public void StandStill()
    {
        _ran = Elapsed;
        _runsSince = null;
    }

    /// <summary>The try has failed. The time runs on from where it stood.</summary>
    /// <param name="why">What the strategy hears of it.</param>
    public void Failed(RetryFailure why)
    {
        _runsSince ??= clock.GetTimestamp();
        _steps?.TryIsOver(new TryOutcome(why), Now);
    }

    /// <summary>
    /// The connection is repaired, or the hub's answer ends the read. The strategy hears of it at once, and the next break begins anew. If the strategy throws,
    /// <see cref="End"/> has that.
    /// </summary>
    public void Answered()
    {
        if (_steps is { Step: RequestStep.Send } steps)
        {
            steps.TryIsOver(new TryOutcome(Failure: null), Now);
            Conclude(steps);
        }
    }

    /// <summary>
    /// The time is up, or the program needs no receiver any more. The strategy hears of a wait that it has granted, and <see cref="End"/> says the rest.
    /// </summary>
    /// <param name="isCancelled">The program has given it up.</param>
    public void Stop(bool isCancelled)
    {
        if (_steps is { } steps)
        {
            steps.Stop(isCancelled, Now);
            Conclude(steps);
        }
    }

    private RequestSteps Begin()
    {
        _ran = TimeSpan.Zero;
        _runsSince = clock.GetTimestamp();
        return new RequestSteps(RequestNumbers.Next(), RequestKind.OpenReceiver, worked);
    }

    /// <summary>The request has its end, but for what the strategy has yet to hear.</summary>
    private void Conclude(RequestSteps steps)
    {
        while (steps.Step is RequestStep.TellEnded)
        {
            Ask(steps);
        }
        Finish(steps);
    }

    private void Finish(RequestSteps steps)
    {
        _steps = null;
        _runsSince = null;
        _waitsSince = null;
        // After an answer there is just nothing to try now.
        End = steps.End is { Reason: not RequestEndReason.Answered } end ? end : null;
    }

    /// <summary>Whether so much time has gone by since this was asked first.</summary>
    private bool HasPassed(TimeSpan wait)
    {
        long since = _waitsSince ??= clock.GetTimestamp();
        ToWait = TimeSpan.FromTicks(wait.Ticks - clock.GetElapsedTime(since).Ticks);
        if (ToWait > TimeSpan.Zero)
        {
            return false;
        }
        _waitsSince = null;
        return true;
    }

    /// <summary>Calls the strategy. What it throws ends the request (decision 0110, point 16).</summary>
    private void Ask(RequestSteps steps)
    {
        RequestStep step = steps.Step;
        TimeSpan? wait = null;
        bool yes = false;
        try
        {
            switch (step)
            {
                case RequestStep.AskWaitBefore:
                    wait = strategy.WaitBefore(steps.Context);
                    break;
                case RequestStep.AskMaySend:
                    yes = strategy.MaySend(steps.Context);
                    break;
                default:
                    strategy.Ended(steps.Context, steps.Result);
                    break;
            }
        }
#pragma warning disable CA1031 // The program's own code runs here. What it throws ends the read with that exception.
        catch (Exception thrown)
#pragma warning restore CA1031
        {
            steps.Threw(thrown, Now);
            return;
        }
        if (step is RequestStep.AskWaitBefore)
        {
            steps.Granted(wait, Now);
        }
        else if (step is RequestStep.AskMaySend)
        {
            steps.MayGo(yes, Now);
        }
        else
        {
            steps.Told(Now);
        }
    }
}
