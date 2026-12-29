using System.Runtime.CompilerServices;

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

    /// <summary>What the last look at the clock has said.</summary>
    private RequestTime _last;

    /// <summary>What <see cref="Note"/> has written down: that the strategy threw, or that memory was lacking. Null if neither has happened.</summary>
    private RequestEndReason? _first;

    /// <summary>What the strategy threw then.</summary>
    private Exception? _thrown;

    /// <summary>What the one look at that has found. If memory was lacking and nothing was thrown, it is a lack too.</summary>
    private LackLook _lack;

    private RequestTime Now
    {
        get
        {
            TimeSpan elapsed = clock.GetElapsedTime(_began);
            TimeSpan? left = limit is { } all ? TimeSpan.FromTicks(all.Ticks - elapsed.Ticks) : null;
            return _last = new RequestTime(elapsed, left);
        }
    }

    /// <summary>
    /// Writes down that the strategy has thrown, or that memory was lacking. The first one stays. This makes no object, reads no clock and calls nobody, so nothing
    /// can go wrong here. Only the look for a lack of memory goes before it, and that never fails.
    /// </summary>
    /// <remarks>
    /// Only these two are written down here. An answer, a cancellation and each other end stand in <see cref="RequestSteps"/>, and a try that was given up tells nobody
    /// what comes of it. <see cref="EndWith"/> sees both sides, and says which one counts.
    /// </remarks>
    /// <param name="reason">Which of the two.</param>
    /// <param name="exception">What the strategy threw.</param>
    /// <param name="lack">What a look at that has found.</param>
    private void Note(RequestEndReason reason, Exception? exception, LackLook lack)
    {
        if (_first is null)
        {
            _first = reason;
            _thrown = exception;
            _lack = lack;
        }
    }

    /// <summary>The strategy has thrown.</summary>
    private void NoteThrown(Exception thrown) =>
        Note(RequestEndReason.StrategyThrew, thrown, LackOfMemory.LookAt(thrown));

    private void NoteLack() => Note(RequestEndReason.LacksMemory, exception: null, LackLook.Inside);

    /// <summary>The run itself has failed. That counts as a lack of memory if it is one, and otherwise as a mistake of Spruit's own.</summary>
    private void NoteIfLack(Exception failure)
    {
        if (LackOfMemory.IsIn(failure))
        {
            NoteLack();
        }
    }

    /// <summary>
    /// Goes through all tries until the request is over. <see cref="Take"/> says how it ended. It fails only for a mistake of Spruit's own, such as one of its clock.
    /// Then the strategy still hears of the end of a wait that it has granted.
    /// </summary>
    public async Task RunAsync()
    {
        // The loop stands here, and not in an async method of its own: if this one can't begin to wait, the loop has ended too. Otherwise it could go on, and call the
        // strategy beside what follows.
        try
        {
            while (_first is null && _steps.Step is not RequestStep.Done)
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
        catch (Exception failure)
        {
            NoteIfLack(failure);
            EndAsNoted();
            if (_first is null)
            {
                throw;
            }
            return;
        }
        if (_first is not null)
        {
            EndAsNoted();
        }
    }

    /// <summary>The strategy hears of the end, and what was noted ends the request, by then or by what the strategy does now.</summary>
    private void EndAsNoted()
    {
        // The time comes first, since the strategy can take long.
        RequestTime now = _last;
        try
        {
            now = Now;
        }
#pragma warning disable CA1031 // Whatever a clock throws. What came first counts, and then the last look at the clock has to do.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Nothing to do.
        }
        TellWhatIsOwed();
        if (_first is { } first)
        {
            EndWith(first, now);
        }
    }

    /// <summary>
    /// The one place that decides between what was noted and what had ended the request before. Both take the place of an answer: nobody gets that then. Only a lack of
    /// memory takes the place of another end, also one inside of what the strategy threw (decision 0130, points 13 and 15). A cancellation takes the place of any other
    /// end but these two and an answer, until the program has the end (<see cref="Take"/>).
    /// </summary>
    private void EndWith(RequestEndReason first, RequestTime now)
    {
        bool cameLater = _steps.Settled is not (null or RequestEndReason.Answered);
        if (cameLater && _lack is LackLook.None)
        {
            _steps.EndsAsSettled();
        }
        else if (cameLater && _lack is LackLook.OnlyForTheLook)
        {
            // What the strategy threw holds no lack, so that alone would not take the place of the other end.
            _steps.EndsWith(RequestEndReason.LacksMemory, exception: null, now);
        }
        else
        {
            _steps.EndsWith(first, _thrown, now);
        }
    }

    /// <summary>
    /// The strategy hears of the end of a wait that it has granted, if it has not heard of it yet. If memory was lacking or it has thrown, the wait came to nothing for
    /// it, also if storage had answered (decision 0130, point 13).
    /// </summary>
    private void TellWhatIsOwed()
    {
        if (!_owesEnd)
        {
            return;
        }
        bool isKnown = _first is null && _steps.Step is RequestStep.TellEnded;
        try
        {
            strategy.Ended(_steps.Context, isKnown ? _steps.Result : TryResult.Abandoned);
        }
#pragma warning disable CA1031 // The program's own code. What came first counts, but a mistake of Spruit's own does not hide a lack of memory.
        catch (Exception thrown)
#pragma warning restore CA1031
        {
            LackLook lack = LackOfMemory.LookAt(thrown);
            if (lack is LackLook.Inside)
            {
                Note(RequestEndReason.StrategyThrew, thrown, lack);
            }
            else if (lack is LackLook.OnlyForTheLook)
            {
                NoteLack();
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
            NoteThrown(exception);
            return;
        }
        // Not in there: if this fails, it was not the strategy that threw.
        if (step is RequestStep.AskWaitBefore)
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
            // It is only kept here, or takes the place of an end that has its time already. So no look at the clock is needed.
            _steps.Stop(isCancelled: true, _last);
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
        RequestWait wait = new(clock, _began, limit, countsSilence: false, cancellationToken);
        await using ConfiguredAsyncDisposable letsGo = wait.ConfigureAwait(false);
        try
        {
            return await PrepareWithinAsync(wait, isAfterWait).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // Before the wait is let go of, since that can fail too.
            NoteIfLack(failure);
            throw;
        }
    }

    /// <summary>The same with a wait that ends it at the limit or with a cancellation.</summary>
    private async Task<bool> PrepareWithinAsync(RequestWait wait, bool isAfterWait)
    {
        WorkStop stop = new();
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
            return false;
        }
        return HearWhyNot();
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
                NoteThrown(exception);
                break;
            case { Reason: RequestEndReason.LacksMemory }:
                NoteLack();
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
        RequestWait wait = new(clock, _began, limit < until ? limit : until, countsSilence: false, cancellationToken);
        await using ConfiguredAsyncDisposable letsGo = wait.ConfigureAwait(false);
        try
        {
            if (await wait.SettledAsync().ConfigureAwait(false) is WaitEnd.TimeIsOver)
            {
                // If the limit is over too, the steps see that by the time.
                return true;
            }
            _steps.Stop(isCancelled: true, Now);
            return false;
        }
        catch (Exception failure)
        {
            // Before the wait is let go of, since that can fail too.
            NoteIfLack(failure);
            throw;
        }
    }

    /// <summary>
    /// Sends one try, and gives it up when the time is up, the program cancels or storage is silent. An answer that comes
    /// later is dropped.
    /// </summary>
    private async Task SendAsync()
    {
        WorkStop stop = new();
        RequestWait wait = new(clock, _began, limit, countsSilence: true, cancellationToken);
        await using ConfiguredAsyncDisposable letsGo = wait.ConfigureAwait(false);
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
        catch (Exception failure)
        {
            // Memory can be lacking for a timer, or for the try itself. The wait is let go of behind this, and that can fail too.
            NoteIfLack(failure);
            // Nobody would wait for the try any more, and nobody would tell it.
            work.TryIsOver(counts: false);
            stop.Tell();
            throw;
        }
        if (came is { } answer)
        {
            _brought = answer.Answer;
            _isAnswer = answer.Outcome is { Failure: null, LacksMemory: false };
            if (answer.Outcome.LacksMemory)
            {
                NoteLack();
            }
            work.TryIsOver(counts: true);
            if (_first is null)
            {
                _steps.TryIsOver(answer.Outcome, Now);
            }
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
