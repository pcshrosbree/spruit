using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What is decided about a hub's token, without a clock, a hub or a credential.</summary>
public sealed class HubTokenRulesTests
{
    private static readonly DateTimeOffset s_start = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static HubMoment At(double seconds) => new(TimeSpan.FromSeconds(seconds), s_start.AddSeconds(seconds));

    private static AccessToken Until(string text, double seconds) => new(text, s_start.AddSeconds(seconds));

    private static HubSeatState Seat(HubTokenRules rules)
    {
        HubSeatState seat = new();
        rules.AddSeat(seat);
        return seat;
    }

    /// <summary>The hub takes this token on this connection, for an opening.</summary>
    private static void Take(HubTokenRules rules, HubSeatState seat, HubToken token, double seconds)
    {
        rules.Admit(seat, ref token, At(seconds), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);
        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Taken, At(seconds));
    }

    /// <summary>The hub refuses this token on another connection, for an opening.</summary>
    private static void Refuse(HubTokenRules rules, HubToken token, double seconds)
    {
        rules.Admit(Seat(rules), ref token, At(seconds), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);
        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Refused, At(seconds));
    }

    /// <summary>A hub with so many connections. Each has an open receiver, and the hub has taken a token there that lasts an hour.</summary>
    private static (HubTokenRules Rules, HubSeatState[] Seats, HubToken Token) Reading(int connections)
    {
        HubTokenRules rules = new();
        HubToken token = rules.TokenCame(Until("one", 3600), TimeSpan.FromSeconds(30), At(0));
        HubSeatState[] seats = new HubSeatState[connections];
        for (int i = 0; i < connections; i++)
        {
            seats[i] = Seat(rules);
            Take(rules, seats[i], token, 0);
            rules.AddReceiver(seats[i], At(0));
        }
        return (rules, seats, token);
    }

    /// <summary>A renewal at this time brings this token.</summary>
    private static HubToken Renew(HubTokenRules rules, string text, double until, double at)
    {
        rules.IsRenewalDue(At(at)).ShouldBeTrue();
        rules.FetchBegins();
        HubToken token = rules.TokenCame(Until(text, until), TimeSpan.FromSeconds(at + 30), At(at), isRenewal: true);
        rules.FetchIsOver(At(at));
        return token;
    }

    [Fact]
    public void IsRenewalDue_FiveMinutesAreLeft_OnlyWithAReceiver()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);

        rules.NextIn(At(0)).ShouldBe(TimeSpan.FromMinutes(55));
        rules.IsRenewalDue(At(3299)).ShouldBeFalse();
        rules.IsRenewalDue(At(3300)).ShouldBeTrue();
        rules.RemoveReceiver(seats[0], At(3300));

        rules.IsRenewalDue(At(3300)).ShouldBeFalse();
        rules.NextIn(At(3300)).ShouldBeNull();
    }

    /// <summary>The first connection that takes the new token makes it the held one. The other one gets it again after thirty seconds, without a fetch.</summary>
    [Theory]
    [InlineData(nameof(HubHandOverEnd.Refused))]
    [InlineData(nameof(HubHandOverEnd.Failed))]
    public void HandOverEnded_OneOfTwoTakesIt_IsHeldAndRepeatedOnTheOther(string end)
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        (rules.Held, rules.Attempt).ShouldBe((old, renewed));
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.TakeDue(At(3300)).ShouldBeNull();

        rules.HandOverEnded(second, Enum.Parse<HubHandOverEnd>(end), At(3302));
        rules.HandOverEnded(first, HubHandOverEnd.Taken, At(3303));

        (rules.Held, rules.Attempt).ShouldBe((renewed, null));
        rules.IsRenewalDue(At(3331)).ShouldBeFalse();
        rules.TakeDue(At(3331)).ShouldBeNull();
        rules.NextIn(At(3331)).ShouldBe(TimeSpan.FromSeconds(1));
        HubHandOver again = rules.TakeDue(At(3332)).ShouldNotBeNull();
        (again.Seat, again.Token, again.BackgroundUntil).ShouldBe(
            (second.Seat, renewed, (TimeSpan?)TimeSpan.FromSeconds(3362))
        );
    }

    /// <summary>
    /// A token was in vain on one connection, and a newer one after it. Then the other connection takes the first token after all. The thirty seconds
    /// on the first connection still count from when it was in vain there.
    /// </summary>
    [Fact]
    public void TakeDue_AnotherTokenWasInVainInBetween_StillWaitsForThePause()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver here = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver there = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.HandOverEnded(here, HubHandOverEnd.Failed, At(3301));
        rules.TokenCame(Until("three", 9000), TimeSpan.FromSeconds(3332), At(3302), isRenewal: true);
        rules.HandOverEnded(rules.TakeDue(At(3302)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3303));
        rules.HandOverEnded(there, HubHandOverEnd.Taken, At(3304));
        rules.HandOverEnded(rules.TakeDue(At(3304)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3305));
        (rules.Held, rules.Attempt).ShouldBe((renewed, null));

        rules.TakeDue(At(3330)).ShouldBeNull();

        HubHandOver again = rules.TakeDue(At(3331)).ShouldNotBeNull();
        (again.Seat, again.Token).ShouldBe((seats[0], renewed));
    }

    /// <summary>No connection takes it, so the attempt has brought nothing. The next one fetches again, after thirty seconds.</summary>
    [Fact]
    public void HandOverEnded_NobodyTakesIt_IsDroppedAndFetchedAgain()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 2);
        // Nobody receives here, so nobody waits for this one.
        Seat(rules);
        Renew(rules, "two", 7200, at: 3300);
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3300)).ShouldNotBeNull();

        rules.HandOverEnded(first, HubHandOverEnd.Refused, At(3301));
        rules.HandOverEnded(second, HubHandOverEnd.Refused, At(3302));

        (rules.Held, rules.Attempt).ShouldBe((old, null));
        rules.IsRenewalDue(At(3331)).ShouldBeFalse();
        rules.IsRenewalDue(At(3332)).ShouldBeTrue();
    }

    /// <summary>
    /// The old token has run out, and an opening has brought another one. It is held at once, but no connection that receives takes it. It has an hour left, and
    /// is renewed all the same.
    /// </summary>
    [Fact]
    public void HandOverEnded_NobodyTakesTheHeldOne_IsFetchedAgain()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        HubToken renewed = rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3631), At(3601));
        HubHandOver handOver = rules.TakeDue(At(3601)).ShouldNotBeNull();
        (rules.Held, rules.Attempt).ShouldBe((renewed, renewed));

        rules.HandOverEnded(handOver, HubHandOverEnd.Failed, At(3602));

        rules.TakeDue(At(3632)).ShouldBeNull();
        rules.IsRenewalDue(At(3632)).ShouldBeTrue();
        // An opening hands it over all the same, and the hub takes it. So it is as good as any other.
        Take(rules, handOver.Seat, renewed, 3633);
        rules.IsRenewalDue(At(3700)).ShouldBeFalse();
    }

    /// <summary>A token that runs out no later than the last one is none, also if the last one has run out by then.</summary>
    [Theory]
    [InlineData(3300)]
    [InlineData(3700)]
    public void TokenCame_RunsOutNoLater_BringsNothing(double at)
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 1);

        Renew(rules, "two", 3600, at);

        (rules.Held, rules.Attempt).ShouldBe((old, null));
        rules.TakeDue(At(at)).ShouldBeNull();
        rules.IsRenewalDue(At(at + 29)).ShouldBeFalse();
        rules.IsRenewalDue(At(at + 30)).ShouldBeTrue();
    }

    /// <summary>The new token has run out by this machine's clock, but later than the old one. The hub decides, and the next attempt comes soon.</summary>
    [Fact]
    public void TokenCame_HasRunOutButLater_IsHandedOver()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 3650, at: 3700);

        HubHandOver handOver = rules.TakeDue(At(3700)).ShouldNotBeNull();
        rules.HandOverEnded(handOver, HubHandOverEnd.Taken, At(3701));

        (rules.Held, seats[0].Taken).ShouldBe((renewed, renewed));
        rules.IsRenewalDue(At(3729)).ShouldBeFalse();
        rules.IsRenewalDue(At(3730)).ShouldBeTrue();
    }

    /// <summary>A receiver opens with the old token while a renewal is over on the other connections already.</summary>
    [Fact]
    public void AddReceiver_WithAnOlderToken_GetsTheHeldOneAtOnce()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 1);
        HubSeatState late = Seat(rules);
        Take(rules, late, old, 3290);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3301));
        rules.TakeDue(At(3301)).ShouldBeNull();

        rules.AddReceiver(late, At(3400));

        HubHandOver due = rules.TakeDue(At(3400)).ShouldNotBeNull();
        (due.Seat, due.Token, due.BackgroundUntil).ShouldBe((late, renewed, (TimeSpan?)TimeSpan.FromSeconds(3430)));
    }

    /// <summary>The hub refuses a token that an opening waited for. It is gone for all, also if it came by a renewal and another connection has taken it.</summary>
    [Fact]
    public void HandOverEnded_RefusedAtAnOpening_IsNoLongerHeld()
    {
        (HubTokenRules rules, _, HubToken token) = Reading(connections: 1);
        HubSeatState other = Seat(rules);
        rules.Admit(other, ref token, At(10), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Refused, At(11));

        (rules.Held, token.IsRefused).ShouldBe((null, true));
        rules.IsRenewalDue(At(11)).ShouldBeTrue();
        // Another opening had chosen it before. It takes a good one if there is one, and else it hears of the refusal.
        rules.Admit(other, ref token, At(12), out _).ShouldBe(HubAdmission.IsRefused);
        HubToken next = rules.TokenCame(Until("two", 3600), TimeSpan.FromSeconds(43), At(13));
        rules.Admit(other, ref token, At(14), out _).ShouldBe(HubAdmission.Begin);
        token.ShouldBe(next);
    }

    /// <summary>Two openings need the same token on one connection: it goes out once. When one of them leaves, the other still waits for it.</summary>
    [Fact]
    public void Admit_TwoOpenings_ShareOneHandOver()
    {
        HubTokenRules rules = new();
        HubToken token = rules.TokenCame(Until("one", 3600), TimeSpan.FromSeconds(30), At(0));
        HubSeatState seat = Seat(rules);
        rules.Admit(seat, ref token, At(0), out HubHandOver? first).ShouldBe(HubAdmission.Begin);
        rules.Admit(seat, ref token, At(0), out HubHandOver? second).ShouldBe(HubAdmission.Join);
        second.ShouldBeSameAs(first);

        rules.LeaveOpening(first.ShouldNotBeNull(), At(0));
        first.IsGivenUp.ShouldBeFalse();
        rules.LeaveOpening(first, At(0));

        first.IsGivenUp.ShouldBeTrue();
        rules.Admit(seat, ref token, At(1), out _).ShouldBe(HubAdmission.WaitForAnother);
    }

    /// <summary>An opening has chosen its token and is held up. Meanwhile the connection gets a newer one, and both run out. The older one stays at home.</summary>
    [Fact]
    public void Admit_OlderThanTheTakenOne_SendsNothing()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken old) = Reading(connections: 1);
        Renew(rules, "two", 3650, at: 3500);
        rules.HandOverEnded(rules.TakeDue(At(3500)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3501));

        rules.Admit(seats[0], ref old, At(3700), out _).ShouldBe(HubAdmission.NotNeeded);
    }

    /// <summary>An opening hands the new token over already. The renewal waits for that too, for its own time, and doesn't end the opening's.</summary>
    [Fact]
    public void Settle_OpeningHandsItOver_TheRenewalWaitsAlong()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken token = rules.TokenCame(Until("two", 9000), TimeSpan.FromSeconds(3730), At(3700));
        rules.Admit(seats[0], ref token, At(3705), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        rules.TakeDue(At(3705)).ShouldBeNull();
        handOver.ShouldNotBeNull().BackgroundUntil.ShouldBe(TimeSpan.FromSeconds(3730));
        rules.Settle(At(3730));

        (handOver.BackgroundUntil, handOver.IsGivenUp).ShouldBe((null, false));
        rules.IsRenewalDue(At(3760)).ShouldBeTrue();
    }

    /// <summary>Another hand-over occupies the connection beyond the time for this one. So it was in vain there, and the attempt is over.</summary>
    [Fact]
    public void Settle_NeverGotThereInTime_CountsAsInVain()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken own = new HubToken(Until("an opening's own", 9000));
        rules.Admit(seats[0], ref own, At(3295), out _).ShouldBe(HubAdmission.Begin);
        Renew(rules, "two", 7200, at: 3300);
        rules.TakeDue(At(3329)).ShouldBeNull();
        rules.Attempt.ShouldNotBeNull();
        rules.NextIn(At(3329)).ShouldBe(TimeSpan.FromSeconds(1));

        rules.TakeDue(At(3330)).ShouldBeNull();

        rules.Attempt.ShouldBeNull();
        rules.IsRenewalDue(At(3359)).ShouldBeFalse();
        rules.IsRenewalDue(At(3360)).ShouldBeTrue();
    }

    /// <summary>The same with two tokens at once. With the candidate gone, the held one counts again, and its time is over as well.</summary>
    [Fact]
    public void Settle_CandidateIsDropped_TheHeldOneIsLookedAtInTheSameStep()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken own = new HubToken(Until("an opening's own", 9900));
        rules.Admit(seats[0], ref own, At(3699), out _).ShouldBe(HubAdmission.Begin);
        HubToken held = rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3730), At(3700));
        HubToken candidate = rules.TokenCame(
            Until("three", 9000),
            TimeSpan.FromSeconds(3735),
            At(3710),
            isRenewal: true
        );
        (rules.Held, rules.Attempt).ShouldBe((held, candidate));

        rules.TakeDue(At(3735)).ShouldBeNull();

        (rules.Attempt, rules.NextIn(At(3735))).ShouldBe((null, (TimeSpan?)TimeSpan.FromSeconds(30)));
    }

    /// <summary>
    /// A connection loses its last receiver and gets another one, and the call that was given up in between doesn't end. The renewal waits no longer
    /// than its own time.
    /// </summary>
    [Fact]
    public void Settle_AGivenUpHandOverNeverEnds_CountsAsInVainInTime()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        Renew(rules, "two", 7200, at: 3300);
        HubHandOver stuck = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver other = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.RemoveReceiver(seats[0], At(3301));
        rules.AddReceiver(seats[0], At(3302));
        stuck.IsGivenUp.ShouldBeTrue();
        rules.HandOverEnded(other, HubHandOverEnd.Failed, At(3303));
        rules.Attempt.ShouldNotBeNull();

        rules.TakeDue(At(3330)).ShouldBeNull();

        (rules.Attempt, rules.NextIn(At(3330))).ShouldBe((null, (TimeSpan?)TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void RemoveReceiver_TheLastOneOfAConnection_GivesUpWhatOnlyTheRenewalWaitedFor()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(second.Seat, ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);

        rules.RemoveReceiver(seats[0], At(3302));
        rules.RemoveReceiver(seats[1], At(3302));

        (first.IsGivenUp, second.IsGivenUp).ShouldBe((true, false));
        // An opening still waits for this token, and the hub can take it.
        rules.Attempt.ShouldBe(renewed);
        rules.LeaveOpening(second, At(3304));
        (rules.Attempt, rules.NextIn(At(3304))).ShouldBe((null, null));
        // The attempt has brought nothing. A read that begins right after it does not begin another one at once.
        rules.AddReceiver(seats[0], At(3305)).ShouldBeTrue();
        rules.NextIn(At(3305)).ShouldBe(TimeSpan.FromSeconds(29));
    }

    /// <summary>The last connection that was still to be tried ends. So nobody has taken the token, and that is decided at once.</summary>
    [Fact]
    public void EndSeat_WasTheLastToTry_EndsTheAttempt()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken token) = Reading(connections: 2);
        Renew(rules, "two", 7200, at: 3300);
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.HandOverEnded(first, HubHandOverEnd.Failed, At(3301));
        HubSeatState other = seats[1];

        rules.EndSeat(other, At(3302));

        (rules.Receivers, rules.Attempt).ShouldBe((1, null));
        rules.NextIn(At(3302)).ShouldBe(TimeSpan.FromSeconds(30));
        rules.AddReceiver(other, At(3303)).ShouldBeFalse();
        rules.Admit(other, ref token, At(3303), out _).ShouldBe(HubAdmission.IsOver);
        rules.Receivers.ShouldBe(1);
    }

    /// <summary>The hub has refused the last token, so how long that would have lasted counts for nothing.</summary>
    [Fact]
    public void TokenCame_AfterARefusal_CountsAlsoIfItRunsOutSooner()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken token) = Reading(connections: 1);
        Refuse(rules, token, 10);

        HubToken sooner = rules.TokenCame(Until("two", 3000), TimeSpan.FromSeconds(41), At(11));

        rules.Held.ShouldBe(sooner);
        // The hub has taken the refused one there. That counts for nothing either.
        HubHandOver due = rules.TakeDue(At(11)).ShouldNotBeNull();
        (due.Seat, due.Token).ShouldBe((seats[0], sooner));
    }

    /// <summary>The same, and both run out at the same moment. They are two tokens all the same, so this one goes out.</summary>
    [Fact]
    public void TokenCame_AfterARefusalWithTheSameEnd_GoesOut()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken token) = Reading(connections: 1);
        Refuse(rules, token, 10);

        HubToken next = rules.TokenCame(Until("two", 3600), TimeSpan.FromSeconds(41), At(11));

        rules.TakeDue(At(11)).ShouldNotBeNull().Seat.ShouldBeSameAs(seats[0]);
        rules.Held.ShouldBe(next);
    }

    /// <summary>
    /// An opening fetches a token of its own while a renewal's fetch is under way, and that one brings nothing. So the pause begins, and doesn't depend on
    /// what the opening's token is worth.
    /// </summary>
    [Fact]
    public void FetchIsOver_OnlyAnOpeningHasBroughtAToken_BeginsThePause()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        rules.FetchBegins();
        HubToken token = rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3630), At(3600));
        rules.HandOverEnded(rules.TakeDue(At(3600)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3600));
        rules.FetchIsOver(At(3601));

        Refuse(rules, token, 3602);

        rules.NextIn(At(3602)).ShouldBe(TimeSpan.FromSeconds(29));
    }

    /// <summary>
    /// The new token is held at once and still being handed over when it has less than five minutes left. That attempt is under way, so no other one begins.
    /// </summary>
    [Fact]
    public void IsRenewalDue_HeldOneIsStillBeingHandedOver_Waits()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        Renew(rules, "two", 4010, at: 3700);
        HubHandOver handOver = rules.TakeDue(At(3700)).ShouldNotBeNull();

        rules.IsRenewalDue(At(3711)).ShouldBeFalse();
        rules.NextIn(At(3711)).ShouldBe(TimeSpan.FromSeconds(19));

        rules.HandOverEnded(handOver, HubHandOverEnd.Taken, At(3712));
        rules.IsRenewalDue(At(3712)).ShouldBeTrue();
    }

    /// <summary>
    /// The hub takes a token long after the renewal has given it up, and that one lasts longer than the next one, which is being tried by then. So the next one
    /// is of no use, and its attempt has brought nothing. That is so while the old token is good, and also if the next one is held already.
    /// </summary>
    [Theory]
    [InlineData(3360)]
    [InlineData(3601)]
    public void HandOverEnded_LateYesToALongerOne_EndsTheAttemptOfTheNext(double next)
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        HubToken late = Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Settle(At(3330));
        handOver.IsGivenUp.ShouldBeTrue();
        HubToken dropped = Renew(rules, "three", 7100, next);
        (rules.Attempt ?? rules.Held).ShouldBe(dropped);

        rules.HandOverEnded(handOver, HubHandOverEnd.Taken, At(next + 1));

        (rules.Held, rules.Attempt).ShouldBe((late, null));
        Refuse(rules, late, next + 2);
        rules.NextIn(At(next + 2)).ShouldBe(TimeSpan.FromSeconds(29));
    }

    /// <summary>The new token was good, so nothing holds the next attempt back when the hub refuses it at an opening.</summary>
    [Fact]
    public void FetchIsOver_HasBroughtAToken_BeginsNoPause()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3301));

        Refuse(rules, renewed, 3302);

        rules.IsRenewalDue(At(3302)).ShouldBeTrue();
    }

    /// <summary>A renewal brings a token when nobody receives any more. It is dropped, so the next receiver begins no other one at once.</summary>
    /// <param name="at">When the fetch begins. The old token runs out at 3600.</param>
    [Theory]
    [InlineData(3300)]
    [InlineData(3600)]
    public void TokenCame_NobodyReceivesAnyMore_IsDroppedAndThePauseBegins(double at)
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken old) = Reading(connections: 1);
        rules.FetchBegins();
        rules.RemoveReceiver(seats[0], At(at + 1));

        rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(at + 30), At(at + 2), isRenewal: true);
        rules.FetchIsOver(At(at + 2));

        (rules.Held, rules.Attempt).ShouldBe((old, null));
        rules.GoodAt(At(at + 2)).ShouldBe(at < 3600 ? old : null);
        rules.AddReceiver(seats[0], At(at + 3)).ShouldBeTrue();
        rules.NextIn(At(at + 3)).ShouldBe(TimeSpan.FromSeconds(29));
    }

    /// <summary>
    /// The hub took a token long ago, on a connection that has ended since. A renewal brings it again, and no connection takes it now. What it was worth then
    /// does not count, so the attempt has brought nothing, and the next one fetches again.
    /// </summary>
    [Fact]
    public void TokenCame_WasTakenLongAgo_IsANewAttempt()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken one) = Reading(connections: 1);
        Take(rules, Seat(rules), new HubToken(Until("longest", 9000)), 1);
        HubSeatState ended = Seat(rules);
        Take(rules, ended, new HubToken(Until("again", 7200)), 2);
        rules.EndSeat(ended, At(3));
        HubToken longest = rules.Held.ShouldNotBeNull();
        rules.HandOverEnded(rules.TakeDue(At(3)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3));
        Refuse(rules, longest, 4);
        rules.Held.ShouldBeNull();
        rules.TokenCame(Until("short", 3601), TimeSpan.FromSeconds(34), At(4));
        rules.HandOverEnded(rules.TakeDue(At(4)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(4));

        HubToken again = Renew(rules, "again", 7200, at: 3301);
        HubHandOver handOver = rules.TakeDue(At(3301)).ShouldNotBeNull();
        handOver.Token.ShouldBeSameAs(again);
        rules.HandOverEnded(handOver, HubHandOverEnd.Refused, At(3302));

        (rules.Attempt, rules.Held?.Token.Token).ShouldBe((null, "short"));
        rules.TakeDue(At(3332)).ShouldBeNull();
        rules.IsRenewalDue(At(3332)).ShouldBeTrue();
        (seats[0].Taken, one.IsRefused).ShouldBe((rules.Held, false));
    }

    /// <summary>
    /// A renewal brings a token that the hub has taken on a connection which is still there. That is as good as if it took it now, so the token is held at
    /// once.
    /// </summary>
    [Fact]
    public void TokenCame_IsTakenSomewhere_IsHeldAtOnce()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        Take(rules, Seat(rules), new HubToken(Until("longest", 9000)), 1);
        Take(rules, Seat(rules), new HubToken(Until("again", 7200)), 2);
        rules.HandOverEnded(rules.TakeDue(At(3)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3));
        Refuse(rules, rules.Held.ShouldNotBeNull(), 4);
        rules.TokenCame(Until("short", 3601), TimeSpan.FromSeconds(34), At(4));
        rules.HandOverEnded(rules.TakeDue(At(4)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(4));

        HubToken again = Renew(rules, "again", 7200, at: 3301);

        (rules.Held, rules.Attempt).ShouldBe((again, null));
        rules.TakeDue(At(3301)).ShouldNotBeNull().Token.ShouldBeSameAs(again);
    }

    /// <summary>The credential gives the held token again, and the one of the attempt. Both runs out no later, so nothing changes.</summary>
    [Fact]
    public void TokenCame_SameTextAgain_ChangesNothing()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);

        rules.TokenCame(Until("one", 3600), TimeSpan.FromSeconds(3331), At(3301));
        rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3331), At(3301));

        (rules.Held, rules.Attempt).ShouldBe((old, renewed));
        rules.NextIn(At(3301)).ShouldBe(TimeSpan.Zero);
    }

    /// <summary>
    /// Two openings ask the credential for themselves, and each gets the same text. Once the hub has taken it on a connection, it does not go out there again,
    /// and a refusal takes it from everybody.
    /// </summary>
    [Fact]
    public void Admit_SameTextOfTwoOpenings_CountsOnce()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken token) = Reading(connections: 1);
        Refuse(rules, token, 10);
        HubToken one = new(Until("two", 7200));
        HubToken two = new(Until("two", 7200));
        Take(rules, seats[0], one, 12);

        rules.Admit(seats[0], ref two, At(13), out _).ShouldBe(HubAdmission.NotNeeded);

        Refuse(rules, two, 14);
        (rules.Held, one.IsRefused).ShouldBe((null, true));
    }

    /// <summary>
    /// A connection is due to get the token again, and an opening there hands it over first, just then or a little before. The renewal waits for that too, so
    /// its next pause begins with that end.
    /// </summary>
    [Theory]
    [InlineData(3330)]
    [InlineData(3315)]
    public void Settle_OpeningRepeatsAHandOverThatIsDue_TheRenewalWaitsAlong(double at)
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3300));
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3300));
        rules.Admit(seats[0], ref renewed, At(at), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);
        if (at < 3330)
        {
            handOver.ShouldNotBeNull().BackgroundUntil.ShouldBeNull();
            rules.NextIn(At(at)).ShouldBe(TimeSpan.FromSeconds(3330 - at));
            rules.TakeDue(At(3330)).ShouldBeNull();
        }

        handOver.ShouldNotBeNull().BackgroundUntil.ShouldBe(TimeSpan.FromSeconds(3360));

        rules.HandOverEnded(handOver, HubHandOverEnd.Failed, At(3331));
        rules.TakeDue(At(3331)).ShouldBeNull();
        rules.NextIn(At(3331)).ShouldBe(TimeSpan.FromSeconds(30));
    }

    /// <summary>The same, but the opening's hand-over fails before anybody has looked after the pause. It still counts for the renewal.</summary>
    [Fact]
    public void HandOverEnded_ARepeatCameDueMeanwhile_CountsForTheRenewal()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3300));
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3300));
        rules.Admit(seats[0], ref renewed, At(3315), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Failed, At(3331));

        // Whoever made the call can see it too.
        handOver.BackgroundUntil.ShouldNotBeNull();
        rules.TakeDue(At(3331)).ShouldBeNull();
        rules.NextIn(At(3331)).ShouldBe(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// No connection has taken the renewed token, so the pause has begun. An opening that has chosen it before tries it on another connection, and the hub
    /// refuses it there too.
    /// The attempt was over before, so the next one is not put off.
    /// </summary>
    [Fact]
    public void HandOverEnded_FailedOneIsRefusedAtAnOpening_TheRenewalIsNotPutOff()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3600);
        rules.HandOverEnded(rules.TakeDue(At(3600)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3602));
        rules.Attempt.ShouldBeNull();

        Refuse(rules, renewed, 3631);

        rules.IsRenewalDue(At(3631)).ShouldBeFalse();
        rules.IsRenewalDue(At(3632)).ShouldBeTrue();
    }

    /// <summary>
    /// Openings bring tokens that have run out, also some that ran out later than the held one. However many come, the next attempt to renew is due when it was
    /// before.
    /// </summary>
    [Theory]
    [InlineData(3500)]
    [InlineData(3628)]
    public void TokenCame_OpeningsBringNothingGood_TheRenewalIsNotPutOff(double until)
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        rules.IsRenewalDue(At(3600)).ShouldBeTrue();
        rules.FetchBegins();
        rules.FetchIsOver(At(3600));

        rules.TokenCame(Until("two", until), TimeSpan.FromSeconds(3659), At(3629));

        rules.IsRenewalDue(At(3629)).ShouldBeFalse();
        rules.IsRenewalDue(At(3630)).ShouldBeTrue();
    }

    /// <summary>
    /// The hub has refused the longest token at an opening. The connection that receives still has a shorter one, and that lasts longer than the one that an
    /// opening elsewhere brings now. So nobody but openings needs that one: no attempt begins, and none has failed.
    /// </summary>
    private static (HubTokenRules Rules, HubSeatState Seat, HubToken Shorter) WithOneThatNoReceiverNeeds(
        double until = 2000
    )
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken longest = new(Until("longest", 7200));
        Take(rules, Seat(rules), longest, 10);
        rules.HandOverEnded(rules.TakeDue(At(10)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(11));
        Refuse(rules, longest, 12);
        HubToken shorter = rules.TokenCame(Until("shorter", until), TimeSpan.FromSeconds(130), At(100));
        rules.Attempt.ShouldBeNull();
        return (rules, seats[0], shorter);
    }

    [Fact]
    public void TokenCame_EveryReceiverHasALongerOne_BeginsNoAttempt()
    {
        (HubTokenRules rules, _, HubToken shorter) = WithOneThatNoReceiverNeeds();

        (rules.Held, rules.Attempt, rules.TakeDue(At(100))).ShouldBe((shorter, null, null));
        // The renewal is due five minutes before its end, and no pause has begun.
        rules.NextIn(At(100)).ShouldBe(TimeSpan.FromSeconds(1600));
        rules.IsRenewalDue(At(1700)).ShouldBeTrue();
    }

    /// <summary>The same with a token that has little more than five minutes left. A pause that began by mistake would put its renewal off.</summary>
    [Fact]
    public void TokenCame_EveryReceiverHasALongerOne_BeginsNoPause()
    {
        (HubTokenRules rules, _, _) = WithOneThatNoReceiverNeeds(until: 410);

        (rules.IsRenewalDue(At(109)), rules.IsRenewalDue(At(110))).ShouldBe((false, true));
    }

    /// <summary>A connection that has none yet gets a receiver. Now somebody needs it.</summary>
    [Fact]
    public void AddReceiver_NobodyHadNeededTheOpeningsToken_BeginsTheAttempt()
    {
        (HubTokenRules rules, _, HubToken shorter) = WithOneThatNoReceiverNeeds();
        HubSeatState other = Seat(rules);

        rules.AddReceiver(other, At(101)).ShouldBeTrue();

        rules.Attempt.ShouldBe(shorter);
        HubHandOver handOver = rules.TakeDue(At(101)).ShouldNotBeNull();
        (handOver.Seat, handOver.BackgroundUntil).ShouldBe((other, TimeSpan.FromSeconds(131)));
    }

    /// <summary>The last receiver goes. The hub has not taken that token anywhere, and no read needs it any more, so it goes too.</summary>
    [Fact]
    public void RemoveReceiver_NobodyHadNeededTheOpeningsToken_DropsIt()
    {
        (HubTokenRules rules, HubSeatState seat, _) = WithOneThatNoReceiverNeeds();

        rules.RemoveReceiver(seat, At(101));

        rules.GoodAt(At(101)).ShouldBeNull();
    }

    /// <summary>An opening gets a token that is of no use, at the moment at which the attempt's time is over. That is noticed all the same.</summary>
    [Fact]
    public void TokenCame_OfNoUseWhenTheTimeIsOver_EndsTheAttempt()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        Renew(rules, "two", 7200, at: 3600);
        HubHandOver handOver = rules.TakeDue(At(3600)).ShouldNotBeNull();

        rules.TokenCame(Until("three", 3500), TimeSpan.FromSeconds(3660), At(3630));

        (rules.Attempt, handOver.IsGivenUp).ShouldBe((null, true));
    }

    /// <summary>
    /// By this machine's clock, all tokens have run out. A renewal's is on its way to two connections, and an opening gets one that runs out no sooner. The hub has
    /// not taken that one, so the renewal goes on.
    /// </summary>
    [Fact]
    public void TokenCame_OpeningsOneHasRunOut_LeavesTheAttemptAlone()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 3650, at: 3700);
        HubHandOver first = rules.TakeDue(At(3700)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3700)).ShouldNotBeNull();

        rules.TokenCame(Until("three", 3651), TimeSpan.FromSeconds(3731), At(3701));

        (rules.Held, rules.Attempt).ShouldBe((old, renewed));
        (first.IsGivenUp, second.IsGivenUp).ShouldBe((false, false));
    }

    /// <summary>
    /// A renewal's token has little time left, so a pause begins with it. Then memory is lacking for its hand-over. That is no failed attempt, so the next read
    /// renews at once.
    /// </summary>
    [Fact]
    public void HandOverEnded_ShortTokenLacksMemory_LeavesNoPause()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        Renew(rules, "two", 3650, at: 3500);
        HubHandOver handOver = rules.TakeDue(At(3500)).ShouldNotBeNull();

        rules.HandOverEnded(handOver, HubHandOverEnd.LacksMemory, At(3501));

        rules.Receivers.ShouldBe(0);
        rules.AddReceiver(seats[0], At(3502)).ShouldBeTrue();
        rules.IsRenewalDue(At(3502)).ShouldBeTrue();
    }

    /// <summary>
    /// The hub takes a token when it and the held one have run out by this machine's clock. The one that lasts longer stays, since the clock can be set
    /// back.
    /// </summary>
    [Fact]
    public void HandOverEnded_BothHaveRunOut_TheLongerOneStays()
    {
        HubTokenRules rules = new();
        HubToken longer = rules.TokenCame(Until("longer", 120), TimeSpan.FromSeconds(30), At(0));
        HubToken shorter = new HubToken(Until("shorter", 110));
        rules.Admit(Seat(rules), ref shorter, At(1), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Taken, At(121));

        rules.Held.ShouldBeSameAs(longer);
    }

    /// <summary>
    /// An opening is quicker than the renewal with the renewal's own token. The renewal is interested in that hand-over from the same step on, so a failure
    /// right after it is the renewal's too.
    /// </summary>
    [Fact]
    public void Admit_WithTheRenewalsToken_TheRenewalWaitsFromTheSameStep()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken token = Renew(rules, "two", 7200, at: 3600);

        rules.Admit(seats[0], ref token, At(3600), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        handOver.ShouldNotBeNull().BackgroundUntil.ShouldBe(TimeSpan.FromSeconds(3630));
    }

    /// <summary>An opening waits for the renewal's token too, and the hub refuses it. No connection has taken it, so the attempt has brought nothing.</summary>
    [Theory]
    [InlineData(3300)]
    [InlineData(3600)]
    public void HandOverEnded_RenewalsTokenIsRefusedAtAnOpening_BeginsThePause(double at)
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at);
        HubHandOver handOver = rules.TakeDue(At(at)).ShouldNotBeNull();
        rules.Admit(seats[0], ref renewed, At(at), out _).ShouldBe(HubAdmission.Join);

        rules.HandOverEnded(handOver, HubHandOverEnd.Refused, At(at + 1));

        rules.NextIn(At(at + 1)).ShouldBe(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// A renewal has begun and is not in a fetch yet, and an opening brings a token with three minutes left. The pause that this begins holds for the renewal
    /// too, and so does the time in which that token is handed over.
    /// </summary>
    [Fact]
    public void IsRenewalNeeded_ATokenWithLittleTimeHasCome_WaitsForThePause()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        rules.FetchBegins();

        rules.TokenCame(Until("two", 3780), TimeSpan.FromSeconds(3630), At(3600));

        rules.IsRenewalNeeded(At(3600)).ShouldBeFalse();
        rules.IsRenewalNeeded(At(3629)).ShouldBeFalse();
    }

    /// <summary>The old token has just run out, and nothing has looked since. An opening finds the renewed one, which is good, and needs no fetch.</summary>
    [Fact]
    public void GoodAt_OldOneHasJustRunOut_IsTheRenewedOne()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3590);
        rules.TakeDue(At(3590)).ShouldNotBeNull();
        rules.GoodAt(At(3599)).ShouldBe(old);

        rules.GoodAt(At(3600)).ShouldBe(renewed);
    }

    /// <summary>
    /// The same, and another fetch brings a token at that moment, which runs out sooner than the renewed one. Openings use it, since the hub has not taken the
    /// renewed one yet, and the attempt goes on.
    /// </summary>
    [Fact]
    public void TokenCame_OldOneHasJustRunOut_LeavesTheAttemptAlone()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3590);

        HubToken other = rules.TokenCame(Until("three", 5000), TimeSpan.FromSeconds(3630), At(3600));

        (rules.Held, rules.Attempt).ShouldBe((other, renewed));
    }

    /// <summary>A renewal has begun and is not in a fetch yet. By then an opening has brought a token, or nobody receives any more.</summary>
    [Fact]
    public void IsRenewalNeeded_SomethingHasComeInBetween_IsNot()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        rules.IsRenewalNeeded(At(3299)).ShouldBeFalse();
        rules.IsRenewalNeeded(At(3300)).ShouldBeTrue();
        rules.TokenCame(Until("two", 7200), TimeSpan.FromSeconds(3630), At(3600));
        rules.HandOverEnded(rules.TakeDue(At(3600)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3600));
        rules.IsRenewalNeeded(At(3600)).ShouldBeFalse();
        rules.IsRenewalNeeded(At(6900)).ShouldBeTrue();

        rules.RemoveReceiver(seats[0], At(6900));

        rules.IsRenewalNeeded(At(6900)).ShouldBeFalse();
    }

    /// <summary>An opening has chosen its token before that ran out. By now there is a good one, and it takes that.</summary>
    [Fact]
    public void Admit_ChosenTokenHasRunOut_TakesTheGoodOne()
    {
        (HubTokenRules rules, _, HubToken token) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3301));
        HubSeatState other = Seat(rules);

        rules.Admit(other, ref token, At(3600), out _).ShouldBe(HubAdmission.Begin);

        token.ShouldBe(renewed);
    }

    /// <summary>An opening waits for the renewal's token too, and leaves. The renewal still waits for it.</summary>
    [Fact]
    public void LeaveOpening_TheRenewalStillWaits_GivesNothingUp()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(seats[0], ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);

        rules.LeaveOpening(handOver, At(3302));

        handOver.IsGivenUp.ShouldBeFalse();
    }

    /// <summary>
    /// The hub took a renewed token on one connection, and on the other it was in vain. An opening hands it over there, and leaves when the repeat has just fallen
    /// due and nobody has looked. The repeat goes on with that hand-over.
    /// </summary>
    [Fact]
    public void LeaveOpening_TheRepeatHasJustFallenDue_GoesOnForTheRenewal()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3301));
        rules.HandOverEnded(rules.TakeDue(At(3301)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3302));
        rules.Admit(seats[1], ref renewed, At(3320), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);

        rules.LeaveOpening(handOver.ShouldNotBeNull(), At(3332));

        (handOver.IsGivenUp, handOver.BackgroundUntil).ShouldBe((false, TimeSpan.FromSeconds(3362)));
    }

    /// <summary>
    /// The same token was handed over on two connections, and the hub has refused it on one. The credential gives that text once more. It doesn't join the old
    /// hand-over, which can only fail or say yes to the old one, and goes out after it.
    /// </summary>
    [Fact]
    public void Admit_SameTextComesAgainAfterItsRefusal_WaitsForTheOldHandOver()
    {
        HubTokenRules rules = new();
        HubToken token = rules.TokenCame(Until("one", 3600), TimeSpan.FromSeconds(30), At(0));
        HubSeatState seat = Seat(rules);
        rules.Admit(seat, ref token, At(0), out HubHandOver? old).ShouldBe(HubAdmission.Begin);
        Refuse(rules, token, 1);
        HubToken again = new(Until("one", 3600));

        rules.Admit(seat, ref again, At(2), out _).ShouldBe(HubAdmission.WaitForAnother);

        rules.HandOverEnded(old.ShouldNotBeNull(), HubHandOverEnd.Failed, At(3));
        rules.Admit(seat, ref again, At(3), out _).ShouldBe(HubAdmission.Begin);
    }

    /// <summary>The hub refuses the candidate while an opening waits for it. So it is gone, before the other connection has tried it.</summary>
    [Fact]
    public void HandOverEnded_CandidateIsRefusedAtAnOpening_IsGone()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken old) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(seats[0], ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);

        rules.HandOverEnded(handOver, HubHandOverEnd.Refused, At(3302));

        (rules.Held, rules.Attempt, renewed.IsRefused).ShouldBe((old, null, true));
    }

    /// <summary>An opening has failed with this token. That holds the renewal's own hand-over back no more than an opening's.</summary>
    [Fact]
    public void HandOverEnded_FailedForAnOpeningAlone_DoesNotHoldTheRenewalBack()
    {
        (HubTokenRules rules, _, HubToken old) = Reading(connections: 1);
        HubSeatState late = Seat(rules);
        Take(rules, late, old, 3290);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Taken, At(3301));
        rules.Admit(late, ref renewed, At(3302), out HubHandOver? handOver).ShouldBe(HubAdmission.Begin);
        rules.HandOverEnded(handOver.ShouldNotBeNull(), HubHandOverEnd.Failed, At(3303));

        rules.AddReceiver(late, At(3304)).ShouldBeTrue();

        rules.TakeDue(At(3304)).ShouldNotBeNull().Seat.ShouldBeSameAs(late);
    }

    /// <summary>One connection doesn't take a token that is to be renewed anyway. It isn't handed over again: the next one comes.</summary>
    [Fact]
    public void TakeDue_InVainAndLittleTimeLeft_WaitsForTheNextToken()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 2);
        Renew(rules, "two", 3610, at: 3300);
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.HandOverEnded(first, HubHandOverEnd.Taken, At(3301));
        rules.HandOverEnded(second, HubHandOverEnd.Failed, At(3302));

        rules.TakeDue(At(3332)).ShouldBeNull();

        rules.IsRenewalDue(At(3332)).ShouldBeTrue();
    }

    /// <summary>
    /// A lack of memory can be what a step follows from. So all that is decided at the end of a fetch or of a hand-over, and all that ends reads, asks for
    /// none. The control: a new hand-over does.
    /// </summary>
    [Fact]
    public void AnyEnd_NeedsNoMemory()
    {
        long control = long.MaxValue;
        long needed = long.MaxValue;
        int ended = 0;
        // The runtime can take memory for itself on this thread, in the first turns and in any other. Each turn begins with new rules and takes the same steps, so the least counts.
        for (int turn = 0; turn < 50; turn++)
        {
            (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 3);
            Renew(rules, "two", 7200, at: 3300);
            HubRenewal renewal = new();
            long before = GC.GetAllocatedBytesForCurrentThread();
            HubHandOver? first = rules.TakeDue(At(3300));
            HubHandOver? second = rules.TakeDue(At(3300));
            HubHandOver? third = rules.TakeDue(At(3300));
            long between = GC.GetAllocatedBytesForCurrentThread();
            if (first is not null && second is not null && third is not null)
            {
                rules.HandOverEnded(first, HubHandOverEnd.Failed, At(3301));
                rules.HandOverEnded(second, HubHandOverEnd.Refused, At(3302));
                rules.Settle(At(3330));
                rules.NextIn(At(3330));
                rules.IsRenewalDue(At(3360));
                rules.RenewalBegins(renewal);
                rules.RenewalIsOver(renewal, At(3361));
                rules.RemoveReceiver(seats[0], At(3362));
                rules.EndSeat(seats[1], At(3363));
                rules.DropReceivers(At(3364));
                rules.Close();
                ended++;
            }
            needed = Math.Min(needed, GC.GetAllocatedBytesForCurrentThread() - between);
            control = Math.Min(control, between - before);
        }
        control.ShouldBeGreaterThan(0);
        (ended, needed).ShouldBe((50, 0));
    }

    /// <summary>More tokens are in vain on a connection than there is room for. The latest ones count, and what is remembered doesn't grow.</summary>
    [Fact]
    public void HandOverEnded_MoreInVainThanFit_ForgetsTheOldest()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        for (int i = 0; i <= HubSeatState.MostInVain; i++)
        {
            rules.TokenCame(Until($"next {i}", 9000 + i), TimeSpan.FromSeconds(3330), At(3300), isRenewal: true);
            rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3300));
        }

        seats[0].InVain.Count.ShouldBe(HubSeatState.MostInVain);
        (seats[0].InVain[0].Token.Token.Token, seats[0].InVain[^1].Token.Token.Token).ShouldBe(
            ("next 1", $"next {HubSeatState.MostInVain}")
        );
    }

    /// <summary>Memory was lacking, so every read ends. What an opening waits for goes on.</summary>
    [Fact]
    public void DropReceivers_WhileMuchIsUnderWay_LeavesOnlyWhatOpeningsWaitFor()
    {
        (HubTokenRules rules, _, _) = Reading(connections: 2);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver first = rules.TakeDue(At(3300)).ShouldNotBeNull();
        HubHandOver second = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(second.Seat, ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);

        rules.DropReceivers(At(3302));

        (first.IsGivenUp, second.IsGivenUp).ShouldBe((true, false));
        (rules.Receivers, rules.Attempt).ShouldBe((0, renewed));
        rules.LeaveOpening(second, At(3302));
        (second.IsGivenUp, rules.Attempt).ShouldBe((true, null));
        rules.AddReceiver(first.Seat, At(3303));
        (rules.Receivers, first.Seat.Receivers, second.Seat.Receivers).ShouldBe((1, 1, 0));
        // It was a lack of memory all along, so no pause has begun.
        rules.IsRenewalDue(At(3303)).ShouldBeTrue();
    }

    /// <summary>
    /// Memory was lacking, and an opening keeps the attempt. Then a receiver comes, and the attempt is the renewal's again. So it can fail, and then the pause
    /// begins.
    /// </summary>
    [Fact]
    public void AddReceiver_AnOpeningHadKeptTheAttempt_ItCanFailAgain()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(seats[0], ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);
        rules.DropReceivers(At(3302));
        rules.AddReceiver(seats[0], At(3303)).ShouldBeTrue();

        rules.HandOverEnded(handOver, HubHandOverEnd.Failed, At(3304));

        rules.Attempt.ShouldBeNull();
        (rules.IsRenewalDue(At(3333)), rules.IsRenewalDue(At(3334))).ShouldBe((false, true));
    }

    /// <summary>The same, and that receiver goes again before the opening does. The attempt was the renewal's in between, so it has failed.</summary>
    [Fact]
    public void RemoveReceiver_OneHadComeAfterTheLackOfMemory_TheAttemptHasFailed()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        HubToken renewed = Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();
        rules.Admit(seats[0], ref renewed, At(3301), out _).ShouldBe(HubAdmission.Join);
        rules.DropReceivers(At(3302));
        rules.AddReceiver(seats[0], At(3303)).ShouldBeTrue();
        rules.RemoveReceiver(seats[0], At(3304));
        rules.Attempt.ShouldBe(renewed);

        rules.LeaveOpening(handOver, At(3305));

        rules.AddReceiver(seats[0], At(3306)).ShouldBeTrue();
        (rules.IsRenewalDue(At(3334)), rules.IsRenewalDue(At(3335))).ShouldBe((false, true));
    }

    /// <summary>
    /// Memory is lacking while a renewal's fetch is under way, and all receivers go. If that fetch brings nothing, no pause begins. But if a receiver has come
    /// meanwhile, the fetch goes on for that one, and it fails like any other.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FetchIsOver_MemoryLackedMeanwhile_FailsOnlyIfAReceiverHasCome(bool hasCome)
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        rules.FetchBegins();
        rules.DropReceivers(At(3311));
        if (hasCome)
        {
            rules.AddReceiver(seats[0], At(3312)).ShouldBeTrue();
        }

        rules.FetchIsOver(At(3313));

        rules.AddReceiver(seats[0], At(3314)).ShouldBeTrue();
        rules.IsRenewalDue(At(3342)).ShouldBe(!hasCome);
        rules.IsRenewalDue(At(3343)).ShouldBeTrue();
    }

    /// <summary>A connection can live on for other hubs, and it keeps no token of a closed one: neither the last taken one nor those that were in vain.</summary>
    [Fact]
    public void Close_ATokenWasInVain_IsForgottenToo()
    {
        (HubTokenRules rules, HubSeatState[] seats, _) = Reading(connections: 1);
        Renew(rules, "two", 7200, at: 3300);
        rules.HandOverEnded(rules.TakeDue(At(3300)).ShouldNotBeNull(), HubHandOverEnd.Failed, At(3301));
        (seats[0].InVain.Count, seats[0].Taken is null).ShouldBe((1, false));

        rules.Close();

        (seats[0].InVain.Count, seats[0].Taken is null).ShouldBe((0, true));
    }

    [Fact]
    public void Close_WhileMuchIsUnderWay_NothingIsDueAnyMore()
    {
        (HubTokenRules rules, HubSeatState[] seats, HubToken token) = Reading(connections: 1);
        Renew(rules, "two", 7200, at: 3300);
        HubHandOver handOver = rules.TakeDue(At(3300)).ShouldNotBeNull();

        rules.Close();
        rules.NextIn(At(3301)).ShouldBeNull();
        rules.HandOverEnded(handOver, HubHandOverEnd.Taken, At(3301));
        rules.TokenCame(Until("three", 9000), TimeSpan.FromSeconds(3400), At(3301));
        rules.AddReceiver(seats[0], At(3301)).ShouldBeFalse();

        (handOver.IsGivenUp, rules.Held, rules.Attempt).ShouldBe((true, null, null));
        (rules.NextIn(At(9999)), rules.TakeDue(At(9999)), rules.IsRenewalDue(At(9999))).ShouldBe((null, null, false));
        rules.Admit(seats[0], ref token, At(3301), out _).ShouldBe(HubAdmission.IsOver);
    }
}
