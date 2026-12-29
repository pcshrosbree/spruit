using CsCheck;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>What is decided about a fetch that several requests share, without a clock and without threads.</summary>
public sealed class FetchMembersTests
{
    private static readonly TryOutcome s_answer = new(Failure: null);
    private static readonly TryOutcome s_noToken = new(RetryFailure.NoToken);
    private readonly StorageMemory _hub = new();

    /// <summary>A fetch that has just begun, and its first request. If the hub has had a token before, a failure allows another try.</summary>
    private (FetchMembers Fetch, FetchMember First) Began(double? seconds, bool hasHadToken = true)
    {
        if (hasHadToken)
        {
            _hub.TokenCame();
        }
        FetchMember first = new(seconds is { } time ? Seconds(time) : null);
        return (new FetchMembers(1, RequestKind.GetToken, _hub, first), first);
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private static RequestTime At(double seconds, bool isOptional = false) => new(Seconds(seconds), null, isOptional);

    /// <summary>A request with so many seconds, or without a limit.</summary>
    private static FetchMember Joined(FetchMembers fetch, double? seconds, RequestTime now)
    {
        FetchMember member = new(seconds is { } time ? Seconds(time) : null);
        fetch.TryJoin(member, now).ShouldBeTrue();
        return member;
    }

    private static RequestEndReason? Reason(FetchMember member) => member.End?.Reason;

    /// <summary>The fetch's try is under way since second 0.</summary>
    private static void Send(FetchMembers fetch, bool isOptional = false)
    {
        fetch.Ready(At(0, isOptional));
        fetch.Granted(TimeSpan.Zero, At(0, isOptional));
        fetch.WaitIsOver(At(0, isOptional));
        fetch.MayGo(yes: true, At(0, isOptional));
        fetch.Step.ShouldBe(RequestStep.Send);
    }

    [Fact]
    public void Told_TokenHasCome_AllHearIt()
    {
        (FetchMembers fetch, FetchMember first) = Began(10);
        FetchMember second = Joined(fetch, null, At(0));
        Send(fetch);
        fetch.TryIsOver(s_answer, Seconds(1), At(1)).ShouldBeTrue();
        (Reason(first), Reason(second)).ShouldBe((null, null));

        fetch.Told(At(2));

        first.End.ShouldBe(new MemberEnd(RequestEndReason.Answered, Seconds(2)));
        second.End.ShouldBe(new MemberEnd(RequestEndReason.Answered, Seconds(2)));
        fetch.TakeGone().ShouldBe(first);
        fetch.TakeGone().ShouldBe(second);
        fetch.TakeGone().ShouldBeNull();
    }

    /// <summary>
    /// A timer calls it, and a lack of memory there would end the whole program. The runtime can need some for itself in a single round, on whichever
    /// thread.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TakeGone_SomeHaveGone_NeedsNoMemory(bool hasFailed) =>
        Enumerable
            .Range(0, 20)
            .Min(_ =>
            {
                (FetchMembers fetch, FetchMember first) = Began(10);
                FetchMember second = Joined(fetch, 20, At(0));
                Send(fetch);
                fetch.Settle(At(10));
                if (hasFailed)
                {
                    fetch.Abort();
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                (FetchMember? One, FetchMember? Two, FetchMember? Three) gone = (
                    fetch.TakeGone(),
                    fetch.TakeGone(),
                    fetch.TakeGone()
                );
                long needed = GC.GetAllocatedBytesForCurrentThread() - before;

                gone.ShouldBe((first, hasFailed ? second : null, null));
                return needed;
            })
            .ShouldBe(0);

    /// <summary>The token is not held yet, so whoever comes now would ask for one more.</summary>
    [Fact]
    public void TryJoin_WhileTheStrategyHearsOfTheToken_GetsItToo()
    {
        (FetchMembers fetch, _) = Began(10);
        Send(fetch);
        fetch.TryIsOver(s_answer, Seconds(1), At(1));

        FetchMember late = Joined(fetch, 10, At(1.5));
        fetch.Told(At(2));

        late.End.ShouldBe(new MemberEnd(RequestEndReason.Answered, Seconds(0.5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryJoin_FetchHasFailedAndTheStrategyHasYetToHear_NeedsANewOne(bool isOptional)
    {
        (FetchMembers fetch, FetchMember first) = Began(60, hasHadToken: false); // So there is no other try.
        Send(fetch, isOptional);
        fetch.TryIsOver(s_noToken, Seconds(1), At(1));
        fetch.Step.ShouldBe(RequestStep.TellEnded);

        fetch.TryJoin(new FetchMember(null), At(1)).ShouldBeFalse();

        Reason(first).ShouldBeNull();
        fetch.Told(At(2));
        Reason(first).ShouldBe(RequestEndReason.Failed);
    }

    /// <summary>At the same tick, the fetch was over before this request came.</summary>
    [Fact]
    public void TryJoin_NobodyHadAnyTimeLeft_NeedsANewOne()
    {
        (FetchMembers fetch, FetchMember first) = Began(10);
        Send(fetch);

        fetch.TryJoin(new FetchMember(Seconds(60)), At(10)).ShouldBeFalse();

        first.End.ShouldBe(new MemberEnd(RequestEndReason.TimeIsUp, Seconds(10)));
        fetch.Result.ShouldBe(TryResult.Abandoned);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(3.001, false)]
    public void TryJoin_DuringAWait_IsComparedWithTheRestOfIt(double seconds, bool isTooLong)
    {
        (FetchMembers fetch, FetchMember first) = Began(60);
        fetch.Ready(At(0));
        fetch.Granted(Seconds(20), At(0));

        FetchMember late = Joined(fetch, seconds, At(17));

        late.End.ShouldBe(isTooLong ? new MemberEnd(RequestEndReason.WaitTooLong, TimeSpan.Zero) : null);
        Reason(first).ShouldBeNull();
    }

    /// <summary>The timer is late. Nothing is left of the wait, so it fits whoever has any time.</summary>
    [Fact]
    public void TryJoin_WaitIsOverAndNobodyHasSeenIt_Joins()
    {
        (FetchMembers fetch, _) = Began(60);
        fetch.Ready(At(0));
        fetch.Granted(Seconds(20), At(0));

        Reason(Joined(fetch, 0.001, At(21))).ShouldBeNull();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(11)] // It has as much left as the wait is long.
    public void Granted_TooLongForOne_EndsOnlyThatOne(double seconds)
    {
        (FetchMembers fetch, FetchMember little) = Began(seconds);
        FetchMember much = Joined(fetch, 60, At(0));
        fetch.Ready(At(0));
        fetch.Context.TimeLeft.ShouldBe(Seconds(60));

        fetch.Granted(Seconds(10), At(1));

        little.End.ShouldBe(new MemberEnd(RequestEndReason.WaitTooLong, Seconds(1)));
        Reason(much).ShouldBeNull();
        (fetch.Step, fetch.WaitsUntil).ShouldBe((RequestStep.Wait, Seconds(11)));
    }

    /// <summary>The end of such a wait is beyond all times, and nothing overflows. It is too long for whoever has a limit, and for nobody else.</summary>
    [Fact]
    public void Granted_AWaitWithoutAnEnd_FitsOnlyWhoeverHasNoLimit()
    {
        (FetchMembers fetch, FetchMember limited) = Began(60);
        FetchMember unlimited = new(left: null);
        fetch.TryJoin(unlimited, At(0)).ShouldBeTrue();
        fetch.Ready(At(0));

        fetch.Granted(TimeSpan.MaxValue, At(1));

        (Reason(limited), Reason(unlimited)).ShouldBe((RequestEndReason.WaitTooLong, null));
        (fetch.Step, fetch.WaitsUntil).ShouldBe((RequestStep.Wait, TimeSpan.MaxValue));
        fetch.TryJoin(new FetchMember(left: null), At(2)).ShouldBeTrue();
    }

    /// <summary>What it hears is that its limit is over, and not that a wait would have been too long.</summary>
    [Fact]
    public void Granted_AWaitAfterALimit_IsTheEndOfTheLimit()
    {
        (FetchMembers fetch, FetchMember late) = Began(5);
        FetchMember other = Joined(fetch, 60, At(0));
        fetch.Ready(At(0));

        fetch.Granted(Seconds(10), At(6));

        (Reason(late), Reason(other)).ShouldBe((RequestEndReason.TimeIsUp, null));
    }

    /// <summary>It is no member for the question that is under way.</summary>
    [Fact]
    public void TryJoin_WithoutAnyTime_IsOverAtOnce()
    {
        (FetchMembers fetch, _) = Began(60);
        fetch.Ready(At(0));

        FetchMember late = Joined(fetch, 0, At(1));

        late.End.ShouldBe(new MemberEnd(RequestEndReason.TimeIsUp, TimeSpan.Zero));
    }

    /// <summary>Whether there is time for a renewal is looked at once, before a request joins (decision 0107, point 4).</summary>
    [Fact]
    public void Ready_ThirtySecondsAreLeftByThen_AsksAllTheSame()
    {
        (FetchMembers fetch, _) = Began(30.5);

        fetch.Ready(At(1, isOptional: true));

        fetch.Step.ShouldBe(RequestStep.AskWaitBefore);
    }

    /// <summary>A request that comes at that moment does not keep it alive.</summary>
    [Fact]
    public void Granted_TooLongForAll_ClosesTheFetch()
    {
        (FetchMembers fetch, FetchMember first) = Began(5);
        FetchMember second = Joined(fetch, 8, At(0));
        fetch.Ready(At(0));

        fetch.Granted(Seconds(10), At(0));

        fetch.TryJoin(new FetchMember(Seconds(60)), At(0)).ShouldBeFalse();
        fetch.Result.ShouldBe(TryResult.Abandoned);
        fetch.Told(At(0));
        (Reason(first), Reason(second)).ShouldBe((RequestEndReason.WaitTooLong, RequestEndReason.WaitTooLong));
    }

    /// <summary>All of them go on with the old token, also the one for whom the wait would have been too long.</summary>
    [Fact]
    public void Granted_AWaitWhileTheOldTokenIsGood_IsTooLongForNobody()
    {
        (FetchMembers fetch, FetchMember little) = Began(40);
        FetchMember much = Joined(fetch, 240, At(0, isOptional: true));
        fetch.Ready(At(0, isOptional: true));

        fetch.Granted(Seconds(60), At(0, isOptional: true));
        fetch.Told(At(0, isOptional: true));

        (Reason(little), Reason(much)).ShouldBe((RequestEndReason.NotNeeded, RequestEndReason.NotNeeded));
        fetch.HasFailedToRenew.ShouldBeFalse();
    }

    /// <summary>The strategy was told of one minute. A wait that fits only the newcomer goes on for it alone.</summary>
    [Fact]
    public void Granted_OneWithMoreTimeCameMeanwhile_WaitsForIt()
    {
        (FetchMembers fetch, FetchMember first) = Began(60);
        fetch.Ready(At(0));
        FetchMember late = Joined(fetch, 200, At(1));

        fetch.Granted(Seconds(90), At(2));

        (Reason(first), Reason(late)).ShouldBe((RequestEndReason.WaitTooLong, null));
        fetch.Step.ShouldBe(RequestStep.Wait);
    }

    /// <summary>The limit ends during the call. It makes no difference whether a timer has said so before the call returns.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Granted_RefusedAfterALimit_IsARefusal(bool isTimerOnTime)
    {
        (FetchMembers fetch, FetchMember member) = Began(5);
        fetch.Ready(At(0));
        if (isTimerOnTime)
        {
            fetch.Leave(member, isCancelled: false, At(5));
            Reason(member).ShouldBeNull();
        }

        fetch.Granted(null, At(6));

        Reason(member).ShouldBe(RequestEndReason.Refused);
    }

    [Fact]
    public void Granted_RefusedAfterACancellation_IsACancellationForThatOneAlone()
    {
        (FetchMembers fetch, FetchMember cancelled) = Began(60);
        FetchMember other = Joined(fetch, 60, At(0));
        fetch.Ready(At(0));
        fetch.Leave(cancelled, isCancelled: true, At(1));

        fetch.Granted(null, At(2));

        (Reason(cancelled), Reason(other)).ShouldBe((RequestEndReason.Cancelled, RequestEndReason.Refused));
    }

    /// <summary>All hear the same exception, also those whose limit ended or who were cancelled during the call (decision 0104, point 2).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Threw_AfterALimitAndACancellation_GoesToAll(bool isFirstQuestion)
    {
        (FetchMembers fetch, FetchMember late) = Began(5);
        FetchMember cancelled = Joined(fetch, 60, At(0));
        fetch.Ready(At(0));
        if (!isFirstQuestion)
        {
            fetch.Granted(TimeSpan.Zero, At(0));
            fetch.WaitIsOver(At(0));
        }
        fetch.Leave(cancelled, isCancelled: true, At(1));
        InvalidOperationException failure = new("made up");

        fetch.Threw(failure, At(6));
        if (!isFirstQuestion)
        {
            fetch.Told(At(6));
        }

        foreach (FetchMember member in new[] { late, cancelled })
        {
            member.End.ShouldBe(new MemberEnd(RequestEndReason.StrategyThrew, Seconds(6), failure));
        }
    }

    /// <summary>Its limit was over before the question. So the exception is none of its business.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Threw_LimitWasOverBeforeTheQuestion_IsNotHeard(bool isFirstQuestion)
    {
        (FetchMembers fetch, FetchMember late) = Began(5);
        FetchMember other = Joined(fetch, 60, At(0));

        fetch.Ready(At(isFirstQuestion ? 5 : 0));
        if (!isFirstQuestion)
        {
            fetch.Granted(TimeSpan.FromSeconds(1), At(0));
            fetch.WaitIsOver(At(5)); // Its timer is late.
        }
        fetch.Threw(new InvalidOperationException("made up"), At(6));
        if (!isFirstQuestion)
        {
            fetch.Told(At(6));
        }

        (Reason(late), Reason(other)).ShouldBe((RequestEndReason.TimeIsUp, RequestEndReason.StrategyThrew));
    }

    /// <summary>The same for what <c>Ended</c> throws after a failure that allows another try.</summary>
    [Fact]
    public void TryIsOver_FailedAfterALimit_ThatOneGoesBeforeTheStrategyHears()
    {
        (FetchMembers fetch, FetchMember late) = Began(5);
        FetchMember other = Joined(fetch, 60, At(0));
        Send(fetch);

        fetch.TryIsOver(s_noToken, Seconds(5), At(5));

        (Reason(late), Reason(other)).ShouldBe((RequestEndReason.TimeIsUp, null));
    }

    /// <summary>A cancellation goes before the end of the limit, in either order.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void Leave_CancelledAndOutOfTimeDuringACall_IsACancellation(double seconds)
    {
        (FetchMembers fetch, FetchMember member) = Began(5);
        fetch.Ready(At(0));
        fetch.Settle(At(seconds));
        fetch.Leave(member, isCancelled: true, At(seconds));

        fetch.Granted(TimeSpan.Zero, At(8));
        fetch.Told(At(8));

        Reason(member).ShouldBe(RequestEndReason.Cancelled);
    }

    [Fact]
    public void MayGo_YesButNobodyIsLeft_SendsNothing()
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        fetch.Ready(At(0));
        fetch.Granted(TimeSpan.Zero, At(0));
        fetch.WaitIsOver(At(0));
        fetch.Leave(member, isCancelled: true, At(1));

        fetch.MayGo(yes: true, At(2));

        (fetch.Step, fetch.Result).ShouldBe((RequestStep.TellEnded, TryResult.Abandoned));
        fetch.Told(At(2));
        (Reason(member), member.Tries).ShouldBe((RequestEndReason.Cancelled, 0));
    }

    /// <summary>Its limit ends while the strategy is called, and it goes as soon as the call has returned. The others go on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Leave_LimitEndsDuringACall_GoesWhenThatReturns(bool isEnded)
    {
        (FetchMembers fetch, FetchMember late) = Began(5);
        FetchMember other = Joined(fetch, 60, At(0));
        if (isEnded)
        {
            Send(fetch);
            fetch.TryIsOver(s_noToken, Seconds(1), At(1));
            fetch.Told(At(6));
        }
        else
        {
            fetch.Ready(At(0));
            fetch.Granted(TimeSpan.Zero, At(0));
            fetch.WaitIsOver(At(0));
            fetch.MayGo(yes: true, At(6));
        }

        (Reason(late), Reason(other)).ShouldBe((RequestEndReason.TimeIsUp, null));
    }

    /// <summary>The next question tells what the others have.</summary>
    [Theory]
    [InlineData(200.0)]
    [InlineData(null)]
    public void WaitIsOver_TheOneWithTheMostTimeHasLeft_TellsTheNextLongest(double? seconds)
    {
        (FetchMembers fetch, _) = Began(60);
        FetchMember most = Joined(fetch, seconds, At(0));
        fetch.Ready(At(0));
        fetch.Context.TimeLeft.ShouldBe(seconds is { } all ? Seconds(all) : null);
        fetch.Granted(Seconds(10), At(0));
        fetch.Leave(most, isCancelled: true, At(1));
        Reason(most).ShouldBe(RequestEndReason.Cancelled);

        fetch.WaitIsOver(At(10));

        (fetch.Step, fetch.Context.TimeLeft).ShouldBe((RequestStep.AskMaySend, Seconds(50)));
    }

    /// <summary>Nobody waits for the token any more, so it is not held, begins no pause and is no first one.</summary>
    [Fact]
    public void Leave_TheLastOneDuringATry_ClosesTheFetch()
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        Send(fetch, isOptional: true);

        fetch.Leave(member, isCancelled: true, At(1, isOptional: true));

        Reason(member).ShouldBe(RequestEndReason.Cancelled);
        fetch.TryIsOver(s_answer, Seconds(2), At(2, isOptional: true)).ShouldBeFalse();
        (fetch.IsClosed, fetch.HasFailedToRenew, fetch.Result).ShouldBe((true, false, TryResult.Abandoned));
    }

    /// <summary>It came before anybody has acted on the end of the limit (decision 0093, point 8).</summary>
    [Fact]
    public void TryIsOver_TokenAndLimitTogether_IsTheToken()
    {
        (FetchMembers fetch, FetchMember member) = Began(5);
        Send(fetch);

        fetch.TryIsOver(s_answer, Seconds(5), At(6)).ShouldBeTrue();
        fetch.Told(At(6));

        Reason(member).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>All go while the strategy hears of the token. They had taken it.</summary>
    [Fact]
    public void Leave_AllWhileTheStrategyHearsOfTheToken_TheTokenCounts()
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        Send(fetch);
        fetch.TryIsOver(s_answer, Seconds(1), At(1));
        fetch.Leave(member, isCancelled: true, At(1));

        fetch.Told(At(2));

        Reason(member).ShouldBe(RequestEndReason.Answered);
    }

    /// <summary>No further try begins for somebody who is gone.</summary>
    [Fact]
    public void Leave_AllWhileTheStrategyHearsOfAFailure_EndsTheFetch()
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        Send(fetch);
        fetch.TryIsOver(s_noToken, Seconds(1), At(1));
        fetch.Leave(member, isCancelled: true, At(1));

        fetch.Told(At(2));

        (fetch.Step, Reason(member)).ShouldBe((RequestStep.Done, RequestEndReason.Cancelled));
    }

    /// <summary>One comes while the strategy hears of a failure, and the first one goes at the same time.</summary>
    [Fact]
    public void Told_OneCameAndTheFirstOneLeft_GoesOnForTheNewOne()
    {
        (FetchMembers fetch, FetchMember first) = Began(60);
        Send(fetch);
        fetch.TryIsOver(s_noToken, Seconds(1), At(1));
        FetchMember late = Joined(fetch, 100, At(1));
        fetch.Leave(first, isCancelled: true, At(1));

        fetch.Told(At(2));
        fetch.Ready(At(2));

        (Reason(first), Reason(late)).ShouldBe((RequestEndReason.Cancelled, null));
        fetch.Context.TimeLeft.ShouldBe(Seconds(99));
        fetch.Context.FailedTries.ShouldBe(1);
    }

    [Theory]
    [InlineData(29.9, false)]
    [InlineData(30, true)]
    public void Settle_ARenewalAfterThirtySeconds_IsCutOff(double seconds, bool isCutOff)
    {
        (FetchMembers fetch, FetchMember member) = Began(240);
        Send(fetch, isOptional: true);
        fetch.CutOffAt.ShouldBe(Seconds(30));

        fetch.Settle(At(seconds, isOptional: true));

        (fetch.IsClosed, fetch.HasFailedToRenew).ShouldBe((isCutOff, isCutOff));
        if (isCutOff)
        {
            fetch.Result.ShouldBe(TryResult.Failed);
            fetch.Told(At(seconds, isOptional: true));
            Reason(member).ShouldBe(RequestEndReason.NotNeeded);
        }
    }

    /// <summary>
    /// The attempt is over at 30 seconds and the only request at 31, and somebody looks at 32. The request ends by its limit. The attempt had failed
    /// before, so the pause follows all the same.
    /// </summary>
    [Theory]
    [InlineData(31, true)]
    [InlineData(30, false)]
    public void Settle_CutOffAndLimitAreBothOver_WhatWasFirstDecidesOnThePause(double limit, bool hasFailed)
    {
        (FetchMembers fetch, FetchMember member) = Began(limit);
        Send(fetch, isOptional: true);

        fetch.Settle(At(32, isOptional: true));

        (fetch.Result, fetch.HasFailedToRenew).ShouldBe(
            (hasFailed ? TryResult.Failed : TryResult.Abandoned, hasFailed)
        );
        fetch.Told(At(32, isOptional: true));
        Reason(member).ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>
    /// The only request is cancelled when the thirty seconds are over, and nobody has acted on their end yet. So the try was given up, and no pause begins.
    /// If somebody else waits, the attempt has failed for that one.
    /// </summary>
    [Theory]
    [InlineData(30, false)]
    [InlineData(45, false)]
    [InlineData(30, true)]
    [InlineData(45, true)]
    public void Leave_CancelledAfterTheThirtySeconds_CountsIfNobodyElseWaits(double seconds, bool isAnotherThere)
    {
        (FetchMembers fetch, FetchMember member) = Began(240);
        FetchMember? other = isAnotherThere ? Joined(fetch, 240, At(0)) : null;
        Send(fetch, isOptional: true);

        fetch.Leave(member, isCancelled: true, At(seconds, isOptional: true));

        (fetch.Result, fetch.HasFailedToRenew).ShouldBe(
            (isAnotherThere ? TryResult.Failed : TryResult.Abandoned, isAnotherThere)
        );
        if (other is not null)
        {
            // It does not wait until the strategy has heard, since somebody else does.
            Reason(member).ShouldBe(RequestEndReason.Cancelled);
        }
        fetch.Told(At(seconds, isOptional: true));
        Reason(member).ShouldBe(RequestEndReason.Cancelled);
        if (other is not null)
        {
            Reason(other).ShouldBe(RequestEndReason.NotNeeded);
        }
    }

    /// <summary>The credential gives none, just when the only request's time is over. The request ends by its limit, and the pause follows all the same.</summary>
    [Fact]
    public void TryIsOver_AttemptFailsAsTheLimitEnds_HasFailedToRenew()
    {
        (FetchMembers fetch, FetchMember member) = Began(20);
        Send(fetch, isOptional: true);

        fetch.TryIsOver(s_noToken, Seconds(20), At(20, isOptional: true)).ShouldBeTrue();

        (fetch.Result, fetch.HasFailedToRenew).ShouldBe((TryResult.Failed, true));
        fetch.Told(At(20, isOptional: true));
        Reason(member).ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>
    /// The attempt was cut off, and the old token has run out since. So another try follows, for the one that has time left. The other one goes before
    /// the strategy hears of the first try, and nothing that the strategy throws then is its own.
    /// </summary>
    [Fact]
    public void Settle_CutOffAndOneLimitAreOver_ThatOneGoesBeforeTheStrategyHears()
    {
        (FetchMembers fetch, FetchMember late) = Began(31);
        FetchMember other = Joined(fetch, 90, At(0));
        Send(fetch, isOptional: true);

        fetch.Settle(At(32, isOptional: false));

        (Reason(late), Reason(other), fetch.Step).ShouldBe((RequestEndReason.TimeIsUp, null, RequestStep.TellEnded));
        fetch.HasFailedToRenew.ShouldBeFalse();
        fetch.Threw(new InvalidOperationException("made up"), At(32));
        Reason(other).ShouldBe(RequestEndReason.StrategyThrew);
    }

    /// <summary>The old token was refused or has run out, and nobody has acted on the thirty seconds before. So the attempt goes on.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Settle_TheTokenIsNeededByThen_GoesOn(bool isSeenBefore)
    {
        (FetchMembers fetch, FetchMember member) = Began(240);
        Send(fetch, isOptional: true);

        fetch.IsNotCutOff();
        if (isSeenBefore)
        {
            fetch.Settle(At(32, isOptional: false));
        }
        fetch.TryIsOver(s_answer, Seconds(40), At(40)).ShouldBeTrue();
        fetch.Told(At(40));

        Reason(member).ShouldBe(RequestEndReason.Answered);
    }

    [Fact]
    public void MayGo_TheTokenIsNeeded_HasNoCutOff()
    {
        (FetchMembers fetch, _) = Began(240);

        Send(fetch);

        fetch.CutOffAt.ShouldBeNull();
    }

    /// <summary>The strategy has taken longer than one of them has, and grants a wait that is too long for the other. Each hears its own reason.</summary>
    [Fact]
    public void Granted_OneIsLateAndTheWaitIsTooLongForTheOther_EachHasItsOwnEnd()
    {
        (FetchMembers fetch, FetchMember late) = Began(10);
        FetchMember other = new(Seconds(60));
        fetch.TryJoin(other, At(0)).ShouldBeTrue();
        fetch.Ready(At(0));

        fetch.Granted(Seconds(100), At(20));
        fetch.Told(At(20));

        (Reason(late), Reason(other)).ShouldBe((RequestEndReason.TimeIsUp, RequestEndReason.WaitTooLong));
    }

    /// <summary>The timer is late. The time at which the token came counts.</summary>
    [Theory]
    [InlineData(30, true)]
    [InlineData(30.001, false)]
    public void TryIsOver_ARenewalSeenLate_CountsIfItCameInTime(double cameAt, bool counts)
    {
        (FetchMembers fetch, FetchMember member) = Began(240);
        Send(fetch, isOptional: true);

        fetch.TryIsOver(s_answer, Seconds(cameAt), At(35, isOptional: true)).ShouldBe(counts);
        fetch.Told(At(35, isOptional: true));

        Reason(member).ShouldBe(counts ? RequestEndReason.Answered : RequestEndReason.NotNeeded);
        fetch.HasFailedToRenew.ShouldBe(!counts);
    }

    /// <summary>What <c>Ended</c> throws counts unless something else had ended the fetch (decision 0104, points 3 to 5).</summary>
    [Theory]
    [InlineData("answer", nameof(RequestEndReason.StrategyThrew))]
    [InlineData("failure", nameof(RequestEndReason.StrategyThrew))]
    [InlineData("no", nameof(RequestEndReason.StrategyThrew))]
    [InlineData("too long", nameof(RequestEndReason.WaitTooLong))]
    public void Threw_FromEnded_CountsIfNothingWasSettled(string before, string reason)
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        if (before is "answer" or "failure")
        {
            Send(fetch);
            fetch.TryIsOver(before is "answer" ? s_answer : s_noToken, Seconds(1), At(1));
        }
        else
        {
            fetch.Ready(At(0));
            fetch.Granted(before is "no" ? TimeSpan.Zero : Seconds(60), At(0));
            fetch.WaitIsOver(At(0));
            if (before is "no")
            {
                fetch.MayGo(yes: false, At(0));
            }
        }
        fetch.Step.ShouldBe(RequestStep.TellEnded);

        fetch.Threw(new InvalidOperationException("made up"), At(1));

        Reason(member).ToString().ShouldBe(reason);
    }

    /// <summary>The old token stays in use. Only a lack of memory goes before that (decision 0107, point 8).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Threw_FromEndedAfterAFailedRenewal_IsHiddenUnlessMemoryIsLacking(bool lacksMemory)
    {
        (FetchMembers fetch, FetchMember member) = Began(60);
        Send(fetch, isOptional: true);
        fetch.TryIsOver(s_noToken, Seconds(1), At(1, isOptional: true));

#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        Exception failure = lacksMemory ? new OutOfMemoryException() : new InvalidOperationException("made up");
#pragma warning restore CA2201, MA0012
        fetch.Threw(failure, At(1, isOptional: true));

        Reason(member).ShouldBe(lacksMemory ? RequestEndReason.StrategyThrew : RequestEndReason.NotNeeded);
        fetch.HasFailedToRenew.ShouldBeTrue();
    }

    /// <summary>
    /// No token has come, and no other try is allowed. `Ended` runs out of memory then. All who still wait hear that, also one that is cancelled while the strategy
    /// runs. One that had gone before keeps its own end (decision 0132, point 1).
    /// </summary>
    [Fact]
    public void Threw_LackOfMemoryInEnded_ReachesAllWhoStillWait()
    {
        (FetchMembers fetch, FetchMember gone) = Began(60);
        FetchMember marked = Joined(fetch, 60, At(0));
        FetchMember waits = Joined(fetch, 60, At(0));
        Send(fetch);
        fetch.Leave(gone, isCancelled: true, At(1));
        fetch.TryIsOver(s_noToken, Seconds(2), At(2));
        fetch.Step.ShouldBe(RequestStep.TellEnded);
        fetch.Leave(marked, isCancelled: true, At(3));

#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        InvalidOperationException lack = new("Ended", new OutOfMemoryException());
#pragma warning restore CA2201, MA0012
        fetch.Threw(lack, At(4));

        Reason(gone).ShouldBe(RequestEndReason.Cancelled);
        (Reason(marked), Reason(waits)).ShouldBe((RequestEndReason.StrategyThrew, RequestEndReason.StrategyThrew));
        (marked.End?.Exception, waits.End?.Exception).ShouldBe((lack, lack));
    }

    /// <summary>The background has begun it, and somebody needs it now: the background goes in that step, and its thirty seconds with it.</summary>
    [Fact]
    public void TryJoin_BegunInBackground_EndsTheBackgroundAndTheCutOff()
    {
        FetchMember background = new(null, background: new object());
        FetchMembers fetch = new(1, RequestKind.GetToken, _hub, background);
        Send(fetch, isOptional: true);
        (fetch.IsInBackground, fetch.CutOffAt).ShouldBe((true, Seconds(30)));

        FetchMember member = Joined(fetch, 60, At(10, isOptional: true));

        (fetch.IsInBackground, fetch.CutOffAt, Reason(background), Reason(member)).ShouldBe(
            (false, null, RequestEndReason.NotNeeded, null)
        );
        fetch.TakeGone().ShouldBe(background);
        fetch.Leave(member, isCancelled: true, At(20));
        fetch.Result.ShouldBe(TryResult.Abandoned);
    }

    /// <summary>A request without any time does not need it, so the background stays.</summary>
    [Fact]
    public void TryJoin_WithoutAnyTime_LeavesTheBackground()
    {
        FetchMember background = new(null, background: new object());
        FetchMembers fetch = new(1, RequestKind.GetToken, _hub, background);
        Send(fetch, isOptional: true);

        Joined(fetch, 0, At(10, isOptional: true)).End.ShouldNotBeNull();

        (fetch.IsInBackground, fetch.CutOffAt, Reason(background)).ShouldBe((true, Seconds(30), null));
    }

    /// <summary>Others need it for good already. The background would only keep it alive after them.</summary>
    [Fact]
    public void TryJoin_InBackgroundOfANeededOne_GoesAtOnce()
    {
        (FetchMembers fetch, FetchMember first) = Began(60);
        Send(fetch);
        FetchMember background = new(null, background: new object());
        fetch.Background.ShouldBeNull();

        fetch.TryJoin(background, At(1)).ShouldBeTrue();

        (Reason(background), Reason(first), fetch.IsInBackground).ShouldBe((RequestEndReason.NotNeeded, null, false));
        // What comes of the fetch is the background's too. If that were forgotten, a renewal would never hear that it is over, and none would follow.
        fetch.Background.ShouldBe(background.Background);
    }

    /// <summary>The background comes twice, for one renewal and then for the next. The fetch is said to be over for the last one, or that would never hear it.</summary>
    [Fact]
    public void TryJoin_InBackgroundOnceMore_NamesTheLastOne()
    {
        (FetchMembers fetch, _) = Began(60);
        Send(fetch);
        FetchMember one = new(null, background: new object());
        FetchMember next = new(null, background: new object());

        fetch.TryJoin(one, At(1)).ShouldBeTrue();
        fetch.TryJoin(next, At(2)).ShouldBeTrue();

        fetch.Background.ShouldBeSameAs(next.Background);
        fetch.Background.ShouldNotBeSameAs(one.Background);
    }

    /// <summary>While the strategy is asked, nobody goes. But the background's time without a limit is no longer told, once somebody has joined.</summary>
    [Fact]
    public void TryJoin_BackgroundDuringACall_GoesAfterIt()
    {
        FetchMember background = new(null, background: new object());
        FetchMembers fetch = new(1, RequestKind.GetToken, _hub, background);
        fetch.Ready(At(0, isOptional: true));
        fetch.Context.TimeLeft.ShouldBeNull();

        Joined(fetch, 60, At(1, isOptional: true));
        Reason(background).ShouldBeNull();
        fetch.Granted(TimeSpan.Zero, At(2));
        fetch.WaitIsOver(At(2));

        (Reason(background), fetch.Context.TimeLeft).ShouldBe((RequestEndReason.NotNeeded, Seconds(59)));
    }

    /// <summary>One thing that happens: what, for whom, how much later than the last, and with how much time.</summary>
    private readonly record struct Happening(
        int What,
        int Who,
        int Later,
        int? Time,
        bool IsOptional,
        bool IsInBackground = false
    );

    private static readonly Gen<Happening> s_happening = Gen.Select(
        Gen.Int[0, 11],
        Gen.Int[0, 5],
        Gen.Int[0, 12],
        Gen.Int[0, 60].Nullable(),
        Gen.Bool,
        Gen.Bool,
        (what, who, later, time, isOptional, isInBackground) =>
            new Happening(what, who, later, time, isOptional, isInBackground)
    );

    /// <summary>
    /// Any order of events and times, ties included. Each request that joins hears one end and no more, none of its own before its time; each
    /// wait that was granted is told of once; nobody joins a fetch that is over; and nothing goes out for nobody.
    /// </summary>
    [Fact]
    public void AnyOrder_KeepsTheRules() =>
        Gen.Select(s_happening.Array[1, 120], Gen.Bool)
            .Sample(
                (happenings, hasHadToken) =>
                {
                    StorageMemory hub = new();
                    if (hasHadToken)
                    {
                        hub.TokenCame();
                    }
                    Watched watched = new(hub, happenings[0].Time, happenings[0].IsInBackground);
                    foreach (Happening happening in happenings)
                    {
                        watched.Do(happening);
                    }
                    watched.Finish();
                },
                iter: 20_000
            );

    /// <summary>A fetch, and what has to be true of it after each step.</summary>
    private sealed class Watched
    {
        private readonly FetchMembers _fetch;
        private readonly List<FetchMember> _all = [];
        private readonly HashSet<FetchMember> _heard = [];
        private int _elapsed;
        private bool _isOptional = true;
        private int _granted;
        private int _told;
        private bool _wasClosed;

        /// <summary>A request that is not in the background has really joined.</summary>
        private bool _isNeeded;

        public Watched(StorageMemory hub, int? time, bool isInBackground)
        {
            _all.Add(new FetchMember(time is { } seconds ? Seconds(seconds) : null, isInBackground ? this : null));
            _isNeeded = !isInBackground;
            _fetch = new FetchMembers(1, RequestKind.GetToken, hub, _all[0]);
        }

        private RequestTime Now => At(_elapsed, _isOptional);

        public void Do(Happening happening)
        {
            _elapsed += happening.Later;
            // Once the token is needed for good, that stays.
            _isOptional &= happening.IsOptional || happening.What < 9;
            if (!_isOptional && happening.IsOptional)
            {
                // It was refused. Otherwise it has run out, perhaps after the moment of the cut-off.
                _fetch.IsNotCutOff();
            }
            switch (happening.What)
            {
                case 0 or 1 or 2:
                    Join(happening.Time, happening.IsInBackground);
                    break;
                case 3 or 4:
                    FetchMember member = _all[happening.Who % _all.Count];
                    if (happening.What == 3 || member.LeftAt(Seconds(_elapsed)) <= TimeSpan.Zero)
                    {
                        _fetch.Leave(member, happening.What == 3, Now);
                    }
                    break;
                case 5:
                    _fetch.Settle(Now);
                    break;
                default:
                    GoOn(happening);
                    break;
            }
            Look();
        }

        /// <summary>Whatever is still to be done is done, with a strategy that gives up.</summary>
        public void Finish()
        {
            for (int i = 0; i < 20 && _fetch.Step is not RequestStep.Done; i++)
            {
                GoOn(new Happening(What: 6, Who: 0, Later: 0, Time: null, IsOptional: false));
                Look();
            }
            _fetch.Step.ShouldBe(RequestStep.Done);
            _heard.Count.ShouldBe(_all.Count);
            _told.ShouldBe(_granted);
        }

        private void Join(int? time, bool isInBackground)
        {
            FetchMember member = new(time is { } seconds ? Seconds(seconds) : null, isInBackground ? this : null);
            if (_fetch.TryJoin(member, Now))
            {
                _wasClosed.ShouldBeFalse();
                _all.Add(member);
                _isNeeded |= !isInBackground && member.End is null;
            }
            else
            {
                _fetch.IsClosed.ShouldBeTrue();
                member.End.ShouldBeNull();
            }
        }

        private void GoOn(Happening happening)
        {
            bool throws = happening.What == 11;
            switch (_fetch.Step)
            {
                case RequestStep.Prepare:
                    _fetch.Ready(Now);
                    break;
                case RequestStep.AskWaitBefore when throws:
                case RequestStep.AskMaySend when throws:
                    _fetch.Threw(new InvalidOperationException("made up"), Now);
                    break;
                case RequestStep.AskWaitBefore:
                    _granted += happening.Time is null ? 0 : 1;
                    _fetch.Granted(happening.Time is { } wait ? Seconds(wait) : null, Now);
                    break;
                case RequestStep.Wait when Seconds(_elapsed) >= _fetch.WaitsUntil || happening.What == 6:
                    _elapsed = Math.Max(_elapsed, (int)_fetch.WaitsUntil.TotalSeconds);
                    _fetch.WaitIsOver(Now);
                    break;
                case RequestStep.AskMaySend:
                    _fetch.MayGo(happening.What != 8, Now);
                    break;
                case RequestStep.Send:
                    _fetch.TryIsOver(happening.What == 7 ? s_answer : s_noToken, Seconds(_elapsed), Now);
                    break;
                case RequestStep.TellEnded:
                    _told++;
                    if (throws)
                    {
                        _fetch.Threw(new InvalidOperationException("made up"), Now);
                    }
                    else
                    {
                        _fetch.Told(Now);
                    }
                    break;
                case RequestStep.Pause:
                    _fetch.PauseIsOver(Now);
                    break;
                default:
                    break;
            }
        }

        private void Look()
        {
            (_wasClosed && !_fetch.IsClosed).ShouldBeFalse();
            _wasClosed = _fetch.IsClosed;
            while (_fetch.TakeGone() is { } member)
            {
                _heard.Add(member).ShouldBeTrue();
                MemberEnd end = member.End.ShouldNotBeNull();
                if (end.Reason is RequestEndReason.TimeIsUp)
                {
                    (end.Waited >= member.Limit).ShouldBeTrue();
                }
            }
            _fetch.IsInBackground.ShouldBe(!_isNeeded);
            if (_fetch.Step is RequestStep.Send or RequestStep.Wait or RequestStep.Pause)
            {
                _all.Exists(static member => member.End is null).ShouldBeTrue();
                // The background keeps nothing alive that others have needed.
                (
                    _isNeeded && _all.Exists(static member => member.End is null && member.IsInBackground)
                ).ShouldBeFalse();
            }
            if (_fetch.Step is RequestStep.Done)
            {
                _fetch.IsClosed.ShouldBeTrue();
                _all.TrueForAll(static member => member.End is not null).ShouldBeTrue();
            }
        }
    }
}
