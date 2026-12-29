using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What is to be done next for a request.</summary>
internal enum RequestStep
{
    /// <summary>
    /// See to it that it has the room and the token that it needs. This comes before each question for a wait, since a token can run out during a try.
    /// </summary>
    Prepare,

    /// <summary>Call <see cref="IRetryStrategy.WaitBefore"/>.</summary>
    AskWaitBefore,

    /// <summary>Wait for <see cref="RequestSteps.Wait"/>, and see to it that the token is still good then.</summary>
    Wait,

    /// <summary>Call <see cref="IRetryStrategy.MaySend"/>.</summary>
    AskMaySend,

    /// <summary>Send it. That happens at once, before anything else is told: the try counts from here on.</summary>
    Send,

    /// <summary>Call <see cref="IRetryStrategy.Ended"/> with <see cref="RequestSteps.Result"/>.</summary>
    TellEnded,

    /// <summary>Wait for <see cref="RequestSteps.PauseAfterNo"/>.</summary>
    Pause,

    /// <summary>Nothing. <see cref="RequestSteps.End"/> says how it ended.</summary>
    Done,
}

/// <summary>The time of a request at one moment.</summary>
/// <param name="Elapsed">Since it began.</param>
/// <param name="Left">Until its limit. Null if it has none.</param>
/// <param name="IsOptional">
/// At this moment, it goes on without the answer if there is any trouble: a new token is fetched while the old one is still good. Once that
/// has run out, or Spruit has dropped it because storage refused it, the same request is like any other.
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RequestTime(TimeSpan Elapsed, TimeSpan? Left, bool IsOptional = false)
{
    public bool IsUp => Left <= TimeSpan.Zero;
}

/// <summary>
/// The order in which a request asks its strategy, waits, is sent and ends (decisions 0085, 0086, 0090 and 0093). It is told what has
/// happened and says what is to be done next. It has no clock, waits for nothing and calls nobody.
/// </summary>
/// <remarks>
/// Not for several threads at once. While the strategy is being called, only <see cref="Stop"/> may come, since Spruit cannot
/// interrupt it: the stop is kept, and counts when the call has returned.
/// </remarks>
/// <param name="number">The request's number.</param>
/// <param name="kind">What it is for.</param>
/// <param name="hub">What the hub remembers of the service.</param>
internal sealed class RequestSteps(long number, RequestKind kind, StorageMemory hub)
{
    /// <summary>So that a strategy that always says no keeps no processor busy.</summary>
    public static readonly TimeSpan PauseAfterNo = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// So long a try can last while nobody needs the answer yet. A request with no more time than that does not begin one (decision 0107).
    /// </summary>
    public static readonly TimeSpan LongestOptionalTry = TimeSpan.FromSeconds(30);

    private long _failedTries;
    private long _tries;
    private RetryFailure? _lastFailure;
    private int? _httpStatus;

    /// <summary>The wait that storage asked for with the last failure.</summary>
    private TimeSpan? _requestedWait;

    /// <summary>When the last try failed, counted from the request's beginning.</summary>
    private TimeSpan _failedAt;

    /// <summary>A stop that came during a call. A cancellation goes before the end of the limit.</summary>
    private RequestEndReason? _stop;
    private RequestEnd? _end;

    /// <summary>How many tries went out so far.</summary>
    public long Tries => _tries;

    /// <summary>Why the last failed try failed. Null if none has.</summary>
    public RetryFailure? LastFailure => _lastFailure;

    /// <summary>What to do now.</summary>
    public RequestStep Step { get; private set; } = RequestStep.Prepare;

    /// <summary>What the strategy is told with the next call.</summary>
    public RetryContext Context { get; private set; }

    /// <summary>How long to wait, in <see cref="RequestStep.Wait"/>.</summary>
    public TimeSpan Wait { get; private set; }

    /// <summary>What came of the wait that was granted, in <see cref="RequestStep.TellEnded"/>.</summary>
    public TryResult Result { get; private set; }

    /// <summary>How the request ended. Null until then.</summary>
    public RequestEnd? End => Step is RequestStep.Done ? _end : null;

    /// <summary>
    /// Why the request ends, also while the strategy has yet to hear of its last wait. Null if nothing has ended it so far. What the
    /// strategy throws then can still take the place of an answer, and of an end that was not needed.
    /// </summary>
    public RequestEndReason? Settled => _end?.Reason;

    /// <summary>The room and the token that it needs are there.</summary>
    public void Ready(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.Prepare);
        Ask(RequestStep.AskWaitBefore, now);
    }

    /// <summary>What the strategy threw when it heard of its last wait changes nothing. So the request is over, as it was settled.</summary>
    public void EndsAsSettled()
    {
        Debug.Assert(_end is not null);
        Close(_end.GetValueOrDefault());
    }

    /// <summary>
    /// The request is over, whatever was to come next, and whatever had ended it: the strategy has thrown, or there was not enough memory. The strategy has heard of its
    /// last wait already.
    /// </summary>
    public void EndsWith(RequestEndReason reason, Exception? exception, RequestTime now)
    {
        Debug.Assert(reason is RequestEndReason.StrategyThrew or RequestEndReason.LacksMemory);
        Close(EndOf(reason, now) with { Exception = exception });
    }

    /// <summary>The token did not come, before a question or after a wait.</summary>
    public void HasNoToken(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.Prepare or RequestStep.Wait);
        Finish(RequestEndReason.NoToken, now);
    }

    /// <summary>The strategy has answered <see cref="RequestStep.AskWaitBefore"/>.</summary>
    public void Granted(TimeSpan? wait, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.AskWaitBefore);
        if (wait is not { } granted)
        {
            // Nothing was granted, so nothing is owed. It counts also if the limit has passed meanwhile.
            Close(
                now.IsOptional ? RequestEndReason.NotNeeded
                    : _tries == 0 ? RequestEndReason.Refused
                    : RequestEndReason.GivenUp,
                now
            );
            return;
        }
        Wait = granted > TimeSpan.Zero ? granted : TimeSpan.Zero;
        Step = RequestStep.Wait;
        if (StopAt(now) is { } stop)
        {
            Finish(stop, now);
        }
        else if (now.IsOptional && Wait > TimeSpan.Zero)
        {
            Finish(RequestEndReason.NotNeeded, now);
        }
        else if (Wait >= now.Left)
        {
            Finish(RequestEndReason.WaitTooLong, now);
        }
    }

    /// <summary>The wait is over, and the token is good.</summary>
    public void WaitIsOver(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.Wait);
        Ask(RequestStep.AskMaySend, now);
    }

    /// <summary>The strategy has answered <see cref="RequestStep.AskMaySend"/>.</summary>
    public void MayGo(bool yes, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.AskMaySend);
        if (StopAt(now) is { } stop)
        {
            Finish(stop, now);
        }
        else if (yes)
        {
            _tries++;
            Step = RequestStep.Send;
        }
        else if (now.IsOptional)
        {
            Finish(RequestEndReason.NotNeeded, now);
        }
        else
        {
            Tell(TryResult.Abandoned);
        }
    }

    /// <summary>The try is over. It counts as it is, also if the time is up by now or the program has cancelled.</summary>
    public void TryIsOver(TryOutcome outcome, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.Send);
        if (outcome.LacksMemory)
        {
            // Also if the service had answered: nobody could take that in, so it says nothing of the service (decision 0130, point 13).
            Finish(RequestEndReason.LacksMemory, now);
            return;
        }
        if (outcome.Failure is not { } failure)
        {
            _end = EndOf(RequestEndReason.Answered, now);
            Tell(TryResult.Answered);
            return;
        }
        _failedTries++;
        _lastFailure = failure;
        _httpStatus = failure is RetryFailure.Busy or RetryFailure.ServerError ? outcome.HttpStatus : null;
        _requestedWait = outcome.RequestedWait;
        _failedAt = now.Elapsed;
        if (!AllowsAnother(failure))
        {
            _end = EndOf(RequestEndReason.Failed, now);
        }
        else if (StopAt(now) is { } stop)
        {
            // Without any time left, the request has failed here, and not only once the strategy has been told.
            _end = EndOf(stop, now);
        }
        else if (now.IsOptional)
        {
            _end = EndOf(RequestEndReason.NotNeeded, now);
        }
        Tell(TryResult.Failed);
    }

    /// <summary>The strategy has returned from <see cref="RequestStep.TellEnded"/>.</summary>
    public void Told(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.TellEnded);
        if (_end is { } end)
        {
            Close(end);
        }
        else
        {
            GoOnWith(Result is TryResult.Abandoned ? RequestStep.Pause : RequestStep.Prepare, now);
        }
    }

    /// <summary>The pause after a no is over.</summary>
    public void PauseIsOver(RequestTime now)
    {
        Debug.Assert(Step is RequestStep.Pause);
        GoOnWith(RequestStep.Prepare, now);
    }

    /// <summary>
    /// The time is up, or the program has cancelled. During a call to the strategy, this is only kept. If the request has ended with an
    /// error, a cancellation still goes before that, as long as the program has not taken the end.
    /// </summary>
    public void Stop(bool isCancelled, RequestTime now)
    {
        RequestEndReason reason = isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp;
        _stop = _stop is RequestEndReason.Cancelled ? _stop : reason;
        switch (Step)
        {
            case RequestStep.AskWaitBefore or RequestStep.AskMaySend or RequestStep.TellEnded:
                break;
            case RequestStep.Done:
                _end = Final(_end.GetValueOrDefault());
                break;
            default:
                Finish(reason, now);
                break;
        }
    }

    /// <summary>The strategy has thrown. If it does so twice, the first exception stays.</summary>
    public void Threw(Exception exception, RequestTime now)
    {
        Debug.Assert(Step is RequestStep.AskWaitBefore or RequestStep.AskMaySend or RequestStep.TellEnded);
        RequestEnd end = EndOf(RequestEndReason.StrategyThrew, now) with { Exception = exception };
        switch (Step)
        {
            case RequestStep.AskWaitBefore:
                Close(end);
                break;
            case RequestStep.AskMaySend:
                _end = end;
                Tell(TryResult.Abandoned);
                break;
            default:
                bool isHidden = _end?.Reason switch
                {
                    null or RequestEndReason.Answered => false,
                    // These two stay, whatever Ended throws: the one that came first counts.
                    RequestEndReason.StrategyThrew or RequestEndReason.LacksMemory => true,
                    // Whatever else has ended the request came first too, but hides no lack of memory (decision 0130, point 15).
                    _ => !LackOfMemory.IsIn(exception),
                };
                Close(isHidden ? _end.GetValueOrDefault() : end);
                break;
        }
    }

    /// <summary>Goes on, unless the request has to stop here.</summary>
    private void GoOnWith(RequestStep step, RequestTime now)
    {
        if (StopAt(now) is { } stop)
        {
            Finish(stop, now);
        }
        else
        {
            Step = step;
        }
    }

    /// <summary>Asks, unless the request has to stop here.</summary>
    private void Ask(RequestStep question, RequestTime now)
    {
        GoOnWith(question, now);
        if (Step != question)
        {
            // The strategy hears of its last wait with the values of the last question.
            return;
        }
        // The time that has passed is taken from storage's wait, so nothing can overflow.
        TimeSpan passed = TimeSpan.FromTicks(now.Elapsed.Ticks - _failedAt.Ticks);
        Context = new RetryContext
        {
            RequestNumber = number,
            Kind = kind,
            FailedTries = _failedTries,
            LastFailure = _lastFailure,
            HttpStatus = _httpStatus,
            Elapsed = now.Elapsed,
            TimeLeft = now.Left,
            RequestedWait =
                _requestedWait is { } wait && wait > passed ? TimeSpan.FromTicks(wait.Ticks - passed.Ticks) : null,
        };
    }

    private RequestEndReason? StopAt(RequestTime now) => _stop ?? (now.IsUp ? RequestEndReason.TimeIsUp : null);

    /// <summary>Ends the request. A wait that was granted gets its result first.</summary>
    private void Finish(RequestEndReason reason, RequestTime now)
    {
        if (Step is RequestStep.Wait or RequestStep.AskMaySend or RequestStep.Send)
        {
            _end = EndOf(reason, now);
            Tell(TryResult.Abandoned);
        }
        else
        {
            Close(reason, now);
        }
    }

    private void Tell(TryResult result)
    {
        Result = result;
        Step = RequestStep.TellEnded;
    }

    private void Close(RequestEndReason reason, RequestTime now) => Close(EndOf(reason, now));

    private void Close(RequestEnd end)
    {
        _end = Final(end);
        Step = RequestStep.Done;
    }

    /// <summary>
    /// A cancellation goes before any other error, as long as that has not come out. An answer stays, and so do what the strategy threw and a lack of memory.
    /// The request was over when it was over.
    /// </summary>
    private RequestEnd Final(RequestEnd end) =>
        _stop is RequestEndReason.Cancelled
        && end.Reason
            is not (RequestEndReason.Answered or RequestEndReason.StrategyThrew or RequestEndReason.LacksMemory)
            ? end with
            {
                Reason = RequestEndReason.Cancelled,
            }
            : end;

    private RequestEnd EndOf(RequestEndReason reason, RequestTime now) =>
        new(reason, now.Elapsed, _tries, _lastFailure);

    /// <summary>Without a token or the account's name, there is another try only if the hub has had it once.</summary>
    private bool AllowsAnother(RetryFailure failure) =>
        failure switch
        {
            RetryFailure.NoToken => hub.HasHadToken,
            RetryFailure.HostNotFound => hub.HasFoundName,
            _ => true,
        };
}
