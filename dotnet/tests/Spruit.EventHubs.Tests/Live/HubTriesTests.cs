using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>When a read may open the hub again, and when it is enough.</summary>
public sealed class HubTriesTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(5);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();

    private readonly StorageMemory _worked = new();

    private HubTries Tries(TimeSpan? limit) => new(_strategy, limit, _worked, _clock);

    /// <summary>Opens, and goes on as if the place was proven after this time.</summary>
    private void Open(HubTries tries, TimeSpan after)
    {
        tries.Next().ShouldBe(HubTryStep.Open);
        _clock.Advance(after);
        tries.StandStill();
    }

    /// <summary>Asked again, it is the same try. A wait has less left.</summary>
    [Fact]
    public void Next_AskedAgain_SaysTheSame()
    {
        _strategy.Wait = TimeSpan.FromSeconds(4);
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Wait);
        tries.ToWait.ShouldBe(TimeSpan.FromSeconds(4));
        _clock.Advance(TimeSpan.FromSeconds(3));
        tries.Next().ShouldBe(HubTryStep.Wait);
        tries.ToWait.ShouldBe(TimeSpan.FromSeconds(1));
        _clock.Advance(TimeSpan.FromSeconds(1));
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Next().ShouldBe(HubTryStep.Open);
        _strategy.Heard.ShouldBe(["may I, 0 failed"]);
    }

    [Fact]
    public void Failed_AfterwardsAnotherTryWorks_TheStrategyHearsOfEachOnce()
    {
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Failed(RetryFailure.Busy);
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.StandStill();
        tries.Answered();
        tries.End.ShouldBeNull();
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Failed", "may I, 1 failed: Busy", "Answered"]);
    }

    /// <summary>While the receiver is open and its place is proven, the time stands still. After a break before the repair, it goes on from there.</summary>
    [Fact]
    public void Left_WhileItStandsStill_StaysAndGoesOnAfterTheBreak()
    {
        HubTries tries = Tries(s_limit);
        Open(tries, TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromHours(1));
        tries.Left.ShouldBe(TimeSpan.FromMinutes(4));
        tries.Failed(RetryFailure.BrokenOff);
        _clock.Advance(TimeSpan.FromMinutes(1));
        tries.Left.ShouldBe(TimeSpan.FromMinutes(3));
        tries.Next().ShouldBe(HubTryStep.Open);
    }

    /// <summary>A link that breaks each time before the repair does not go on for ever.</summary>
    [Fact]
    public void Failed_AgainAndAgainBeforeTheRepair_EndsWhenTheTimeIsUp()
    {
        HubTries tries = Tries(s_limit);
        int opened = 0;
        while (tries.Next() is HubTryStep.Open)
        {
            opened++.ShouldBeLessThan(20);
            _clock.Advance(TimeSpan.FromSeconds(30));
            tries.StandStill();
            _clock.Advance(TimeSpan.FromSeconds(29));
            tries.Failed(RetryFailure.BrokenOff);
        }
        opened.ShouldBe(10);
        tries.End.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, s_limit, Tries: 10, RetryFailure.BrokenOff));
        // And so it stays.
        tries.Next().ShouldBe(HubTryStep.Over);
    }

    /// <summary>After a repair, the next break has the full time.</summary>
    [Fact]
    public void Answered_ThenABreak_BeginsAnew()
    {
        HubTries tries = Tries(s_limit);
        Open(tries, TimeSpan.FromMinutes(4));
        tries.Answered();
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Left.ShouldBe(s_limit);
        _strategy.Numbers.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public void Next_WithoutALimit_GoesOn()
    {
        HubTries tries = Tries(limit: null);
        for (int n = 0; n < 100; n++)
        {
            tries.Next().ShouldBe(HubTryStep.Open);
            _clock.Advance(TimeSpan.FromHours(1));
            tries.Failed(RetryFailure.NoAnswer);
        }
        tries.Left.ShouldBeNull();
        tries.End.ShouldBeNull();
    }

    /// <summary>Without a name or a token there is another try only once each has worked here (decision 0110, point 9).</summary>
    [Theory]
    [InlineData(nameof(RetryFailure.NoToken), false)]
    [InlineData(nameof(RetryFailure.NoToken), true)]
    [InlineData(nameof(RetryFailure.HostNotFound), false)]
    [InlineData(nameof(RetryFailure.HostNotFound), true)]
    public void Failed_ForWantOfANameOrAToken_IsTriedAgainOnlyIfItHasWorked(string failure, bool hasWorked)
    {
        RetryFailure why = Enum.Parse<RetryFailure>(failure);
        if (hasWorked)
        {
            // Another read of the same hub can have found it out.
            _worked.NameWasFound();
            _worked.TokenCame();
        }
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Failed(why);
        tries.Next().ShouldBe(hasWorked ? HubTryStep.Open : HubTryStep.Over);
        tries.End?.Reason.ShouldBe(RequestEndReason.Failed);
        (tries.End is null).ShouldBe(hasWorked);
    }

    [Fact]
    public void Next_TheStrategyGivesUp_IsOver()
    {
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Failed(RetryFailure.Unknown);
        _strategy.Wait = null;
        tries.Next().ShouldBe(HubTryStep.Over);
        tries.End.ShouldBe(new RequestEnd(RequestEndReason.GivenUp, TimeSpan.Zero, Tries: 1, RetryFailure.Unknown));
    }

    /// <summary>After a no there is a pause, and then the question comes again.</summary>
    [Fact]
    public void Next_TheStrategySaysNo_PausesAndAsksAgain()
    {
        _strategy.MayGo = false;
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Wait);
        tries.ToWait.ShouldBe(RequestSteps.PauseAfterNo);
        _strategy.MayGo = true;
        _clock.Advance(RequestSteps.PauseAfterNo);
        tries.Next().ShouldBe(HubTryStep.Open);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Abandoned", "may I, 0 failed"]);
    }

    /// <summary>The time is up during a try: the strategy hears that nothing is known of it.</summary>
    [Theory]
    [InlineData(false, nameof(RequestEndReason.TimeIsUp))]
    [InlineData(true, nameof(RequestEndReason.Cancelled))]
    public void Stop_DuringATry_TellsTheStrategyAndEnds(bool isCancelled, string reason)
    {
        HubTries tries = Tries(s_limit);
        tries.Next().ShouldBe(HubTryStep.Open);
        tries.Stop(isCancelled);
        tries.End.ShouldNotBeNull().Reason.ToString().ShouldBe(reason);
        tries.Next().ShouldBe(HubTryStep.Over);
        _strategy.Heard.ShouldBe(["may I, 0 failed", "Abandoned"]);
    }

    /// <summary>What the strategy throws ends the tries, also if it does so when it hears of a repair.</summary>
    [Theory]
    [InlineData("WaitBefore")]
    [InlineData("MaySend")]
    [InlineData("Ended")]
    public void Ask_TheStrategyThrows_EndsWithThat(string where)
    {
        _strategy.ThrowsIn = where;
        HubTries tries = Tries(s_limit);
        if (where is "Ended")
        {
            tries.Next().ShouldBe(HubTryStep.Open);
            tries.Answered();
        }
        tries.Next().ShouldBe(HubTryStep.Over);
        RequestEnd end = tries.End.ShouldNotBeNull();
        end.Reason.ShouldBe(RequestEndReason.StrategyThrew);
        end.Exception.ShouldBe(_strategy.Mistake);
    }
}
