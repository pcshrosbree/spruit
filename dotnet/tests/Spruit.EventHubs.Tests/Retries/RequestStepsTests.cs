using System.Runtime.InteropServices;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// What holds for a request in any order of events. The names in brackets are the promises of the model in <c>spec/models/retry.md</c>.
/// </summary>
public sealed class RequestStepsTests
{
    /// <summary>What can happen next, of what fits the step. The numbers choose.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Move(int What, int Outcome, int Tenths);

    /// <summary>A request, the time, and what an observer has seen. It looks at the calls alone and not at the machine's own fields.</summary>
    /// <param name="limit">Null for none.</param>
    /// <param name="neededFrom">Until then, the answer is optional.</param>
    /// <param name="hub">What it remembers.</param>
    private sealed class Walk(TimeSpan? limit, TimeSpan neededFrom, StorageMemory hub)
    {
        private readonly RequestSteps _steps = new(7, RequestKind.ReadFile, hub);
        private TimeSpan _now;
        private RetryContext? _granted;
        private RetryContext _lastQuestion;
        private long _failed;
        private long _sent;
        private bool _mayRetry = true;

        /// <summary>What came of the present wait. Null if nothing went out for it, or no outcome was seen.</summary>
        private TryResult? _outcome;

        /// <summary>There was trouble while the answer was optional.</summary>
        private bool _goesWithout;
        private bool _isStopped;
        private bool _isCancelled;
        private bool _lacksMemory;
        private RequestEnd? _end;

        private RequestTime Time => new(_now, limit - _now, _now < neededFrom);

        public bool IsOver => _steps.Step is RequestStep.Done;

        /// <summary>One event. The time goes on by a part of it that the move chooses.</summary>
        public void Take(Move move)
        {
            _now += TimeSpan.FromMilliseconds(100 * move.Tenths);
            // The limit or a cancellation can come at any moment, also while the strategy is being asked.
            if (Time.IsUp && !_isStopped)
            {
                _isStopped = true;
                _steps.Stop(isCancelled: false, Time);
            }
            if (move.What % 11 == 0 && !_isCancelled)
            {
                _isStopped = _isCancelled = true;
                _steps.Stop(isCancelled: true, Time);
            }
            RequestStep step = _steps.Step;
            switch (step)
            {
                case RequestStep.Prepare when move.What % 7 == 1:
                    _steps.HasNoToken(Time);
                    break;
                case RequestStep.Prepare:
                    _steps.Ready(Time);
                    break;
                case RequestStep.AskWaitBefore:
                    AskWaitBefore(move);
                    break;
                case RequestStep.Wait when move.What % 7 == 1:
                    _steps.HasNoToken(Time);
                    break;
                case RequestStep.Wait:
                    _now += _steps.Wait;
                    _steps.WaitIsOver(Time);
                    break;
                case RequestStep.AskMaySend:
                    AskMaySend(move);
                    break;
                case RequestStep.Send:
                    Send(move);
                    break;
                case RequestStep.TellEnded:
                    TellEnded(move);
                    break;
                case RequestStep.Pause:
                    _now += RequestSteps.PauseAfterNo;
                    _steps.PauseIsOver(Time);
                    break;
                default:
                    break;
            }
            if (IsOver && _end is null)
            {
                _end = _steps.End.ShouldNotBeNull();
                _granted.ShouldBeNull("a request that is over owes no Ended [P2]");
                _end.Value.Tries.ShouldBe(_sent);
                bool isAnswered = _outcome is TryResult.Answered;
                RequestEndReason reason = _end.Value.Reason;
                if (reason is not RequestEndReason.StrategyThrew)
                {
                    (reason is RequestEndReason.Answered).ShouldBe(isAnswered, "nothing else hides an answer [P20]");
                }
                (reason is RequestEndReason.LacksMemory).ShouldBe(_lacksMemory, "nothing hides a lack of memory");
                (reason is RequestEndReason.NotNeeded && !_goesWithout).ShouldBeFalse();
                (reason is RequestEndReason.Refused && _goesWithout).ShouldBeFalse("the old token does");
            }
        }

        private void AskWaitBefore(Move move)
        {
            RetryContext asked = _steps.Context;
            _end.ShouldBeNull("nobody is asked about a request that is over [P5]");
            _granted.ShouldBeNull("the Ended comes before the next question [P3]");
            asked.FailedTries.ShouldBe(_failed, "one more for each failed try [P3]");
            asked.RequestNumber.ShouldBe(7);
            _mayRetry.ShouldBeTrue("that failure allows no other try [P7]");
            _lastQuestion = asked;
            switch (move.What % 5)
            {
                case 0:
                    _goesWithout |= Time.IsOptional;
                    _steps.Granted(null, Time);
                    IsOver.ShouldBeTrue("giving up ends the request at once [P5]");
                    break;
                case 1:
                    _steps.Threw(new InvalidOperationException("WaitBefore"), Time);
                    break;
                default:
                    _granted = asked;
                    _outcome = null;
                    _goesWithout |= Time.IsOptional && move.Outcome > 1;
                    _steps.Granted(TimeSpan.FromMilliseconds(100 * (move.Outcome - 1)), Time);
                    break;
            }
        }

        private void AskMaySend(Move move)
        {
            RetryContext asked = _steps.Context;
            _granted.ShouldNotBeNull("only a granted wait is asked about [P4]");
            asked.FailedTries.ShouldBe(_granted.Value.FailedTries);
            _lastQuestion = asked;
            if (move.What % 5 == 1)
            {
                _steps.Threw(new InvalidOperationException("MaySend"), Time);
                return;
            }
            bool yes = move.What % 5 > 1;
            _goesWithout |= Time.IsOptional && !yes;
            _steps.MayGo(yes, Time);
            if (_steps.Step is RequestStep.Send)
            {
                yes.ShouldBeTrue("no try without a yes [P4]");
                _isStopped.ShouldBeFalse("no try after a stop [P6]");
                _sent++;
            }
        }

        private void Send(Move move)
        {
            if (move.Outcome == 8)
            {
                _lacksMemory = true;
                _mayRetry = false;
                _steps.TryIsOver(new TryOutcome(null, LacksMemory: true), Time);
                return;
            }
            RetryFailure? failure = move.Outcome < 7 ? (RetryFailure)move.Outcome : null;
            _mayRetry = failure switch
            {
                null => false,
                RetryFailure.NoToken => hub.HasHadToken,
                RetryFailure.HostNotFound => hub.HasFoundName,
                _ => true,
            };
            _goesWithout |= Time.IsOptional && failure is not null;
            _steps.TryIsOver(new TryOutcome(failure), Time);
            _outcome = failure is null ? TryResult.Answered : TryResult.Failed;
            _failed += failure is null ? 0 : 1;
        }

        private void TellEnded(Move move)
        {
            _granted.ShouldNotBeNull("one Ended for each granted wait [P2]");
            _steps.Result.ShouldBe(_outcome ?? TryResult.Abandoned, "[P8, P20]");
            _steps.Context.ShouldBe(_lastQuestion, "the same as with the last question [P3]");
            _granted = null;
            if (move.What % 13 == 1)
            {
                _steps.Threw(new InvalidOperationException("Ended"), Time);
            }
            else
            {
                _steps.Told(Time);
            }
            (_isStopped && !IsOver).ShouldBeFalse("nothing begins after a stop [P6]");
            (_goesWithout && !IsOver).ShouldBeFalse("nothing goes on after trouble with an optional answer");
            (_lacksMemory && !IsOver).ShouldBeFalse("nothing goes on without memory");
        }
    }

    private static readonly Gen<Move> s_move = Gen.Select(
        Gen.Int[1, 1000],
        Gen.Int[0, 8],
        Gen.Int[0, 5],
        (what, outcome, tenths) => new Move(what, outcome, tenths)
    );

    [Fact]
    public void Steps_AnyOrderOfEvents_KeepThePromises()
    {
        Gen.Select(s_move.Array[1, 80], Gen.Int[1, 600].Nullable(), Gen.Int[0, 60], Gen.Bool, Gen.Bool)
            .Sample(
                (moves, limit, neededFrom, hadToken, foundName) =>
                {
                    StorageMemory hub = new();
                    if (hadToken)
                    {
                        hub.TokenCame();
                    }
                    if (foundName)
                    {
                        hub.NameWasFound();
                    }
                    Walk walk = new(
                        limit is { } tenths ? TimeSpan.FromMilliseconds(100 * tenths) : null,
                        TimeSpan.FromMilliseconds(100 * neededFrom),
                        hub
                    );
                    foreach (Move move in moves)
                    {
                        walk.Take(move);
                    }
                    // This move cancels. After that, at most the call that is under way, and the one that is owed, are left.
                    for (int left = 3; left > 0; left--)
                    {
                        walk.Take(new Move(22, 1, 0));
                    }
                    walk.IsOver.ShouldBeTrue("a cancellation ends every request [P12]");
                },
                iter: 20_000
            );
    }

    public enum Trouble
    {
        Wait,
        No,
        Failure,
    }

    private static RequestTime OptionalAt(int moment) => At(moment) with { IsOptional = true };

    /// <summary>While the old token is still good, whatever holds the new one up ends its fetch (decision 0107).</summary>
    [Theory]
    [InlineData(Trouble.Wait)]
    [InlineData(Trouble.No)]
    [InlineData(Trouble.Failure)]
    public void Steps_TroubleWithAnOptionalAnswer_EndsTheRequest(Trouble trouble)
    {
        StorageMemory hub = new();
        hub.TokenCame();
        RequestSteps steps = new(1, RequestKind.GetToken, hub);
        steps.Ready(OptionalAt(0));
        steps.Granted(trouble is Trouble.Wait ? Seconds(1) : TimeSpan.Zero, OptionalAt(0));
        if (trouble is not Trouble.Wait)
        {
            steps.WaitIsOver(OptionalAt(0));
            steps.MayGo(trouble is Trouble.Failure, OptionalAt(0));
        }
        if (trouble is Trouble.Failure)
        {
            steps.TryIsOver(new TryOutcome(RetryFailure.NoToken), OptionalAt(0));
        }
        bool isTried = trouble is Trouble.Failure;
        steps.Step.ShouldBe(RequestStep.TellEnded);
        steps.Result.ShouldBe(isTried ? TryResult.Failed : TryResult.Abandoned);

        steps.Told(OptionalAt(1));

        steps.End.ShouldBe(
            new RequestEnd(
                RequestEndReason.NotNeeded,
                TimeSpan.Zero,
                Tries: isTried ? 1 : 0,
                isTried ? RetryFailure.NoToken : null
            )
        );
    }

    /// <summary>The old token has run out during the try. From then on, the request is like any other.</summary>
    [Fact]
    public void TryIsOver_AnswerThatIsNeededByNow_IsTriedForAgain()
    {
        StorageMemory hub = new();
        hub.TokenCame();
        RequestSteps steps = new(1, RequestKind.GetToken, hub);
        steps.Ready(OptionalAt(0));
        steps.Granted(TimeSpan.Zero, OptionalAt(0));
        steps.WaitIsOver(OptionalAt(0));
        steps.MayGo(yes: true, OptionalAt(0));
        steps.TryIsOver(new TryOutcome(RetryFailure.NoToken), At(1));

        ToldAndReady(steps, At(1));

        steps.Step.ShouldBe(RequestStep.AskWaitBefore);
        steps.Context.FailedTries.ShouldBe(1);
    }

    /// <summary>
    /// The strategy allows no try. The old token is still good, and nobody has to hear of a refusal (decision 0107, point 3). It is so too if
    /// the limit has passed during the call, as for any refusal.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Granted_NoTryForAnOptionalAnswer_IsNoRefusal(int moment)
    {
        RequestSteps steps = new(1, RequestKind.GetToken, new StorageMemory());
        steps.Ready(OptionalAt(0));

        steps.Granted(null, OptionalAt(moment));

        steps.End.ShouldBe(new RequestEnd(RequestEndReason.NotNeeded, Seconds(moment), Tries: 0, LastFailure: null));
    }

    /// <summary>The caller goes on without the answer. A lack of memory must not be lost there (decision 0107, point 8).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Threw_InEndedOfAnOptionalAnswer_OnlyALackOfMemoryComesOut(bool isLackOfMemory)
    {
        RequestSteps steps = new(1, RequestKind.GetToken, new StorageMemory());
        steps.Ready(OptionalAt(0));
        steps.Granted(Seconds(1), OptionalAt(0));
#pragma warning disable CA2201, MA0012 // The test takes the place of a program that runs out of memory.
        Exception exception = isLackOfMemory ? new OutOfMemoryException() : new InvalidOperationException("Ended");
#pragma warning restore CA2201, MA0012

        steps.Threw(exception, OptionalAt(0));

        RequestEnd end = steps.End.ShouldNotBeNull();
        (end.Reason, end.Exception).ShouldBe(
            isLackOfMemory ? (RequestEndReason.StrategyThrew, exception) : (RequestEndReason.NotNeeded, null)
        );
    }

    private static Exception Lack(bool isInside = false)
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new();
#pragma warning restore CA2201, MA0012
        return isInside ? new InvalidOperationException("Ended", lack) : lack;
    }

    /// <summary>
    /// Memory was lacking for the try. The strategy hears that nothing came of the wait, and the request ends at once with the lack of memory: whatever `Ended` throws,
    /// and also if the program has cancelled by then (decision 0130, points 13 and 15).
    /// </summary>
    [Theory]
    [InlineData("returns")]
    [InlineData("throws")]
    [InlineData("runs out of memory too")]
    [InlineData("is cancelled")]
    [InlineData("is cancelled at the end")]
    public void TryIsOver_LackOfMemory_IsWhatEndsTheRequest(string ended)
    {
        RequestSteps steps = Sent();

        steps.TryIsOver(new TryOutcome(null, LacksMemory: true), At(1));

        (steps.Step, steps.Result).ShouldBe((RequestStep.TellEnded, TryResult.Abandoned));
        if (ended is "is cancelled")
        {
            steps.Stop(isCancelled: true, At(2));
        }
        if (ended is "throws" or "runs out of memory too")
        {
            steps.Threw(ended is "throws" ? new InvalidOperationException("Ended") : Lack(), At(2));
        }
        else
        {
            steps.Told(At(2));
        }
        if (ended is "is cancelled at the end")
        {
            steps.Stop(isCancelled: true, At(3));
        }
        steps.End.ShouldBe(new RequestEnd(RequestEndReason.LacksMemory, Seconds(1), Tries: 1, LastFailure: null));
    }

    /// <summary>
    /// Something other than the strategy has ended the request. Then `Ended` runs out of memory, and that counts, also if it stands inside another exception. Only what
    /// another call of the strategy had thrown before stays (decision 0130, point 15).
    /// </summary>
    [Theory]
    [InlineData("cancelled", false, true)]
    [InlineData("cancelled", true, true)]
    [InlineData("time is up", false, true)]
    [InlineData("wait too long", false, true)]
    [InlineData("no token", false, true)]
    [InlineData("failed for good", false, true)]
    [InlineData("the strategy threw", false, false)]
    public void Threw_LackOfMemoryInEnded_GoesBeforeAllButAnEarlierException(string first, bool isInside, bool counts)
    {
        InvalidOperationException earlier = new("MaySend");
        RequestSteps steps = first is "failed for good" ? Sent() : Asked();
        if (first is "failed for good")
        {
            // Without the account's name, no other try is allowed.
            steps.TryIsOver(new TryOutcome(RetryFailure.HostNotFound), At(1));
        }
        else
        {
            steps.Granted(first is "wait too long" ? Seconds(100) : Seconds(1), At(0));
        }
        switch (first)
        {
            case "cancelled" or "time is up":
                steps.Stop(first is "cancelled", At(1));
                break;
            case "no token":
                steps.HasNoToken(At(1));
                break;
            case "the strategy threw":
                steps.WaitIsOver(At(1));
                steps.Threw(earlier, At(1));
                break;
            default:
                break;
        }
        steps.Step.ShouldBe(RequestStep.TellEnded);
        steps.Settled.ShouldNotBeNull();
        Exception lack = Lack(isInside);

        steps.Threw(lack, At(2));

        RequestEnd end = steps.End.ShouldNotBeNull();
        (end.Reason, end.Exception).ShouldBe((RequestEndReason.StrategyThrew, counts ? lack : earlier));
    }

    /// <summary>Whatever was to come next, the request is over with that, and carries the exception.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EndsWith_InTheMiddleOrAtTheBeginning_IsTheEnd(bool isAfterWait)
    {
        RequestSteps steps = new(1, RequestKind.ReadFile, new StorageMemory());
        InvalidOperationException exception = new("made up");
        if (isAfterWait)
        {
            steps.Ready(At(0));
            steps.Granted(TimeSpan.Zero, At(0));
        }

        steps.EndsWith(RequestEndReason.StrategyThrew, exception, At(1));

        steps.End.ShouldBe(
            new RequestEnd(RequestEndReason.StrategyThrew, At(1).Elapsed, Tries: 0, LastFailure: null, exception)
        );
    }

    /// <summary>Then the limit has ended the request, and the old token does not help it either.</summary>
    [Fact]
    public void Ready_NoTimeLeft_EndsWithTheLimit()
    {
        RequestSteps steps = new(1, RequestKind.GetToken, new StorageMemory());

        steps.Ready(OptionalAt(100));

        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The try has failed just when the time was up. So it is the limit that ends the request.</summary>
    [Fact]
    public void TryIsOver_OptionalAnswerAndNoTimeLeft_EndsWithTheLimit()
    {
        StorageMemory hub = new();
        hub.TokenCame();
        RequestSteps steps = new(1, RequestKind.GetToken, hub);
        steps.Ready(OptionalAt(0));
        steps.Granted(TimeSpan.Zero, OptionalAt(0));
        steps.WaitIsOver(OptionalAt(0));
        steps.MayGo(yes: true, OptionalAt(0));
        RequestTime last = OptionalAt(1) with { Left = TimeSpan.Zero };
        steps.TryIsOver(new TryOutcome(RetryFailure.NoToken), last);

        steps.Told(last);

        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The limit has passed while the strategy thought about a wait. That goes before the wait that it asks for.</summary>
    [Fact]
    public void Granted_LimitPassedDuringTheCallForAnOptionalAnswer_EndsWithTheLimit()
    {
        RequestSteps steps = new(1, RequestKind.GetToken, new StorageMemory());
        steps.Ready(OptionalAt(0));

        steps.Granted(Seconds(1), OptionalAt(100));

        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Told(OptionalAt(100));
        steps.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, Seconds(100), Tries: 0, LastFailure: null));
    }

    /// <summary>The same for a no.</summary>
    [Fact]
    public void MayGo_LimitPassedDuringTheCallForAnOptionalAnswer_EndsWithTheLimit()
    {
        RequestSteps steps = new(1, RequestKind.GetToken, new StorageMemory());
        steps.Ready(OptionalAt(0));
        steps.Granted(TimeSpan.Zero, OptionalAt(0));
        steps.WaitIsOver(OptionalAt(0));

        steps.MayGo(yes: false, OptionalAt(100));

        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Told(OptionalAt(100));
        steps.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, Seconds(100), Tries: 0, LastFailure: null));
    }

    /// <summary>It is the program that ends the request, and not the trouble.</summary>
    [Fact]
    public void Stop_CancellationAfterTroubleWithAnOptionalAnswer_GoesFirst()
    {
        StorageMemory hub = new();
        hub.TokenCame();
        RequestSteps steps = new(1, RequestKind.GetToken, hub);
        steps.Ready(OptionalAt(0));
        steps.Granted(Seconds(1), OptionalAt(0));
        steps.Stop(isCancelled: true, OptionalAt(0));

        steps.Told(OptionalAt(0));

        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.Cancelled);
    }

    /// <summary>With a limit, a request ends whatever the strategy says [P11]. Here it says no for ever.</summary>
    [Fact]
    public void Steps_AStrategyThatAlwaysSaysNo_EndsWithTheLimit()
    {
        TimeSpan limit = TimeSpan.FromSeconds(1);
        RequestSteps steps = new(1, RequestKind.ReadFile, new StorageMemory());
        TimeSpan now = TimeSpan.Zero;
        RequestTime Time() => new(now, limit - now);
        int asked = 0;
        steps.Ready(Time());
        while (steps.Step is RequestStep.AskWaitBefore)
        {
            asked++;
            steps.Context.FailedTries.ShouldBe(0);
            steps.Granted(TimeSpan.Zero, Time());
            steps.WaitIsOver(Time());
            steps.MayGo(yes: false, Time());
            steps.Result.ShouldBe(TryResult.Abandoned);
            steps.Told(Time());
            steps.Step.ShouldBe(RequestStep.Pause);
            now += RequestSteps.PauseAfterNo;
            steps.PauseIsOver(Time());
            if (steps.Step is RequestStep.Prepare)
            {
                steps.Ready(Time());
            }
        }

        RequestSteps.PauseAfterNo.ShouldBe(TimeSpan.FromMilliseconds(100));
        asked.ShouldBe(10);
        steps.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, limit, Tries: 0, LastFailure: null));
    }

    /// <summary>The program cancels before it has taken the end [P19]. How long the request took does not change.</summary>
    [Theory]
    [InlineData(RequestEndReason.TimeIsUp, true)]
    [InlineData(RequestEndReason.WaitTooLong, true)]
    [InlineData(RequestEndReason.Refused, true)]
    [InlineData(RequestEndReason.GivenUp, true)]
    [InlineData(RequestEndReason.Failed, true)]
    [InlineData(RequestEndReason.NoToken, true)]
    [InlineData(RequestEndReason.NotNeeded, true)]
    [InlineData(RequestEndReason.Answered, false)]
    [InlineData(RequestEndReason.StrategyThrew, false)]
    public void Stop_ACancellationAfterTheEnd_GoesBeforeEveryErrorButTheStrategys(object reason, bool isHidden)
    {
        RequestSteps steps = EndedWith((RequestEndReason)reason);
        RequestEnd before = steps.End.ShouldNotBeNull();
        before.Reason.ShouldBe((RequestEndReason)reason);

        steps.Stop(isCancelled: true, At(50));

        steps.End.ShouldBe(isHidden ? before with { Reason = RequestEndReason.Cancelled } : before);
    }

    private static RequestSteps EndedWith(RequestEndReason reason)
    {
        RequestSteps steps = reason is RequestEndReason.Refused or RequestEndReason.WaitTooLong ? Asked() : Sent();
        switch (reason)
        {
            case RequestEndReason.TimeIsUp:
                steps.Stop(isCancelled: false, At(1));
                break;
            case RequestEndReason.WaitTooLong:
                steps.Granted(Seconds(200), At(1));
                break;
            case RequestEndReason.Refused:
                steps.Granted(null, At(1));
                return steps;
            case RequestEndReason.Failed:
                steps.TryIsOver(new TryOutcome(RetryFailure.NoToken), At(1));
                break;
            case RequestEndReason.NotNeeded:
                steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 503), OptionalAt(1));
                break;
            case RequestEndReason.Answered:
                steps.TryIsOver(s_answer, At(1));
                break;
            case RequestEndReason.StrategyThrew:
                steps.TryIsOver(s_answer, At(1));
                steps.Threw(new InvalidOperationException("Ended"), At(1));
                return steps;
            default:
                steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 503), At(1));
                ToldAndReady(steps, At(1));
                if (reason is RequestEndReason.GivenUp)
                {
                    steps.Granted(null, At(1));
                    return steps;
                }
                steps.Granted(Seconds(1), At(1));
                steps.HasNoToken(At(2));
                break;
        }
        steps.Told(At(1));
        return steps;
    }

    /// <summary>The first cause counts: the limit, or a failure after which there is no other try.</summary>
    [Fact]
    public void Threw_EndedAfterTheRequestHasFailed_KeepsTheFirstCause()
    {
        RequestSteps limit = Sent();
        limit.Stop(isCancelled: false, At(100));
        RequestSteps lastFailure = Sent();
        lastFailure.TryIsOver(new TryOutcome(RetryFailure.NoToken), At(1));

        limit.Threw(new InvalidOperationException("Ended"), At(101));
        lastFailure.Threw(new InvalidOperationException("Ended"), At(101));

        limit.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, Seconds(100), Tries: 1, LastFailure: null));
        lastFailure.End.ShouldBe(new RequestEnd(RequestEndReason.Failed, Seconds(1), Tries: 1, RetryFailure.NoToken));
    }

    /// <summary>The program cancels while it is told of a failure after which there is no other try.</summary>
    [Fact]
    public void Stop_DuringEndedAfterAFailureThatIsNotTriedAgain_IsACancellation()
    {
        RequestSteps steps = Sent();
        steps.TryIsOver(new TryOutcome(RetryFailure.HostNotFound), At(1));
        steps.Stop(isCancelled: true, At(1));

        steps.Told(At(1));

        steps.End.ShouldBe(new RequestEnd(RequestEndReason.Cancelled, Seconds(1), Tries: 1, RetryFailure.HostNotFound));
    }

    private static readonly TryOutcome s_answer = new(Failure: null);

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>The moment so many seconds after the beginning, with a limit of 100.</summary>
    private static RequestTime At(double seconds) => new(Seconds(seconds), Seconds(100 - seconds));

    /// <summary>A request whose strategy is being asked for the first wait.</summary>
    private static RequestSteps Asked()
    {
        RequestSteps steps = new(1, RequestKind.ReadFile, new StorageMemory());
        steps.Ready(At(0));
        steps.Step.ShouldBe(RequestStep.AskWaitBefore);
        return steps;
    }

    /// <summary>A request whose first try is under way.</summary>
    private static RequestSteps Sent()
    {
        RequestSteps steps = Asked();
        steps.Granted(TimeSpan.Zero, At(0));
        steps.WaitIsOver(At(0));
        steps.MayGo(yes: true, At(0));
        steps.Step.ShouldBe(RequestStep.Send);
        return steps;
    }

    /// <summary>The strategy has been told, and room and a token are there again.</summary>
    private static void ToldAndReady(RequestSteps steps, RequestTime now)
    {
        steps.Told(now);
        steps.Step.ShouldBe(RequestStep.Prepare);
        steps.Ready(now);
    }

    /// <summary>A request whose strategy has said no to a first try, and has yet to be told of it.</summary>
    private static RequestSteps Denied()
    {
        RequestSteps steps = Asked();
        steps.Granted(TimeSpan.Zero, At(0));
        steps.WaitIsOver(At(0));
        steps.MayGo(yes: false, At(0));
        steps.Step.ShouldBe(RequestStep.TellEnded);
        return steps;
    }

    /// <summary>A token can run out during a try or a pause. The strategy is not asked before there is a new one (decision 0090, point 5).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HasNoToken_BeforeTheNextQuestion_EndsTheRequest(bool isAfterATry)
    {
        RequestSteps steps = isAfterATry ? Sent() : Denied();
        if (isAfterATry)
        {
            steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 503), At(1));
            steps.Told(At(1));
        }
        else
        {
            steps.Told(At(1));
            steps.PauseIsOver(At(1));
        }
        steps.Step.ShouldBe(RequestStep.Prepare);

        steps.HasNoToken(At(2));

        RequestEnd end = steps.End.ShouldNotBeNull();
        (end.Reason, end.Tries).ShouldBe((RequestEndReason.NoToken, isAfterATry ? 1 : 0));
    }

    /// <summary>There is no pause then, and no new round.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_WhileANoIsTold_EndsTheRequest(bool isCancelled)
    {
        RequestSteps steps = Denied();
        steps.Stop(isCancelled, At(1));

        steps.Told(At(1));

        steps
            .End.ShouldNotBeNull()
            .Reason.ShouldBe(isCancelled ? RequestEndReason.Cancelled : RequestEndReason.TimeIsUp);
    }

    /// <summary>The program cancels and the limit passes during one call of the strategy, in either order.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_ACancellationAndTheLimitDuringOneCall_IsACancellation(bool isLimitFirst)
    {
        RequestSteps waits = Asked();
        RequestSteps maySend = Asked();
        maySend.Granted(TimeSpan.Zero, At(0));
        maySend.WaitIsOver(At(0));
        RequestSteps told = Denied();
        RequestSteps[] all = [waits, maySend, told];
        foreach (RequestSteps steps in all)
        {
            steps.Stop(isCancelled: !isLimitFirst, At(100));
            steps.Stop(isCancelled: isLimitFirst, At(100));
        }

        waits.Granted(TimeSpan.Zero, At(100));
        waits.Told(At(100));
        maySend.MayGo(yes: true, At(100));
        maySend.Told(At(100));
        told.Told(At(100));

        all.ShouldAllBe(steps => steps.End!.Value.Reason == RequestEndReason.Cancelled); // The end is there: Told was the last call.
    }

    /// <summary>The request has failed when the try has, and not when the strategy has been told (decision 0093, point 5).</summary>
    [Fact]
    public void TryIsOver_AFailureWithoutAnyTimeLeft_EndsTheRequestThen()
    {
        RequestSteps steps = Sent();
        steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 503), At(100));
        steps.Result.ShouldBe(TryResult.Failed);

        steps.Told(At(102));

        steps.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, Seconds(100), Tries: 1, RetryFailure.Busy));
    }

    [Fact]
    public void Granted_AWaitThatEndsAtTheLimit_IsTooLong()
    {
        RequestSteps steps = Asked();

        steps.Granted(Seconds(100), At(0));

        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Told(At(0));
        steps.End.ShouldBe(new RequestEnd(RequestEndReason.WaitTooLong, TimeSpan.Zero, Tries: 0, LastFailure: null));
    }

    [Fact]
    public void Granted_AWaitThatEndsJustBeforeTheLimit_IsWaitedFor()
    {
        RequestSteps steps = Asked();

        steps.Granted(Seconds(100) - TimeSpan.FromTicks(1), At(0));

        steps.Step.ShouldBe(RequestStep.Wait);
    }

    [Fact]
    public void Granted_AWaitBelowZero_IsZero()
    {
        RequestSteps steps = Asked();

        steps.Granted(Timeout.InfiniteTimeSpan, At(0));

        steps.Step.ShouldBe(RequestStep.Wait);
        steps.Wait.ShouldBe(TimeSpan.Zero);
    }

    /// <summary>The call cannot be interrupted. What it grants still gets its Ended, and nothing is waited for.</summary>
    [Fact]
    public void Stop_DuringWaitBefore_CountsWhenTheCallReturns()
    {
        RequestSteps steps = Asked();
        steps.Stop(isCancelled: true, At(0));
        steps.Step.ShouldBe(RequestStep.AskWaitBefore);

        steps.Granted(Seconds(10), At(1));

        steps.Step.ShouldBe(RequestStep.TellEnded);
        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Told(At(1));
        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.Cancelled);
    }

    /// <summary>Nobody has told the machine that the time is up. It sees that itself, and the strategy is not asked any more.</summary>
    [Fact]
    public void Ready_WhenTheTimeIsUp_AsksNothing()
    {
        RequestSteps steps = new(1, RequestKind.ReadFile, new StorageMemory());

        steps.Ready(At(100));

        steps.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, Seconds(100), Tries: 0, LastFailure: null));
    }

    /// <summary>The timer came late. The strategy hears of its wait with the values of the question for it.</summary>
    [Fact]
    public void WaitIsOver_WhenTheTimeIsUp_AsksNothing()
    {
        RequestSteps steps = Asked();
        steps.Granted(Seconds(99), At(0));
        RetryContext before = steps.Context;

        steps.WaitIsOver(At(100));

        steps.Step.ShouldBe(RequestStep.TellEnded);
        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Context.ShouldBe(before);
        steps.Told(At(100));
        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>The strategy has given up, and the error says so.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Granted_NothingAfterTheLimitHasPassed_IsARefusal(bool isTold)
    {
        RequestSteps steps = Asked();
        if (isTold)
        {
            steps.Stop(isCancelled: false, At(100));
        }

        steps.Granted(null, At(101));

        steps.End.ShouldBe(new RequestEnd(RequestEndReason.Refused, Seconds(101), Tries: 0, LastFailure: null));
    }

    [Fact]
    public void Stop_TheLimitAfterACancellation_ChangesNothing()
    {
        RequestSteps steps = Asked();
        steps.Stop(isCancelled: true, At(99));
        steps.Stop(isCancelled: false, At(100));

        steps.Granted(null, At(101));

        steps.End.ShouldNotBeNull().Reason.ShouldBe(RequestEndReason.Cancelled);
    }

    /// <summary>
    /// The strategy hears what is left of storage's wait at each question. After a failure that brought neither a wait nor a status,
    /// both are gone.
    /// </summary>
    [Fact]
    public void Context_StoragesWaitAndStatus_AreThoseOfTheLastFailure()
    {
        RequestSteps steps = Sent();
        steps.TryIsOver(new TryOutcome(RetryFailure.Busy, HttpStatus: 503, RequestedWait: Seconds(10)), At(1));
        ToldAndReady(steps, At(1));
        steps.Context.LastFailure.ShouldBe(RetryFailure.Busy);
        steps.Context.HttpStatus.ShouldBe(503);
        steps.Context.RequestedWait.ShouldBe(Seconds(10));
        steps.Context.TimeLeft.ShouldBe(Seconds(99));

        steps.Granted(Seconds(4), At(1));
        steps.WaitIsOver(At(5));
        steps.Context.RequestedWait.ShouldBe(Seconds(6));
        steps.Context.Elapsed.ShouldBe(Seconds(5));

        steps.MayGo(yes: true, At(5));
        steps.TryIsOver(new TryOutcome(RetryFailure.BrokenOff), At(7));
        ToldAndReady(steps, At(7));
        steps.Context.LastFailure.ShouldBe(RetryFailure.BrokenOff);
        steps.Context.FailedTries.ShouldBe(2);
        steps.Context.HttpStatus.ShouldBeNull();
        steps.Context.RequestedWait.ShouldBeNull();
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(3.0)]
    public void Context_StoragesWaitThatHasPassed_IsNone(double wait)
    {
        RequestSteps steps = Sent();
        steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 429, RequestedWait: Seconds(2)), At(1));
        ToldAndReady(steps, At(1));
        steps.Granted(Seconds(wait), At(1));

        steps.WaitIsOver(At(1 + wait));

        steps.Context.RequestedWait.ShouldBeNull();
    }

    [Fact]
    public void Context_TheLongestWaitOfAll_DoesNotOverflow()
    {
        RequestSteps steps = Sent();
        steps.TryIsOver(new TryOutcome(RetryFailure.Busy, 503, RequestedWait: TimeSpan.MaxValue), At(1));

        ToldAndReady(steps, At(1));
        steps.Context.RequestedWait.ShouldBe(TimeSpan.MaxValue);

        steps.Granted(Seconds(1), At(1));
        steps.WaitIsOver(At(2));
        steps.Context.RequestedWait.ShouldBe(TimeSpan.MaxValue - Seconds(1));
    }

    [Fact]
    public void Threw_MaySendAndThenEnded_KeepsTheFirstException()
    {
        InvalidOperationException first = new("MaySend");
        RequestSteps steps = Asked();
        steps.Granted(TimeSpan.Zero, At(0));
        steps.WaitIsOver(At(0));

        steps.Threw(first, At(0));
        steps.Result.ShouldBe(TryResult.Abandoned);
        steps.Threw(new InvalidOperationException("Ended"), At(0));

        RequestEnd end = steps.End.ShouldNotBeNull();
        end.Reason.ShouldBe(RequestEndReason.StrategyThrew);
        end.Exception.ShouldBeSameAs(first);
    }

    /// <summary>Also after an answer or a failure: the read ends with that exception, and nothing is tried again (decision 0090, point 11).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Threw_EndedAlone_EndsTheRequest(bool isAnswered)
    {
        InvalidOperationException only = new("Ended");
        RequestSteps steps = Sent();
        steps.TryIsOver(isAnswered ? s_answer : new TryOutcome(RetryFailure.Busy, 503), At(1));

        steps.Threw(only, At(1));

        steps.End.ShouldNotBeNull().Exception.ShouldBeSameAs(only);
    }
}
