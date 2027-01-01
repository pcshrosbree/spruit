using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>What is due at the end of the files, step by step. Listings are 10 seconds apart, checks 25, and the files may be silent for 60.</summary>
public sealed class WaitStepsTests
{
    private static readonly WaitTimes s_times = new(Seconds(10), Seconds(25), Seconds(60));

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    private static EventPosition At(long number) => new(number, DateTimeOffset.UnixEpoch.AddSeconds(number));

    /// <summary>The files have run out, and a first listing has brought nothing.</summary>
    private static WaitSteps AtTheEnd()
    {
        WaitSteps steps = new(s_times);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);
        return steps;
    }

    private static WaitSteps AfterACheckThatFound(long later)
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundLater(At(later));
        return steps;
    }

    /// <summary>A check has found another event under the last one's number, and the hub names event 5, a later one.</summary>
    private static void DisagreeAhead(WaitSteps steps)
    {
        steps.FoundAnother();
        steps.Step.ShouldBe(WaitStep.Ask);
        steps.Answered(5);
    }

    private static void ShouldWait(WaitSteps steps, double seconds) =>
        (steps.Step, steps.Left).ShouldBe((WaitStep.Wait, Seconds(seconds)));

    /// <summary>The program waits, and lets a listing in between bring nothing.</summary>
    private static void WaitWithListings(WaitSteps steps, int listings)
    {
        for (int i = 0; i < listings; i++)
        {
            steps.Passed(Seconds(10), isWaiting: true);
            steps.Step.ShouldBe(WaitStep.List);
            steps.NothingNew();
        }
    }

    [Fact]
    public void NothingNew_AtTheEndOfTheFiles_IsFollowedByACheckAtOnce() => AtTheEnd().Remembered.ShouldBeNull();

    [Fact]
    public void FoundLater_AnEventIsRemembered_ListsAndNeverChecks()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        ShouldWait(steps, 10);
        // Longer than the time between two checks.
        WaitWithListings(steps, 4);
        ShouldWait(steps, 10);
    }

    /// <summary>The read has been live since the first of the two was found, and is back in the files. The lower one is due first (ITEM-18, "A lost place").</summary>
    [Theory]
    [InlineData(5, 7)]
    [InlineData(7, 5)]
    public void FoundLater_OneIsStillRemembered_KeepsTheLower(long first, long second)
    {
        WaitSteps steps = AfterACheckThatFound(first);
        steps.WentLive();

        steps.FoundLater(At(second));

        steps.Remembered.ShouldBe(At(5));
    }

    /// <summary>The search for an offset didn't ask for the files' last event. So what it met holds back no check, until a check has found a later event itself.</summary>
    [Fact]
    public void Met_InTheSearchForAnOffset_HoldsBackNoCheckUntilOneHasFoundALaterEvent()
    {
        WaitSteps steps = new(s_times);
        steps.Met(At(5));
        steps.NothingNew();
        (steps.Step, steps.Searched).ShouldBe((WaitStep.Check, At(5)));

        steps.FoundNothing(isAway: false);
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        (steps.Step, steps.Searched).ShouldBe((WaitStep.Check, At(5)));

        steps.FoundLater(At(5));
        steps.Step.ShouldBe(WaitStep.Wait);
    }

    /// <summary>The search met event 5, and a check found another one. Each of the two is forgotten by itself, once the read has come to it.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void Given_ACheckHasFoundAnotherEventThanTheSearch_ForgetsEachWhenItIsReached(long found)
    {
        WaitSteps steps = new(s_times);
        steps.Met(At(5));
        steps.NothingNew();
        steps.FoundLater(At(found));
        (steps.Searched, steps.Remembered).ShouldBe((At(5), At(found)));

        steps.Given(Math.Min(5, found));
        (steps.Searched, steps.Remembered).ShouldBe(found == 4 ? (At(5), null) : (null, At(6)));

        steps.Given(6);
        (steps.Searched, steps.Remembered).ShouldBe((null, null));
    }

    /// <summary>What the search met shows that the hub is ahead. So the silence of the files counts, also if no check ever gets an answer.</summary>
    [Fact]
    public void Passed_OnlyTheSearchHasMetALaterEvent_IsSilence()
    {
        WaitSteps steps = new(s_times with { Silence = Seconds(14) });
        steps.Met(At(5));
        steps.NothingNew();
        steps.FoundNothing(isAway: false);

        WaitWithListings(steps, 1);
        ShouldWait(steps, 4);
        steps.Passed(Seconds(4), isWaiting: true);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>A hub that disagrees doesn't order its events among those of the read, so what the search met there counts no longer.</summary>
    [Fact]
    public void FoundAnother_AfterTheSearchHasMetAnEvent_ForgetsIt()
    {
        WaitSteps steps = new(s_times);
        steps.Met(At(5));
        steps.NothingNew();

        steps.FoundAnother();

        steps.Searched.ShouldBeNull();
    }

    [Fact]
    public void FoundNothing_TheHubWasSilent_IsAskedAgainAfterTheInterval()
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundNothing(isAway: false);

        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
    }

    /// <summary>Nobody knows of a later event, so nothing says that Capture has stalled. The read waits for as long as the program does.</summary>
    [Fact]
    public void FoundNothing_AgainAndAgain_NeverGoesLive()
    {
        WaitSteps steps = AtTheEnd();

        for (int i = 0; i < 100; i++)
        {
            steps.FoundNothing(isAway: false);
            WaitWithListings(steps, 2);
            steps.Passed(Seconds(5), isWaiting: true);
            steps.Step.ShouldBe(WaitStep.Check);
        }
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public void Given_EventsOfANewFile_AreCheckedInTheHubOnceTheRememberedOneIsReached(long last, bool isStillAhead)
    {
        WaitSteps steps = AfterACheckThatFound(5);
        WaitWithListings(steps, 1);

        steps.Given(last);
        steps.RanOut();
        steps.NothingNew();

        steps.Remembered.ShouldBe(isStillAhead ? At(5) : null);
        // No interval runs after a check that has found something later.
        steps.Step.ShouldBe(isStillAhead ? WaitStep.Wait : WaitStep.Check);
    }

    /// <summary>The interval after a silent hub holds, also if a file has brought events since.</summary>
    [Fact]
    public void Given_AfterASilentHub_DoesNotShortenTheInterval()
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundNothing(isAway: false);
        steps.Passed(Seconds(7), isWaiting: true);

        steps.Given(9);
        steps.RanOut();
        steps.NothingNew();

        ShouldWait(steps, 10);
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();
        ShouldWait(steps, 8);
    }

    [Fact]
    public void Passed_TheSilenceIsOver_ListsOnceMoreAndGoesLive()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        WaitWithListings(steps, 5);
        steps.Passed(Seconds(10), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>The silence ends between two listings. It doesn't wait for the next one.</summary>
    [Fact]
    public void Passed_TheSilenceEndsBetweenTwoListings_ListsAtOnce()
    {
        WaitSteps steps = new(s_times with { Silence = Seconds(14) });
        steps.NothingNew();
        steps.FoundLater(At(5));

        WaitWithListings(steps, 1);
        ShouldWait(steps, 4);
        steps.Passed(Seconds(4), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>Storage that doesn't answer can't bring a file, so its time is no silence of the files (decision 0187, point 10).</summary>
    [Fact]
    public void Passed_DuringAListing_TheSilenceStandsStill()
    {
        WaitSteps steps = new(s_times with { Silence = Seconds(11) });
        steps.NothingNew();
        steps.FoundLater(At(5));
        steps.Passed(Seconds(10), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);

        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.NothingNew();

        ShouldWait(steps, 1);
        steps.Passed(Seconds(1), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>The same for a check of the hub. A second of the silence is left behind it, and its end cuts the rest behind the check short.</summary>
    [Fact]
    public void Passed_DuringACheck_TheSilenceStandsStill()
    {
        WaitSteps steps = new(s_times with { Silence = Seconds(26) });
        steps.NothingNew();
        DisagreeAhead(steps);
        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.FoundAnother();
        // The question belongs to the check.
        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.Answered(5);

        ShouldWait(steps, 1);
        steps.Passed(Seconds(1), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
    }

    /// <summary>Behind a check, the reader rests for the shorter of the two intervals. By then a listing and a check can both be due, and the listing goes first (decision 0187, point 9).</summary>
    [Fact]
    public void FoundNothing_BehindASlowCheck_RestsAndThenListsBeforeItChecksAgain()
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(4) });
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);
        steps.Passed(Seconds(1_000), isWaiting: true);

        steps.FoundNothing(isAway: false);

        ShouldWait(steps, 4);
        steps.Passed(Seconds(4), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);
    }

    /// <summary>That rest runs by the clock, also while the program asks for nothing.</summary>
    [Fact]
    public void Passed_TheProgramIsAwayBehindACheck_TheRestRunsAllTheSame()
    {
        WaitSteps steps = AtTheEnd();
        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.FoundNothing(isAway: false);

        steps.Passed(Seconds(10), isWaiting: false);

        steps.Step.ShouldBe(WaitStep.List);
    }

    /// <summary>Files that have come since run out: they are listed at once, and no rest from before holds that up.</summary>
    [Fact]
    public void RanOut_RightBehindACheck_ListsAtOnce()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        steps.RanOut();

        steps.Step.ShouldBe(WaitStep.List);
    }

    [Fact]
    public void Passed_TheProgramIsAway_IsNoSilence()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        steps.Passed(Seconds(1_000), isWaiting: false);
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();

        ShouldWait(steps, 10);
    }

    /// <summary>A check takes its time too. The next listing is due since long ago, and still waits behind it.</summary>
    [Fact]
    public void Passed_BeforeAnEventIsRemembered_IsNoSilence()
    {
        WaitSteps steps = AtTheEnd();
        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.FoundLater(At(5));

        ShouldWait(steps, 10);
        WaitWithListings(steps, 5);
        ShouldWait(steps, 10);
    }

    [Fact]
    public void RanOut_BehindAFileWithoutEvents_TheSilenceGoesOn()
    {
        WaitSteps steps = AfterACheckThatFound(5);
        WaitWithListings(steps, 5);

        steps.RanOut();
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    [Fact]
    public void Given_EventsBeforeTheRememberedOne_TheSilenceBeginsAnew()
    {
        WaitSteps steps = AfterACheckThatFound(5);
        WaitWithListings(steps, 5);

        steps.Given(4);
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 5);
        ShouldWait(steps, 10);
    }

    [Fact]
    public void Answered_TheHubDisagreesAndIsAhead_IsCheckedAgainAfterTheIntervalAndTheSilenceRuns()
    {
        WaitSteps steps = AtTheEnd();
        DisagreeAhead(steps);
        steps.Disagrees.ShouldBeTrue();

        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        steps.FoundAnother();
        // An answer that shows nothing takes back nothing.
        steps.Answered(later: null);
        steps.Passed(Seconds(35), isWaiting: true);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>Neither the disagreement alone nor an answer that names nothing later shows that Capture has stalled (decision 0187, point 12). So the read waits on, and the hub is asked behind each check.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Answered_TheHubDisagreesAndIsNotAhead_NeverSwitches(bool bringsAnother)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(10) });
        steps.NothingNew();
        steps.FoundAnother();
        for (int round = 0; round < 20; round++)
        {
            steps.Step.ShouldBe(WaitStep.Ask);
            steps.Answered(later: null);
            ShouldWait(steps, 10);
            WaitWithListings(steps, 1);
            steps.Step.ShouldBe(WaitStep.Check);
            if (bringsAnother)
            {
                steps.FoundAnother();
            }
            else
            {
                steps.FoundNothing(isAway: false);
            }
        }
    }

    /// <summary>
    /// The hub can't be reached. So nobody can tell a quiet partition from a stalled Capture, and after the silence time the read needs the hub (decision 0110, point 12). If a receiver was open, and the hub just had
    /// nothing, the read waits on.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FoundNothing_NoFileComesForTheSilenceTime_SwitchesOnlyIfTheHubIsAway(bool isAway)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) });
        steps.NothingNew();
        steps.FoundNothing(isAway);

        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(isAway ? WaitStep.Switch : WaitStep.Wait);
    }

    /// <summary>While the hub disagrees, it has shown 9, and then a lower number. It is still ahead once the files have come to the lower one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Given_TheHubHasShownALowerNumberSince_CountsUntilTheFilesHaveComeToTheHigherOne(bool byACheck)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) });
        steps.NothingNew();
        steps.FoundAnother();
        steps.Answered(9);
        if (byACheck)
        {
            steps.FoundLater(At(4));
        }
        else
        {
            steps.Answered(4);
        }
        steps.Given(4);
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>The hub was away, and then it was there. No other check follows that could say so. The files are quiet after that, and nobody knows of a later event.</summary>
    [Theory]
    [InlineData("another event")]
    [InlineData("a later event, and the files have come to it")]
    [InlineData("live")]
    public void Passed_TheHubWasAwayAndIsBack_TheSilenceDoesNotCount(string then)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) });
        steps.NothingNew();
        if (then is "a later event, and the files have come to it")
        {
            steps.FoundAnother();
            steps.Answered(null);
        }
        steps.FoundNothing(isAway: true);
        switch (then)
        {
            case "another event":
                steps.FoundAnother();
                steps.Answered(null);
                break;
            case "live":
                steps.WentLive();
                break;
            default:
                steps.Answered(null);
                steps.FoundLater(At(5));
                steps.Given(5);
                break;
        }
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(WaitStep.Wait);
    }

    /// <summary>The hub was away, and a later check has reached it. From then on, only what the hub shows counts.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("another event")]
    [InlineData("live")]
    public void FoundNothing_TheHubIsBackAfterThat_NoLongerCountsTheSilence(string then)
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundNothing(isAway: true);
        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        switch (then)
        {
            case "nothing":
                steps.FoundNothing(isAway: false);
                break;
            case "another event":
                steps.FoundAnother();
                steps.Answered(later: null);
                break;
            default:
                steps.WentLive();
                steps.RanOut();
                steps.NothingNew();
                break;
        }

        for (int second = 0; second < 200; second++)
        {
            steps.Passed(Seconds(1), isWaiting: true);
            if (steps.Step is WaitStep.List)
            {
                steps.NothingNew();
            }
            if (steps.Step is WaitStep.Check)
            {
                steps.FoundNothing(isAway: false);
            }
            if (steps.Step is WaitStep.Ask)
            {
                steps.Answered(later: null);
            }
            steps.Step.ShouldBe(WaitStep.Wait, $"after {second} seconds");
        }
    }

    /// <summary>The files have come as far as the hub's newest event, or not yet. Only then the hub is no longer known to be ahead.</summary>
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void Given_TheHubDisagreedAndWasAhead_CountsUntilTheFilesHaveComeThatFar(long last, bool switches)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) });
        steps.NothingNew();
        DisagreeAhead(steps);
        steps.Passed(Seconds(10), isWaiting: true);

        steps.Given(last);
        steps.RanOut();
        steps.NothingNew();
        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(switches ? WaitStep.Switch : WaitStep.Wait);
    }

    /// <summary>The read has been live since. So nothing of the disagreement is left: neither a question that was due, nor how far the hub went.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WentLive_TheHubHadDisagreed_ForgetsItAll(bool wasAnswered)
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundAnother();
        if (wasAnswered)
        {
            steps.Answered(5);
        }

        steps.WentLive();
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        steps.FoundNothing(isAway: false);
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.FoundNothing(isAway: false);
        WaitWithListings(steps, 1);
        steps.Step.ShouldBe(WaitStep.Wait);
    }

    /// <summary>As long as the hub disagrees, its numbers say nothing of the order.</summary>
    [Fact]
    public void FoundLater_WhileTheHubDisagrees_IsNotRemembered()
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundAnother();
        steps.Answered(later: null);
        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        steps.FoundLater(At(5));

        (steps.Remembered, steps.Disagrees).ShouldBe((null, true));
        ShouldWait(steps, 10);
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();
        ShouldWait(steps, 5);
        // The event isn't remembered, but the hub is ahead. So the silence runs.
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        steps.FoundLater(At(5));
        steps.Passed(Seconds(35), isWaiting: true);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>Two switches have been given up for a file, and each had brought an event. Both stand beside what the check has found, and each is forgotten once the read has come to it.</summary>
    [Fact]
    public void BroughtLater_TwoSwitchesHaveBroughtOne_KeepsBothBesideTheCheck()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        steps.BroughtLater(At(7));
        steps.BroughtLater(At(9));

        (steps.Remembered, steps.Brought.Lowest, steps.Brought.Highest).ShouldBe((At(5), At(7), At(9)));
        steps.Heard(8);
        steps.Brought.Lowest.ShouldBe(At(9));
        steps.Heard(9);
        steps.Brought.Lowest.ShouldBeNull();
    }

    /// <summary>The hub was opened at the last event and gave a later one. So it no longer has the last one: no check is made, and the silence runs.</summary>
    [Fact]
    public void BroughtLater_TheReadIsAtTheEndAgain_ChecksNothingAndCountsTheSilence()
    {
        WaitSteps steps = new(s_times);
        steps.BroughtLater(At(7));

        steps.NothingNew();

        ShouldWait(steps, 10);
        WaitWithListings(steps, 5);
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>A disagreement forgets it, and as long as that lasts, nothing is remembered.</summary>
    [Fact]
    public void FoundAnother_ASwitchHasBroughtOne_ForgetsItAndRemembersNoOther()
    {
        WaitSteps steps = AtTheEnd();
        steps.BroughtLater(At(7));

        steps.FoundAnother();
        steps.Brought.Lowest.ShouldBeNull();
        steps.BroughtLater(At(8));

        steps.Brought.Lowest.ShouldBeNull();
    }
}
