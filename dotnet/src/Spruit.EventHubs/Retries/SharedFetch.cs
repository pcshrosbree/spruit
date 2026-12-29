using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a shared fetch gets, apart from when. All but <see cref="SendAsync"/> is called under the fetch's lock, and calls nobody.</summary>
internal interface ISharedWork<T>
{
    /// <summary>
    /// So long everybody can go on without what is fetched, from this moment: it is a new token, and the old one is still good. Zero or less if that time
    /// is over, and since when. Null if there is no such time: nobody has an old one, or it was refused.
    /// </summary>
    public TimeSpan? OptionalFor { get; }

    /// <summary>Fetches once. The task does not fail: each failure is a value.</summary>
    /// <param name="stop">Fires when nobody waits for it any more.</param>
    public Task<TryAnswer<T>> SendAsync(CancellationToken stop);

    /// <summary>It has come, and somebody waited for it. From here on, a request that looks finds it.</summary>
    /// <param name="answer">It.</param>
    /// <param name="isUsed">False if the strategy threw when it heard of it. Then nobody uses it.</param>
    /// <param name="whom">Who has asked for this fetch.</param>
    public void Came(T answer, bool isUsed, FetchedFor whom);

    /// <summary>An attempt went out that nobody needed for good, and has brought nothing.</summary>
    public void FailedToRenew();

    /// <summary>
    /// The fetch is over, whatever has come of it and whoever still waited, and the strategy has heard all. Once for each fetch, and after the two
    /// above. It must not fail, and needs no memory: a lack of that can be the reason.
    /// </summary>
    /// <param name="exception">What the strategy threw, or why the fetch failed by itself. Null for every end that the rules foresee.</param>
    /// <param name="whom">Who has asked for this fetch. One that is over can still be telling the strategy while the next one runs.</param>
    public void Over(Exception? exception, FetchedFor whom);
}

/// <summary>Who has asked for a fetch, up to now.</summary>
/// <param name="Background">
/// What the background wanted when it joined, if it has begun this or has found it under way. If it came more than once, the last one. Null if it had no part.
/// </param>
/// <param name="IsNeeded">Somebody else has too, and needed it for good unless there was an old one.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FetchedFor(object? Background, bool IsNeeded);

/// <summary>How a request's part in a fetch ended, and what the fetch has brought.</summary>
/// <param name="End">How it ended.</param>
/// <param name="Answer">What came. Only if the end is an answer.</param>
/// <param name="Tries">How many tries the fetch had made by then.</param>
/// <param name="LastFailure">Why its last failed try had failed. Null if none had.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SharedEnd<T>(MemberEnd End, T? Answer, long Tries, RetryFailure? LastFailure);

/// <summary>Whether a request needs what is fetched.</summary>
internal enum FetchNeed
{
    /// <summary>It has what it needs.</summary>
    None,

    /// <summary>It would like a new one, and can go on with the old one.</summary>
    Optional,

    /// <summary>It is no request of its own. It begins a fetch in time, for those who may need it later, and goes as soon as one of them does.</summary>
    InBackground,

    /// <summary>It cannot go on without it.</summary>
    ForGood,
}

/// <summary>
/// One fetch at a time, for all requests that need it (decision 0093, point 1). <see cref="FetchMembers"/> decides, and this does it: it asks
/// the strategy, waits, fetches, and tells each request how its part ended.
/// </summary>
/// <param name="kind">What it is for.</param>
/// <param name="work">Fetches once, and keeps what comes.</param>
/// <param name="strategy">The program's, or Spruit's own.</param>
/// <param name="hub">What the hub remembers of the service.</param>
/// <param name="clock">The clock.</param>
internal sealed class SharedFetch<T>(
    RequestKind kind,
    ISharedWork<T> work,
    IRetryStrategy strategy,
    StorageMemory hub,
    TimeProvider clock
)
{
    private readonly Lock _gate = new();

    /// <summary>The fetch that can be joined. Null if none is, or the last one is over: then nothing keeps what it has brought.</summary>
    private Running? _running;

    /// <summary>Joins the fetch that is under way, or begins one.</summary>
    /// <param name="need">Whether it still needs it. It is asked under the lock, so that nobody fetches what has come just now.</param>
    /// <param name="left">The time that the request has. It is asked under the lock too. Null for no limit.</param>
    /// <param name="cancellationToken">The program's.</param>
    /// <param name="background">What the background wants, so that the work can tell one from the next. Null means that this is no matter to the work.</param>
    /// <returns>Null if the request goes on with what is there: it needs no fetch, or has too little time for one that it can do without.</returns>
    public async Task<SharedEnd<T>?> JoinAsync(
        Func<FetchNeed> need,
        Func<TimeSpan?> left,
        CancellationToken cancellationToken,
        object? background = null
    )
    {
        Place? place = null;
        Running? running;
        Running? before = null;
        bool begins = false;
        Action<object?>? leave = null;
        try
        {
            lock (_gate)
            {
                running = before = _running;
                // This comes first: if the last fetch is over by the time alone, that can begin a pause.
                running?.Look();
                while (true)
                {
                    FetchNeed now = need();
                    TimeSpan? time = left();
                    // It is looked at once, and not again while the request waits (decision 0107, point 4).
                    if (now is FetchNeed.None || (now is FetchNeed.Optional && time <= RequestSteps.LongestOptionalTry))
                    {
                        place = null;
                        break;
                    }
                    place = new Place(time, now is FetchNeed.InBackground ? background ?? this : null);
                    // What takes it out again is made before it is in. If memory is lacking later, it can still leave.
                    if (running is null)
                    {
                        running = new Running(this, place);
                        leave = running.LeavingOf(place);
                        _running = running;
                        begins = true;
                        break;
                    }
                    leave = running.LeavingOf(place);
                    if (running.TryJoin(place))
                    {
                        break;
                    }
                    // It is over, perhaps only since this moment. That can have begun a pause or brought a token, so the need is looked at again.
                    running = null;
                }
            }
        }
        catch (Exception)
        {
            before?.TellThoseThatWent();
            throw;
        }
        // This request's look can have ended the part of others, also in a fetch that it does not join. So they are told in each case.
        if (running is null || place is null || leave is null)
        {
            before?.TellThoseThatWent();
            return null;
        }
        CancellationTokenRegistration registration = default;
        try
        {
            before?.TellThoseThatWent();
            // If it is cancelled already, this calls back at once, on this thread. And to dispose of it waits for a call that is under way. So neither
            // is done under the lock.
            registration = cancellationToken.UnsafeRegister(leave, state: null);
        }
        catch (Exception exception)
        {
            if (!begins)
            {
                // The fetch must not go on for somebody who is gone.
                leave(null);
                throw;
            }
            // Memory can be lacking. Others can join this fetch already, and nobody would ever begin it.
            running.Abort(exception);
        }
        await using (registration.ConfigureAwait(false))
        {
            if (begins)
            {
                running.Begin();
            }
#pragma warning disable VSTHRD003 // The fetch ends it, and needs no thread of whoever waits.
            SharedEnd<T>? end = await place.Ended.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            if (end is null && place.Failure is { } failure)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
            return end;
        }
    }

    /// <summary>
    /// A request's place in a fetch. All that is needed to tell it is made before it joins, so that Spruit asks for no memory where it is told. That can be
    /// on a timer's thread, where an exception would end the whole program.
    /// </summary>
    private sealed class Place(TimeSpan? left, object? background) : FetchMember(left, background)
    {
        /// <summary>The request goes on elsewhere, and not on the thread that ends its part: that can be one of the program's.</summary>
        private readonly TaskCompletionSource<SharedEnd<T>?> _ended = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

#pragma warning disable VSTHRD003 // No work stands behind this task that could need the caller's thread.
        public Task<SharedEnd<T>?> Ended => _ended.Task;
#pragma warning restore VSTHRD003

        public void Tell(T? answer)
        {
            if (End is { } end)
            {
                _ended.TrySetResult(
                    new SharedEnd<T>(
                        end,
                        end.Reason is RequestEndReason.Answered ? answer : default,
                        Tries,
                        LastFailure
                    )
                );
            }
        }

        /// <summary>Why the fetch has failed. It counts only if there is no end.</summary>
        public Exception? Failure { get; private set; }

        /// <summary>The request throws it itself, on its own thread. To end the task with an exception would need memory.</summary>
        public void Fail(Exception exception)
        {
            Failure = exception;
            _ended.TrySetResult(null);
        }
    }

    /// <summary>One fetch.</summary>
    private sealed class Running
    {
        private readonly SharedFetch<T> _all;
        private readonly long _began;
        private readonly FetchMembers _members;
        private readonly Place _first;

        /// <summary>Looks at what is over by the time alone. It is made once, since a timer needs it.</summary>
        private readonly Action<RequestTime> _settle;

        /// <summary>Everybody could go on without it so far. Once that is no longer so, it stays.</summary>
        private bool _isOptional = true;

        /// <summary>When the pause after a no began. Null if none is under way.</summary>
        private TimeSpan? _pausesFrom;

        /// <summary>Wakes the loop, if it waits. It goes on elsewhere, and not in the callback of a timer or of a cancellation.</summary>
        private TaskCompletionSource? _sleeps;

        /// <summary>
        /// Fires when something is over by the time alone. There is one while the loop waits. At other times the strategy is being called, and nobody
        /// goes before it has returned.
        /// </summary>
#pragma warning disable IDISP006 // It lives for one wait of the loop, which disposes of it.
        private ITimer? _timer;
#pragma warning restore IDISP006

        /// <summary>One try that went out.</summary>
        private sealed class Sent
        {
            /// <summary>What it has brought counts. This is set in the step that decides it, so whoever that wakes finds it.</summary>
            public bool Counts { get; set; }
        }

        /// <summary>The try that is under way. Null if none is.</summary>
        private Sent? _sent;

        /// <summary>The strategy has granted a wait, and has not been told yet what came of it. Only the loop uses this.</summary>
        private bool _owesEnd;

        /// <summary>Why the fetch has failed, if no rule foresees it. From then on, no step does anything.</summary>
        private Exception? _failure;

        /// <summary>What the last try has brought.</summary>
        private T? _answer;
        private bool _hasAnswer;

        /// <summary>The end has been acted on: what came is held, or a pause has begun.</summary>
        private bool _isSettled;

        /// <summary>The work knows that the fetch is over.</summary>
        private bool _isOver;

        /// <summary>The thread of the first request, on which the loop begins.</summary>
        private readonly int _firstThread = Environment.CurrentManagedThreadId;

        /// <summary>That thread is out of the loop. Only that thread writes and reads this.</summary>
        private bool _isFirstThreadFree;

        public Running(SharedFetch<T> all, Place first)
        {
            _all = all;
            _began = all.Clock.GetTimestamp();
            _first = first;
            _members = new FetchMembers(RequestNumbers.Next(), all.Kind, all.Hub, first);
            _settle = _members.Settle;
        }

        private TimeSpan Elapsed => _all.Clock.GetElapsedTime(_began);

        /// <summary>The moment. Only under the lock.</summary>
        private RequestTime Now
        {
            get
            {
                TimeSpan now = Elapsed;
                TimeSpan? optionalFor = _all.Work.OptionalFor;
                _isOptional = _isOptional && optionalFor > TimeSpan.Zero;
                bool isInBackground = _members.IsInBackground;
                // If the timer is late, that moment has passed. What counts is whether the old token was good then.
                if (!isInBackground && _members.CutOffAt is { } cut && !(optionalFor?.Ticks > cut.Ticks - now.Ticks))
                {
                    _members.IsNotCutOff();
                }
                return new RequestTime(now, Left: null, isInBackground || _isOptional);
            }
        }

        /// <summary>Looks at what is over by the time alone. Only under the lock.</summary>
        public void Look() => Do(_settle);

        /// <summary>Lets a request join. Only under the lock.</summary>
        /// <returns>False if this fetch is over. If it has failed only now, in this step, that is thrown: the request was to be in it.</returns>
        public bool TryJoin(Place place)
        {
            if (_failure is not null || _members.IsClosed)
            {
                // It takes nobody any more. If the clock failed in here, that would be no matter of this request's.
                return false;
            }
            bool hasJoined = false;
            Do(now => hasJoined = _members.TryJoin(place, now));
            if (!hasJoined && _failure is { } failure)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
            return hasJoined;
        }

        /// <summary>What to do when the program cancels this request. It is made before, since whoever cancels can be a timer.</summary>
        public Action<object?> LeavingOf(Place place)
        {
            Action<RequestTime> leave = now => _members.Leave(place, isCancelled: true, now);
            return _ => Step(leave);
        }

        /// <summary>Begins, on the thread of the first request. It never fails.</summary>
#pragma warning disable MA0134 // Nothing comes out of it: it catches whatever is thrown in it.
        public void Begin()
        {
            _ = RunAsync();
            _isFirstThreadFree = true;
        }
#pragma warning restore MA0134

        /// <summary>Tells those whose part is over. Never under the lock.</summary>
        public void TellThoseThatWent()
        {
            while (true)
            {
                Place? place;
                Exception? failure;
                bool isKept;
                lock (_all._gate)
                {
                    place = (Place?)_members.TakeGone();
                    failure = _failure;
                    isKept = _isSettled;
                }
                if (place is null)
                {
                    return;
                }
                // An answer that could not be kept is none.
                bool hasFailed = place.End is not { } end || (end.Reason is RequestEndReason.Answered && !isKept);
                if (failure is not null && hasFailed)
                {
                    place.Fail(failure);
                }
                else
                {
                    place.Tell(_answer);
                }
            }
        }

        private void OnTimer() => Step(_settle);

        /// <summary>Does one step under the lock, and tells whoever it has sent away.</summary>
        private void Step(Action<RequestTime> step)
        {
            lock (_all._gate)
            {
                Do(step);
            }
            TellThoseThatWent();
        }

        /// <summary>
        /// Does one step, and all that follows from it at once. If it fails, for want of memory or by a mistake of Spruit's own, the whole fetch has failed:
        /// nobody could say what was done and what was not. That is decided here too, so no thread sees anything in between.
        /// </summary>
        private void Do(Action<RequestTime> step)
        {
            if (_failure is not null)
            {
                return;
            }
            try
            {
                (RequestStep Step, TimeSpan? CutOffAt) before = (_members.Step, _members.CutOffAt);
                step(Now);
                EndWaits();
                Settle();
                if ((_members.Step, _members.CutOffAt) != before)
                {
                    // If a try was not cut off since it is needed by now, the loop waits anew, without that moment.
                    _sleeps?.TrySetResult();
                }
                else
                {
                    _timer?.Change(NextLook(), Timeout.InfiniteTimeSpan);
                }
            }
#pragma warning disable CA1031 // All who wait hear it, and the loop ends.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Fail(exception);
            }
        }

        /// <summary>The fetch has failed for all. Only under the lock.</summary>
        private void Fail(Exception exception)
        {
            if (_failure is null)
            {
                _failure = exception;
                _members.Abort();
                // The work comes first: it needs no memory, and to wake the loop can.
                TellTheWork(exception);
                _sleeps?.TrySetResult();
            }
        }

        /// <summary>A wait that is over by now. The timer can be late, and so can whoever looks.</summary>
        private void EndWaits()
        {
            if (_members.Step is RequestStep.Wait && _members.WaitsUntil <= Elapsed)
            {
                _members.WaitIsOver(Now);
            }
            if (_members.Step is not RequestStep.Pause)
            {
                _pausesFrom = null;
            }
            else if (_pausesFrom is not { } from)
            {
                _pausesFrom = Elapsed;
            }
            else if (Since(from) >= RequestSteps.PauseAfterNo)
            {
                _pausesFrom = null;
                _members.PauseIsOver(Now);
            }
        }

        /// <summary>Acts on the end, once, in the same step in which it is decided.</summary>
        private void Settle()
        {
            SettleWork();
            if (_members.Step is RequestStep.Done)
            {
                TellTheWork(_members.Thrown);
            }
        }

        private FetchedFor Whom => new(_members.Background, !_members.IsInBackground);

        private void TellTheWork(Exception? exception)
        {
            if (!_isOver)
            {
                _isOver = true;
                if (ReferenceEquals(_all._running, this))
                {
                    _all._running = null;
                }
                _all.Work.Over(exception, Whom);
            }
        }

        private void SettleWork()
        {
            if (_isSettled || !_members.IsClosed)
            {
                return;
            }
            if (_members.HasFailedToRenew)
            {
                _isSettled = true;
                _all.Work.FailedToRenew();
            }
            else if (_members.Step is RequestStep.Done && _hasAnswer && _answer is { } answer)
            {
                _all.Work.Came(answer, _members.HasAnswer, Whom);
                _isSettled = true;
            }
        }

        private TimeSpan Since(TimeSpan moment) => TimeSpan.FromTicks(Elapsed.Ticks - moment.Ticks);

        /// <summary>How long it is until something is over by the time alone.</summary>
        private TimeSpan NextLook()
        {
            TimeSpan? next = _members.NextLimit;
            Consider(_members.CutOffAt);
            Consider(_members.Step is RequestStep.Wait ? _members.WaitsUntil : null);
            Consider(_pausesFrom is { } from ? TimeSpan.FromTicks(from.Ticks + RequestSteps.PauseAfterNo.Ticks) : null);
            return next is { } moment
                ? RequestWait.DueIn(TimeSpan.FromTicks(moment.Ticks - Elapsed.Ticks))
                : Timeout.InfiniteTimeSpan;

            void Consider(TimeSpan? moment) => next = moment is null || next < moment ? next : moment;
        }

        private async Task RunAsync()
        {
            try
            {
                await GoThroughAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The top of a task that belongs to nobody. If it failed, whoever waits would wait for ever.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                Abort(exception);
            }
            if (_failure is null)
            {
                return;
            }
            // Whoever failed may not have got as far as to tell them.
            TellThoseThatWent();
            if (IsOnTheFirstThread)
            {
                // Its request has its end by now, and what the strategy still hears is none of its own.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            TellWhatIsOwed();
        }

        /// <summary>One step after the other, until the fetch is over or has failed.</summary>
        private async Task GoThroughAsync()
        {
            while (true)
            {
                // Another thread can end a wait at any moment, so it is looked at once for each round.
                RequestStep step = StepNow();
                switch (step)
                {
                    case RequestStep.Done:
                        return;
                    case RequestStep.Prepare:
                        Step(_members.Ready);
                        break;
                    case RequestStep.Wait or RequestStep.Pause:
                        await SleepAsync(step).ConfigureAwait(false);
                        break;
                    case RequestStep.Send:
                        await SendAsync().ConfigureAwait(false);
                        break;
                    default:
                        if (HoldsUpTheFirst)
                        {
                            // This has to stand here. If a method of its own did it, that could be over at once, and the loop would stay.
                            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                            // The fetch can have failed meanwhile, so the step is looked at again.
                            break;
                        }
                        Ask(step);
                        break;
                }
            }
        }

        /// <summary>What to do. Only under the lock.</summary>
        private RequestStep Current => _failure is null ? _members.Step : RequestStep.Done;

        private RequestStep StepNow()
        {
            lock (_all._gate)
            {
                return Current;
            }
        }

        /// <summary>Calls the strategy, and not under the lock. Until it has returned, nobody else changes the step.</summary>
        private void Ask(RequestStep step)
        {
            TimeSpan? wait = null;
            bool yes = false;
            Exception? thrown = null;
            try
            {
                switch (step)
                {
                    case RequestStep.AskWaitBefore:
                        wait = _all.Strategy.WaitBefore(_members.Context);
                        _owesEnd = wait is not null;
                        break;
                    case RequestStep.AskMaySend:
                        yes = _all.Strategy.MaySend(_members.Context);
                        break;
                    default:
                        _owesEnd = false;
                        _all.Strategy.Ended(_members.Context, _members.Result);
                        break;
                }
            }
#pragma warning disable CA1031 // The program's own code runs here. What it throws ends the requests with that exception (decision 0093, point 21).
            catch (Exception exception)
#pragma warning restore CA1031
            {
                thrown = exception;
            }
            // Not in there: if this fails, it was not the strategy that threw.
            Step(now =>
            {
                if (thrown is not null)
                {
                    _members.Threw(thrown, now);
                }
                else if (step is RequestStep.AskWaitBefore)
                {
                    _members.Granted(wait, now);
                }
                else if (step is RequestStep.AskMaySend)
                {
                    _members.MayGo(yes, now);
                }
                else
                {
                    _members.Told(now);
                }
            });
        }

        /// <summary>
        /// The first request is gone, and its thread is still in here. It must not sit through the next question, which is none of its own. A wait that is
        /// over at once does not take the loop to another thread, so this asks which thread it is.
        /// </summary>
        private bool HoldsUpTheFirst => IsOnTheFirstThread && _first.End is not null;

        private bool IsOnTheFirstThread => Environment.CurrentManagedThreadId == _firstThread && !_isFirstThreadFree;

        /// <summary>Waits until this step is over. Whatever ends it does so under the lock, and wakes this.</summary>
        /// <param name="step">The step.</param>
        /// <param name="work">Ends the wait too. Null for nothing.</param>
        private async Task SleepAsync(RequestStep step, Task? work = null)
        {
            TaskCompletionSource sleeps = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_all._gate)
            {
                if (Current == step)
                {
                    // A wait of no time is over at once, and needs no timer.
                    Do(_settle);
                }
                if (Current == step)
                {
                    _sleeps = sleeps;
#pragma warning disable IDISP003 // The wait before this one has taken its timer away.
                    _timer = _all.Clock.CreateTimer(_ => OnTimer(), null, NextLook(), Timeout.InfiniteTimeSpan);
#pragma warning restore IDISP003
                }
                else
                {
                    sleeps.SetResult();
                }
            }
            TellThoseThatWent();
#pragma warning disable VSTHRD003 // Whoever ends the wait needs no thread of this one.
            await (work is null ? sleeps.Task : Task.WhenAny(work, sleeps.Task)).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            ITimer? timer;
            lock (_all._gate)
            {
                (timer, _timer, _sleeps) = (_timer, null, null);
            }
            timer?.Dispose();
        }

        /// <summary>Fetches once, and gives that up when nobody needs it any more. What comes later is dropped.</summary>
        private async Task SendAsync()
        {
            WorkStop stop = new();
            Sent sent = new();
            lock (_all._gate)
            {
                _sent = sent;
            }
            try
            {
                Task taken = TakeAsync(sent, _all.Work.SendAsync(stop.Token));
                while (!taken.IsCompleted && StepNow() is RequestStep.Send)
                {
                    await SleepAsync(RequestStep.Send, taken).ConfigureAwait(false);
                }
                if (taken.IsCompleted)
                {
                    await taken.ConfigureAwait(false);
                }
            }
            finally
            {
                bool counts;
                lock (_all._gate)
                {
                    counts = sent.Counts;
                    _sent = null;
                }
                if (!counts)
                {
                    stop.Tell();
                }
            }
        }

        /// <summary>
        /// Takes what a try brings, right when it comes and on whatever thread that is. If it only woke the loop, a timer could go before an answer that
        /// was there first.
        /// </summary>
        private async Task TakeAsync(Sent sent, Task<TryAnswer<T>> comes)
        {
#pragma warning disable VSTHRD003 // It was begun just now, for this call.
            TryAnswer<T> answer = await comes.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            TimeSpan cameAt = Elapsed;
            Step(now =>
            {
                // It can come so late that the fetch has given this try up, and the next one is under way.
                if (!ReferenceEquals(_sent, sent))
                {
                    return;
                }
                sent.Counts = _members.TryIsOver(answer.Outcome, cameAt, now);
                if (sent.Counts && answer.Outcome.Failure is null)
                {
                    (_answer, _hasAnswer) = (answer.Answer, true);
                }
            });
        }

        /// <summary>Something has failed outside a step. All that wait hear it.</summary>
        public void Abort(Exception exception)
        {
            lock (_all._gate)
            {
                Fail(exception);
            }
            TellThoseThatWent();
        }

        /// <summary>After a failure: the strategy hears of the end of a wait that it has granted, if it has not heard of it yet.</summary>
        private void TellWhatIsOwed()
        {
            if (!_owesEnd)
            {
                return;
            }
            _owesEnd = false;
            try
            {
                _all.Strategy.Ended(
                    _members.Context,
                    _members.Step is RequestStep.TellEnded ? _members.Result : TryResult.Abandoned
                );
            }
#pragma warning disable CA1031 // The program's own code. The first failure counts (decision 0093, point 21).
            catch (Exception)
#pragma warning restore CA1031
            {
                // All have heard the first one.
            }
        }
    }

    private RequestKind Kind => kind;

    private ISharedWork<T> Work => work;

    private IRetryStrategy Strategy => strategy;

    private StorageMemory Hub => hub;

    private TimeProvider Clock => clock;
}
