namespace Spruit.EventHubs.Retries;

/// <summary>
/// One request with all its tries. <see cref="RequestSteps"/> says what comes next, and this does it: it asks the strategy, waits and
/// sends.
/// </summary>
/// <param name="kind">What the request is for.</param>
/// <param name="work">Prepares and sends it.</param>
/// <param name="strategy">The program's, or Spruit's own.</param>
/// <param name="hub">What the hub remembers of storage.</param>
/// <param name="limit">For all tries, the waits, room and the token. Null for none.</param>
/// <param name="clock">The clock.</param>
/// <param name="cancellationToken">The program's.</param>
internal sealed class RequestRun<T>(
    RequestKind kind,
    IRequestWork<T> work,
    IRetryStrategy strategy,
    StorageMemory hub,
    TimeSpan? limit,
    TimeProvider clock,
    CancellationToken cancellationToken
)
{
    /// <summary>The limit runs from here: the request is made when the page or the part is needed.</summary>
    private readonly long _began = clock.GetTimestamp();
    private readonly RequestSteps _steps = new(RequestNumbers.Next(), kind, hub);

    /// <summary>What the last try has brought that was answered or failed.</summary>
    private T? _brought;

    /// <summary>The strategy has granted a wait, and has not been told yet what came of it.</summary>
    private bool _owesEnd;

    /// <summary>The last try has been answered, so that what it has brought is no failure's.</summary>
    private bool _isAnswer;

    private RequestTime Now
    {
        get
        {
            TimeSpan elapsed = clock.GetElapsedTime(_began);
            TimeSpan? left = limit is { } all ? TimeSpan.FromTicks(all.Ticks - elapsed.Ticks) : null;
            return new RequestTime(elapsed, left);
        }
    }

    /// <summary>
    /// Goes through all tries until the request is over. <see cref="Take"/> says how it ended. It fails only for a reason that no rule foresees, such as for
    /// want of memory. Then the strategy still hears of the end of a wait that it has granted.
    /// </summary>
    public async Task RunAsync()
    {
        try
        {
            await GoThroughAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            TellWhatIsOwed();
            throw;
        }
    }

    private void TellWhatIsOwed()
    {
        if (!_owesEnd)
        {
            return;
        }
        _owesEnd = false;
        try
        {
            strategy.Ended(_steps.Context, _steps.Step is RequestStep.TellEnded ? _steps.Result : TryResult.Abandoned);
        }
#pragma warning disable CA1031 // The program's own code. The first failure counts.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Whoever waits hears the first one.
        }
    }

    private async Task GoThroughAsync()
    {
        while (_steps.Step is not RequestStep.Done)
        {
            switch (_steps.Step)
            {
                case RequestStep.Prepare:
                    if (await PrepareAsync(isAfterWait: false).ConfigureAwait(false))
                    {
                        GoOn(_steps.Ready);
                    }
                    break;
                case RequestStep.Wait:
                    if (
                        await WaitAsync(_steps.Wait).ConfigureAwait(false)
                        && (work.HasToken || await PrepareAsync(isAfterWait: true).ConfigureAwait(false))
                    )
                    {
                        GoOn(_steps.WaitIsOver);
                    }
                    break;
                case RequestStep.Send:
                    await SendAsync().ConfigureAwait(false);
                    break;
                case RequestStep.Pause:
                    if (await WaitAsync(RequestSteps.PauseAfterNo).ConfigureAwait(false))
                    {
                        GoOn(_steps.PauseIsOver);
                    }
                    break;
                default:
                    Ask();
                    break;
            }
        }
    }

    /// <summary>How it ended, as the program gets it now: if it has cancelled in the meantime, that goes before another error.</summary>
    /// <exception cref="InvalidOperationException">The request is not over.</exception>
    public RequestResult<T> Take()
    {
        HearCancellation();
        RequestEnd end = _steps.End ?? throw new InvalidOperationException("The request is not over.");
        // The strategy can throw when it hears of an answer. Then nobody gets that, and it is not what a failure has left.
        bool isLost = _isAnswer && end.Reason is not RequestEndReason.Answered;
        return new RequestResult<T>(end, isLost ? default : _brought);
    }

    /// <summary>Tells the steps what is over now. If the program has cancelled in the meantime, they hear that and nothing else.</summary>
    private void GoOn(Action<RequestTime> isOver)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _steps.Stop(isCancelled: true, Now);
        }
        else
        {
            isOver(Now);
        }
    }

    /// <summary>
    /// Calls the strategy. A cancellation that came meanwhile is heard before a try goes out. After the other two calls, the next wait
    /// hears it.
    /// </summary>
    private void Ask()
    {
        RequestStep step = _steps.Step;
        TimeSpan? wait = null;
        bool yes = false;
        Exception? thrown = null;
        try
        {
            switch (step)
            {
                case RequestStep.AskWaitBefore:
                    wait = strategy.WaitBefore(_steps.Context);
                    _owesEnd = wait is not null;
                    break;
                case RequestStep.AskMaySend:
                    yes = strategy.MaySend(_steps.Context);
                    break;
                default:
                    _owesEnd = false;
                    strategy.Ended(_steps.Context, _steps.Result);
                    break;
            }
        }
#pragma warning disable CA1031 // The program's own code runs here. What it throws ends the read with that exception (decision 0090, point 11).
        catch (Exception exception)
#pragma warning restore CA1031
        {
            thrown = exception;
        }
        // Not in there: if this fails, it was not the strategy that threw.
        if (thrown is not null)
        {
            _steps.Threw(thrown, Now);
        }
        else if (step is RequestStep.AskWaitBefore)
        {
            _steps.Granted(wait, Now);
        }
        else if (step is RequestStep.AskMaySend)
        {
            HearCancellation();
            _steps.MayGo(yes, Now);
        }
        else
        {
            _steps.Told(Now);
        }
    }

    private void HearCancellation()
    {
        if (cancellationToken.IsCancellationRequested)
        {
            _steps.Stop(isCancelled: true, Now);
        }
    }

    /// <summary>Gets room and a token, before a question for a wait or after one.</summary>
    /// <returns>False if the request does not go on from here.</returns>
    private async Task<bool> PrepareAsync(bool isAfterWait)
    {
        bool isCancelled = cancellationToken.IsCancellationRequested;
        if (isCancelled || Now.IsUp)
        {
            _steps.Stop(isCancelled, Now);
            return false;
        }
        if (work.KeepsTime)
        {
            return await PrepareAsync(isAfterWait, cancellationToken).ConfigureAwait(false) || HearWhyNot();
        }
        WorkStop stop = new();
        using RequestWait wait = new(clock, _began, limit, countsSilence: false, cancellationToken);
        Task<bool> prepared = PrepareAsync(isAfterWait, stop.Token);
        wait.ComesWith(prepared);
        WaitEnd end = await wait.SettledAsync().ConfigureAwait(false);
        if (end is not WaitEnd.Came)
        {
            _steps.Stop(end is WaitEnd.Cancelled, Now);
            stop.Tell();
            return false;
        }
        if (await prepared.ConfigureAwait(false))
        {
            return true;
        }
        if (wait.CameAfter(limit))
        {
            // The strategy can block this thread beyond the limit while a token is looked for. What was over first counts.
            _steps.Stop(isCancelled: false, Now);
        }
        else
        {
            _steps.HasNoToken(Now);
        }
        return false;
    }

    private Task<bool> PrepareAsync(bool isAfterWait, CancellationToken stop) =>
        isAfterWait ? work.PrepareAfterWaitAsync(Now.Left, stop) : work.PrepareAsync(Now.Left, stop);

    /// <summary>The preparation has brought nothing, and says why. That was decided once, so nobody looks at the time again.</summary>
    /// <returns>False: the request does not go on from here.</returns>
    private bool HearWhyNot()
    {
        switch (work.NotPrepared)
        {
            case { Reason: RequestEndReason.StrategyThrew, Exception: { } exception }:
                _steps.TokenThrew(exception, Now);
                break;
            case { Reason: var reason }:
                _steps.Stop(reason is RequestEndReason.Cancelled, Now);
                break;
            default:
                _steps.HasNoToken(Now);
                break;
        }
        return false;
    }

    /// <summary>The moment when this time has passed from now on, counted from the request's beginning. It cannot overflow.</summary>
    private TimeSpan After(TimeSpan time)
    {
        long now = Now.Elapsed.Ticks;
        return TimeSpan.FromTicks(now > long.MaxValue - time.Ticks ? long.MaxValue : now + time.Ticks);
    }

    /// <summary>Lets the time pass.</summary>
    /// <returns>False if the request does not go on from here.</returns>
    private async Task<bool> WaitAsync(TimeSpan time)
    {
        if (time == TimeSpan.Zero)
        {
            return true;
        }
        TimeSpan until = After(time);
        using RequestWait wait = new(
            clock,
            _began,
            limit < until ? limit : until,
            countsSilence: false,
            cancellationToken
        );
        if (await wait.SettledAsync().ConfigureAwait(false) is WaitEnd.TimeIsOver)
        {
            // If the limit is over too, the steps see that by the time.
            return true;
        }
        _steps.Stop(isCancelled: true, Now);
        return false;
    }

    /// <summary>
    /// Sends one try, and gives it up when the time is up, the program cancels or storage is silent. An answer that comes
    /// later is dropped.
    /// </summary>
    private async Task SendAsync()
    {
        WorkStop stop = new();
        using RequestWait wait = new(clock, _began, limit, countsSilence: true, cancellationToken);
        TryAnswer<T>? came = null;
        WaitEnd end;
        try
        {
            Task<TryAnswer<T>> sent = work.SendAsync(wait, stop.Token);
            wait.ComesWith(sent);
            end = await wait.SettledAsync().ConfigureAwait(false);
            // An outcome that is there goes before the limit and a cancellation, also if the wait has heard of those first. It does not go before
            // the silence: the first byte of an answer that comes in time would have ended that.
            if (end is not WaitEnd.Silence && sent.IsCompleted)
            {
                came = await sent.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Memory can be lacking for a timer, or for the try itself. Nobody would wait for the try any more, and nobody would tell it.
            work.TryIsOver(counts: false);
            stop.Tell();
            throw;
        }
        if (came is { } answer)
        {
            _brought = answer.Answer;
            _isAnswer = answer.Outcome.Failure is null;
            work.TryIsOver(counts: true);
            _steps.TryIsOver(answer.Outcome, Now);
            return;
        }
        work.TryIsOver(counts: false);
        if (end is WaitEnd.Silence)
        {
            FailsWithNothing(RetryFailure.NoAnswer);
        }
        else
        {
            _steps.Stop(end is WaitEnd.Cancelled, Now);
        }
        stop.Tell();
    }

    /// <summary>The try has failed and has left nothing. What an earlier one has left does not belong to this failure.</summary>
    private void FailsWithNothing(RetryFailure failure)
    {
        _brought = default;
        _steps.TryIsOver(new TryOutcome(failure), Now);
    }
}

/// <summary>
/// Tells work that nobody waits for it any more. The request does not wait for this either: the program's credential can hear of it, and
/// what it does then can take long or throw. Such an exception is looked at here and dropped, since its text can hold a secret. Otherwise .NET
/// would tell the whole program of it.
/// </summary>
#pragma warning disable CA1001, IDISP006 // The work can use the token for as long as it runs. Without a timer or a wait handle, the source holds nothing that has to be freed.
internal sealed class WorkStop
#pragma warning restore CA1001, IDISP006
{
    private readonly CancellationTokenSource _source = new();

    public CancellationToken Token => _source.Token;

#pragma warning disable MA0134 // Nobody is left who could wait for it.
    public void Tell() =>
        _ = _source
            .CancelAsync()
            .ContinueWith(
                static told => told.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
#pragma warning restore MA0134
}

/// <summary>The numbers of the requests, one after the other for the whole process (decision 0090, point 1).</summary>
internal static class RequestNumbers
{
    private static long s_last;

    public static long Next() => Interlocked.Increment(ref s_last);
}
