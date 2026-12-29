using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// Each step of the rules, broken off by a mistake at each place where it counts the receivers. A step that asks for something has reserved nothing then. One that
/// says what has happened has noted that. And the next step goes on as if nothing had been.
/// </summary>
public sealed class HubStepsBreakOffTests
{
    private readonly MiscountedSeat _odd = new();
    private readonly HubSeatState _seat = new();
    private readonly HubSeatState _other = new();
    private readonly HubTokenRules _rules = new();
    private readonly HubToken _held;

    /// <summary>One token until 3600, taken on two connections with a receiver each.</summary>
    public HubStepsBreakOffTests()
    {
        _held = _rules.TokenCame(Until("one", 3600), TimeSpan.FromSeconds(30), At(0));
        foreach (HubSeatState seat in new[] { _seat, _other })
        {
            _rules.AddSeat(seat);
            Begins(seat, ref _held, 0, HubAdmission.Begin);
            _rules.HandOverEnded(seat.Current.ShouldNotBeNull(), HubHandOverEnd.Taken, At(0));
            _rules.AddReceiver(seat, At(0)).ShouldBeTrue();
        }
        _rules.AddSeat(_odd);
    }

    private static HubMoment At(double seconds) =>
        new(TimeSpan.FromSeconds(seconds), DateTimeOffset.UnixEpoch.AddSeconds(seconds));

    private static AccessToken Until(string text, double seconds) =>
        new(text, DateTimeOffset.UnixEpoch.AddSeconds(seconds));

    private void Begins(HubSeatState seat, ref HubToken token, double at, HubAdmission admission) =>
        _rules.Admit(seat, ref token, At(at), out _).ShouldBe(admission);

    /// <summary>A renewal has brought this token, and it goes out on both connections.</summary>
    private HubRenewal Renews(string text = "two", double until = 7200)
    {
        HubRenewal renewal = new();
        _rules.RenewalBegins(renewal);
        _rules.TokenCame(Until(text, until), TimeSpan.FromSeconds(3330), At(3300), renewal);
        _rules.TakeDue(At(3300)).ShouldNotBeNull();
        _rules.TakeDue(At(3300)).ShouldNotBeNull();
        return renewal;
    }

    /// <summary>Whether this breaks off if the count with this number fails, from now on.</summary>
    private bool BreaksOff(int at, Action step)
    {
        _odd.FailsAt = _odd.Counts + at;
        try
        {
            step();
            return false;
        }
        catch (InvalidOperationException exception) when (exception.Message is MiscountedSeat.Miscounted)
        {
            return true;
        }
        finally
        {
            _odd.FailsAt = 0;
        }
    }

    /// <summary>Plays a test for the first count, the second and so on, until the step has no more of them.</summary>
    private static void AtEachCount(Func<HubStepsBreakOffTests, int, bool> breaksOff)
    {
        int places = 0;
        while (breaksOff(new HubStepsBreakOffTests(), places + 1))
        {
            places++;
        }
        places.ShouldBeGreaterThan(0);
    }

    /// <summary>The hand-over has ended by the time an opening leaves it. So nobody is counted out, and nothing is given up.</summary>
    [Fact]
    public void LeaveOpening_AfterTheEnd_ChangesNothing()
    {
        HubToken own = new(Until("own", 5000));
        Begins(_seat, ref own, 10, HubAdmission.Begin);
        HubHandOver handOver = _seat.Current.ShouldNotBeNull();
        _rules.HandOverEnded(handOver, HubHandOverEnd.Taken, At(11));

        _rules.LeaveOpening(handOver, At(12));

        (handOver.Openings, handOver.IsGivenUp).ShouldBe((1, false));
    }

    [Fact]
    public void Admit_Begins_NothingIsReserved() =>
        AtEachCount(
            static (one, at) =>
            {
                HubToken own = new(Until("own", 5000));
                if (!one.BreaksOff(at, () => one._rules.Admit(one._seat, ref own, At(10), out _)))
                {
                    return false;
                }
                one._seat.Current.ShouldBeNull();
                one.Begins(one._seat, ref own, 10, HubAdmission.Begin);
                return true;
            }
        );

    [Fact]
    public void Admit_Joins_IsNotCounted() =>
        AtEachCount(
            static (one, at) =>
            {
                HubToken own = new(Until("own", 5000));
                one.Begins(one._seat, ref own, 10, HubAdmission.Begin);
                if (!one.BreaksOff(at, () => one._rules.Admit(one._seat, ref own, At(10), out _)))
                {
                    return false;
                }
                one._seat.Current.ShouldNotBeNull().Openings.ShouldBe(1);
                return true;
            }
        );

    [Fact]
    public void AddReceiver_AfterAStop_LeavesItStopped() =>
        AtEachCount(
            static (one, at) =>
            {
                one._rules.StopRenewing();
                if (!one.BreaksOff(at, () => one._rules.AddReceiver(one._seat, At(10))))
                {
                    one._rules.IsStopped.ShouldBeFalse();
                    return false;
                }
                (one._rules.IsStopped, one._seat.Receiving.Count).ShouldBe((true, 1));
                return true;
            }
        );

    /// <summary>All receivers have gone for a lack of memory while a renewal is under way. That stays so if the next one fails to open, so no pause follows.</summary>
    [Fact]
    public void AddReceiver_AfterALackOfMemory_LeavesNoPause() =>
        AtEachCount(
            static (one, at) =>
            {
                HubRenewal renewal = new();
                one._rules.RenewalBegins(renewal);
                one._rules.DropReceivers(At(3300));
                if (!one.BreaksOff(at, () => one._rules.AddReceiver(one._seat, At(3301))))
                {
                    return false;
                }
                one._rules.RenewalIsOver(renewal, At(3302));
                one._rules.AddReceiver(one._seat, At(3303)).ShouldBeTrue();
                one._rules.IsRenewalDue(At(3303)).ShouldBeTrue();
                return true;
            }
        );

    [Fact]
    public void RemoveReceiver_IsGone() =>
        AtEachCount(
            static (one, at) =>
            {
                one.Renews();
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                if (!one.BreaksOff(at, () => one._rules.RemoveReceiver(one._seat, At(3301))))
                {
                    return false;
                }
                (one._seat.Receiving.Count, current.BackgroundUntil, current.IsGivenUp).ShouldBe((0, null, true));
                one._rules.Settle(At(3301));
                one._rules.Receivers.ShouldBe(1);
                return true;
            }
        );

    /// <summary>The clock has failed, so nobody knows when it went. It is gone all the same.</summary>
    [Fact]
    public void RemoveReceiver_NobodyKnowsWhen_IsGone()
    {
        Renews();
        HubHandOver current = _seat.Current.ShouldNotBeNull();

        _rules.RemoveReceiver(_seat, _seat.Receiving[0], now: null);

        (_seat.Receiving.Count, current.BackgroundUntil, current.IsGivenUp).ShouldBe((0, null, true));
        _rules.Settle(At(3301));
        _rules.Receivers.ShouldBe(1);
    }

    /// <summary>It stays in the list for as long as something is under way there, but the renewal does not wait for that.</summary>
    [Fact]
    public void EndSeat_IsOver() =>
        AtEachCount(
            static (one, at) =>
            {
                one.Renews();
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                if (!one.BreaksOff(at, () => one._rules.EndSeat(one._seat, At(3301))))
                {
                    return false;
                }
                (one._seat.IsOver, current.BackgroundUntil, current.IsGivenUp).ShouldBe((true, null, true));
                one._rules.Seats.ShouldContain(one._seat);
                one._rules.HandOverEnded(current, HubHandOverEnd.Failed, At(3302));
                one._rules.Seats.ShouldNotContain(one._seat);
                one._rules.Receivers.ShouldBe(1);
                return true;
            }
        );

    [Fact]
    public void LeaveOpening_IsNotCounted() =>
        AtEachCount(
            static (one, at) =>
            {
                HubToken own = new(Until("own", 5000));
                one.Begins(one._seat, ref own, 10, HubAdmission.Begin);
                one.Begins(one._seat, ref own, 10, HubAdmission.Join);
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                if (!one.BreaksOff(at, () => one._rules.LeaveOpening(current, At(11))))
                {
                    return false;
                }
                (current.Openings, current.IsGivenUp).ShouldBe((1, false));
                one._rules.LeaveOpening(current, At(11));
                (current.Openings, current.IsGivenUp).ShouldBe((0, true));
                return true;
            }
        );

    [Fact]
    public void HandOverEnded_WithAYes_TheTokenIsHeld() =>
        AtEachCount(
            static (one, at) =>
            {
                one.Renews();
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                if (!one.BreaksOff(at, () => one._rules.HandOverEnded(current, HubHandOverEnd.Taken, At(3301))))
                {
                    return false;
                }
                (one._seat.Current, one._seat.Taken, one._rules.Held).ShouldBe((null, current.Token, current.Token));
                one._rules.Settle(At(3301));
                (one._rules.Held, one._rules.Attempt).ShouldBe((current.Token, null));
                return true;
            }
        );

    /// <summary>An opening waited for it, so it is refused everywhere. The old token stays held.</summary>
    [Fact]
    public void HandOverEnded_WithANo_TheTokenIsRefused() =>
        AtEachCount(
            static (one, at) =>
            {
                one.Renews();
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                HubToken token = current.Token;
                one.Begins(one._seat, ref token, 3300, HubAdmission.Join);
                if (!one.BreaksOff(at, () => one._rules.HandOverEnded(current, HubHandOverEnd.Refused, At(3301))))
                {
                    return false;
                }
                (one._seat.Current, token.IsRefused).ShouldBe((null, true));
                one._rules.Settle(At(3301));
                (one._rules.Held, one._rules.Attempt).ShouldBe((one._held, null));
                return true;
            }
        );

    [Fact]
    public void HandOverEnded_LacksMemory_AllAreTold() =>
        AtEachCount(
            static (one, at) =>
            {
                one.Renews();
                HubReceiving[] all = [.. one._seat.Receiving, .. one._other.Receiving];
                HubHandOver current = one._seat.Current.ShouldNotBeNull();
                if (!one.BreaksOff(at, () => one._rules.HandOverEnded(current, HubHandOverEnd.LacksMemory, At(3301))))
                {
                    return false;
                }
                all.ShouldAllBe(static receiving => receiving.HasToEnd.IsCompleted);
                one._rules.IsReceiving.ShouldBeFalse();
                return true;
            }
        );

    [Fact]
    public void DropReceivers_AllAreTold() =>
        AtEachCount(
            static (one, at) =>
            {
                HubRenewal renewal = one.Renews();
                HubReceiving[] all = [.. one._seat.Receiving, .. one._other.Receiving];
                if (!one.BreaksOff(at, () => one._rules.DropReceivers(At(3301))))
                {
                    return false;
                }
                all.ShouldAllBe(static receiving => receiving.HasToEnd.IsCompleted);
                (one._rules.IsReceiving, renewal.IsForNobody).ShouldBe((false, true));
                return true;
            }
        );

    /// <summary>It has brought nothing, so the next one comes 30 seconds later.</summary>
    [Fact]
    public void RenewalIsOver_InVain_ItsPauseIsOwed() =>
        AtEachCount(
            static (one, at) =>
            {
                HubRenewal renewal = new();
                one._rules.RenewalBegins(renewal);
                if (!one.BreaksOff(at, () => one._rules.RenewalIsOver(renewal, At(3300))))
                {
                    return false;
                }
                one._rules.Renewal.ShouldBeNull();
                one._rules.Settle(At(3305));
                (one._rules.IsRenewalDue(At(3329)), one._rules.IsRenewalDue(At(3330))).ShouldBe((false, true));
                return true;
            }
        );

    /// <summary>The same, and nobody knows when that was. So the 30 seconds count from the next look.</summary>
    [Fact]
    public void RenewalIsOver_NobodyKnowsWhen_ItsPauseIsOwed()
    {
        HubRenewal renewal = new();
        _rules.RenewalBegins(renewal);

        _rules.RenewalIsOver(renewal, now: null);

        _rules.Renewal.ShouldBeNull();
        _rules.Settle(At(3305));
        (_rules.IsRenewalDue(At(3334)), _rules.IsRenewalDue(At(3335))).ShouldBe((false, true));
    }

    /// <summary>The token is lost with the step, so the renewal has brought nothing.</summary>
    [Fact]
    public void TokenCame_TheRenewalHasBroughtNothing() =>
        AtEachCount(
            static (one, at) =>
            {
                HubRenewal renewal = new();
                one._rules.RenewalBegins(renewal);
                AccessToken given = Until("two", 7200);
                if (
                    !one.BreaksOff(at, () => one._rules.TokenCame(given, TimeSpan.FromSeconds(3330), At(3300), renewal))
                )
                {
                    renewal.HasBrought.ShouldBeTrue();
                    return false;
                }
                renewal.HasBrought.ShouldBeFalse();
                one._rules.Settle(At(3300));
                (one._rules.Held, one._rules.Attempt).ShouldBe((one._held, null));
                return true;
            }
        );

    [Fact]
    public void TakeDue_NothingIsReserved() =>
        AtEachCount(
            static (one, at) =>
            {
                HubRenewal renewal = new();
                one._rules.RenewalBegins(renewal);
                one._rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3330), At(3300), renewal);
                if (!one.BreaksOff(at, () => one._rules.TakeDue(At(3300))))
                {
                    return false;
                }
                (one._seat.Current, one._other.Current).ShouldBe((null, null));
                return true;
            }
        );

    [Fact]
    public void GoodAt_TheNextLookFindsIt() =>
        AtEachCount(
            static (one, at) =>
            {
                if (!one.BreaksOff(at, () => one._rules.GoodAt(At(10))))
                {
                    return false;
                }
                one._rules.GoodAt(At(10)).ShouldBeSameAs(one._held);
                return true;
            }
        );

    /// <summary>A token that came for a renewal before this one serves the openings that waited. To this one it is nothing, and neither is its end.</summary>
    [Fact]
    public void TokenCame_ForAnOlderRenewal_LeavesThisOneAlone()
    {
        HubRenewal old = new();
        HubRenewal now = new();
        _rules.RenewalBegins(now);

        _rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3330), At(3300), old);
        _rules.RenewalIsOver(old, At(3300));

        (_rules.Renewal, now.HasBrought, _rules.Attempt, _rules.Held).ShouldBe((now, false, null, _held));
    }

    /// <summary>A renewal has run out of memory. A receiver opens before it is said to be over. No pause follows all the same.</summary>
    [Fact]
    public void RenewalIsOver_HadRunOutOfMemory_LeavesNoPause()
    {
        HubRenewal renewal = new() { HasRunOut = true };
        _rules.RenewalBegins(renewal);
        _rules.DropReceivers(At(3300));
        _rules.AddReceiver(_seat, At(3300)).ShouldBeTrue();

        _rules.RenewalIsOver(renewal, At(3300));

        _rules.IsRenewalDue(At(3300)).ShouldBeTrue();
    }

    /// <summary>
    /// Two connections hand over copies of one token. One of them ends, and the other one gets a no at an opening. Then the first one's yes comes. The token is
    /// refused by then, so it is not held.
    /// </summary>
    [Fact]
    public void HandOverEnded_YesOnAnEndedConnectionAfterANoElsewhere_IsNotHeld()
    {
        HubToken here = new(Until("own", 5000));
        HubToken there = new(Until("own", 5000));
        Begins(_seat, ref here, 10, HubAdmission.Begin);
        Begins(_other, ref there, 10, HubAdmission.Begin);
        HubHandOver late = _seat.Current.ShouldNotBeNull();
        _rules.EndSeat(_seat, At(11));

        _rules.HandOverEnded(_other.Current.ShouldNotBeNull(), HubHandOverEnd.Refused, At(12));
        _rules.HandOverEnded(late, HubHandOverEnd.Taken, At(13));

        (here.IsRefused, _rules.Held).ShouldBe((true, _held));
    }

    /// <summary>
    /// Two tries wait for one fetch, and its token has run out when it comes. So nobody holds it, and both have the same one. The hub refuses it to the first try. Then
    /// it does not go out for the second one either.
    /// </summary>
    [Fact]
    public void Admit_ASharedTokenThatNobodyHoldsWasRefused_DoesNotGoOutAgain()
    {
        HubTokenRules rules = new();
        HubSeatState first = new();
        HubSeatState second = new();
        rules.AddSeat(first);
        rules.AddSeat(second);
        HubToken shared = rules.TokenCame(Until("late", 5), TimeSpan.FromSeconds(40), At(10));
        rules.Held.ShouldBeNull();
        rules.Admit(first, ref shared, At(10), out HubHandOver? handOver, hadRunOut: true).ShouldBe(HubAdmission.Begin);

        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Refused, At(11));

        rules.Admit(second, ref shared, At(12), out _, hadRunOut: true).ShouldBe(HubAdmission.IsRefused);
    }

    /// <summary>
    /// An attempt's time is over, and nobody has looked since. Then a token comes that lasts longer. The pause after that attempt counts from its own end all the same,
    /// and not from this late look.
    /// </summary>
    [Fact]
    public void TokenCame_TheAttemptBeforeWasOverLongAgo_ItsPauseCountsFromItsEnd()
    {
        HubToken two = _rules.TokenCame(Until("two", 3601), TimeSpan.FromSeconds(3630), At(3600));
        _rules.Attempt.ShouldNotBeNull();
        HubHandOver silent = _rules.TakeDue(At(3600)).ShouldNotBeNull();

        _rules.TokenCame(Until("three", 3945), TimeSpan.FromSeconds(3670), At(3640));

        // What was in vain there counts from the same moment.
        silent.Seat.InVainAt(two).ShouldBe(TimeSpan.FromSeconds(3630));
        _rules.HandOverEnded(silent, HubHandOverEnd.Failed, At(3640));
        for (int i = 0; i < 2; i++)
        {
            _rules.HandOverEnded(_rules.TakeDue(At(3641)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3641));
        }
        (_rules.IsRenewalDue(At(3659)), _rules.IsRenewalDue(At(3660))).ShouldBe((false, true));
    }

    /// <summary>A connection was over before it was added. It never counts.</summary>
    [Fact]
    public void AddSeat_IsOverByNow_NeverCounts()
    {
        HubSeatState over = new();
        _rules.EndSeat(over, At(10));

        _rules.AddSeat(over);

        _rules.Seats.ShouldNotContain(over);
    }
}
