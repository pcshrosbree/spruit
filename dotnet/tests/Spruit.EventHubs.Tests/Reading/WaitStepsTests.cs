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

    private static KnownEvent At(long number) => new(number, DateTimeOffset.UnixEpoch.AddSeconds(number));

    /// <summary>The files have run out, and a first listing has brought nothing.</summary>
    private static WaitSteps AtTheEnd(RememberedEvents? remembered = null)
    {
        WaitSteps steps = new(s_times, remembered ?? new RememberedEvents());
        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);
        return steps;
    }

    private static WaitSteps AfterACheckThatFound(long later, RememberedEvents? remembered = null)
    {
        WaitSteps steps = AtTheEnd(remembered);
        steps.FoundLater(At(later));
        return steps;
    }

    /// <summary>A check has found another event under the last one's number, and the hub names event 5, a later one.</summary>
    private static void DisagreeAhead(WaitSteps steps)
    {
        steps.FoundAnother();
        steps.Step.ShouldBe(WaitStep.Ask);
        steps.Answered(Named(5));
    }

    private static KnownEvents Named(params long[] numbers) =>
        numbers.Aggregate(default(KnownEvents), static (all, one) => all.With(At(one)));

    /// <summary>A check finds nothing, and neither does the question behind it.</summary>
    private static void FindNothing(WaitSteps steps)
    {
        steps.FoundNothing(isAway: false);
        steps.Step.ShouldBe(WaitStep.Ask);
        steps.Answered(default);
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
    public void NothingNew_AtTheEndOfTheFiles_IsFollowedByACheckAtOnce() => AtTheEnd().Step.ShouldBe(WaitStep.Check);

    [Fact]
    public void FoundLater_AnEventIsRemembered_ListsAndNeverChecks()
    {
        WaitSteps steps = AfterACheckThatFound(5);

        ShouldWait(steps, 10);
        // Longer than the time between two checks.
        WaitWithListings(steps, 4);
        ShouldWait(steps, 10);
    }

    /// <summary>At the start, nobody asked the hub for the files' last event. So what it has shown there, or only named, holds back no check, until a check has found a later event itself.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingNew_TheHubHasShownALaterEvent_HoldsBackNoCheckUntilOneHasFoundIt(bool isNamed)
    {
        RememberedEvents remembered = new();
        WaitSteps steps = new(s_times, remembered);
        Show(remembered, isNamed);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);

        FindNothing(steps);
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        steps.FoundLater(At(5));
        steps.Step.ShouldBe(WaitStep.Wait);
    }

    private static void Show(RememberedEvents remembered, bool isNamed)
    {
        if (isNamed)
        {
            remembered.Named(default(KnownEvents).With(At(5)));
        }
        else
        {
            remembered.Saw(At(5));
        }
    }

    /// <summary>What the hub has shown or named shows that it is ahead. So the silence of the files counts, also if no check ever gets an answer. An event of the files says nothing of the hub.</summary>
    [Theory]
    [InlineData("shown", true)]
    [InlineData("named", true)]
    [InlineData("in the files", false)]
    public void Passed_OnlyOneLaterEventIsKnown_IsSilenceIfTheHubHasIt(string how, bool switches)
    {
        RememberedEvents remembered = new();
        WaitSteps steps = new(s_times with { Silence = Seconds(14) }, remembered);
        if (how is "in the files")
        {
            remembered.InFiles(At(5));
        }
        else
        {
            Show(remembered, how is "named");
        }
        steps.NothingNew();
        FindNothing(steps);

        WaitWithListings(steps, 1);
        ShouldWait(steps, switches ? 4 : 10);
        steps.Passed(Seconds(4), isWaiting: true);
        if (switches)
        {
            steps.NothingNew();
        }

        steps.Step.ShouldBe(switches ? WaitStep.Switch : WaitStep.Wait);
    }

    /// <summary>A hub that disagrees doesn't order its events among those of the read, so what it has shown counts no longer. What the files have shown does.</summary>
    [Fact]
    public void FoundAnother_EventsAreRemembered_ForgetsThoseOfTheHub()
    {
        RememberedEvents remembered = new();
        WaitSteps steps = new(s_times, remembered);
        remembered.Saw(At(5));
        steps.BroughtLater(At(6));
        remembered.InFiles(At(9));
        steps.NothingNew();

        steps.FoundAnother();
        // Nothing of the hub is remembered as long as it disagrees.
        steps.BroughtLater(At(7));

        remembered.IsHubAhead.ShouldBeFalse();
        remembered.IsDueBefore(new EventPosition(8, DateTimeOffset.UnixEpoch)).ShouldBeFalse();
        remembered.IsDueBefore(new EventPosition(10, DateTimeOffset.UnixEpoch)).ShouldBeTrue();
    }

    [Fact]
    public void FoundNothing_TheHubWasSilent_IsAskedAgainAfterTheInterval()
    {
        WaitSteps steps = AtTheEnd();
        FindNothing(steps);

        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
    }

    /// <summary>The check has brought nothing, and the hub names two later events then. So it is ahead: both are remembered, no check is held back, and the silence of the files counts (decision 0192, point 4).</summary>
    [Fact]
    public void Answered_TheHubNamesLaterEvents_IsAheadAndIsCheckedAgain()
    {
        RememberedEvents remembered = new();
        WaitSteps steps = AtTheEnd(remembered);
        steps.FoundNothing(isAway: false);
        remembered.IsHubAhead.ShouldBeFalse();

        steps.Answered(Named(5, 7));

        remembered.IsHubAhead.ShouldBeTrue();
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        // An answer that shows nothing takes back nothing.
        FindNothing(steps);
        steps.Passed(Seconds(35), isWaiting: true);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
        remembered.IsDueBefore(new EventPosition(6, DateTimeOffset.UnixEpoch)).ShouldBeTrue("5 is known");
        remembered.Heard(6);
        remembered.IsDueBefore(new EventPosition(8, DateTimeOffset.UnixEpoch)).ShouldBeTrue("7 is known");
    }

    /// <summary>The check interval and the rest behind the check begin once the question is over, and its time is no silence of the files (decision 0192, point 6).</summary>
    [Fact]
    public void Passed_DuringTheQuestion_NothingElseIsDueAndTheSilenceStandsStill()
    {
        RememberedEvents remembered = new();
        remembered.Saw(At(5));
        WaitSteps steps = new(s_times with { Silence = Seconds(26) }, remembered);
        steps.NothingNew();
        steps.FoundNothing(isAway: false);

        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Ask);
        steps.Answered(default);

        ShouldWait(steps, 10);
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        FindNothing(steps);
        ShouldWait(steps, 1);
    }

    /// <summary>Nobody knows of a later event, so nothing says that Capture has stalled. The read waits for as long as the program does.</summary>
    [Fact]
    public void FoundNothing_AgainAndAgain_NeverGoesLive()
    {
        WaitSteps steps = AtTheEnd();

        for (int i = 0; i < 100; i++)
        {
            FindNothing(steps);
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
        RememberedEvents remembered = new();
        WaitSteps steps = AfterACheckThatFound(5, remembered);
        WaitWithListings(steps, 1);

        remembered.Heard(last);
        steps.Given(last);
        steps.RanOut();
        steps.NothingNew();

        remembered.IsHubAhead.ShouldBe(isStillAhead);
        // No interval runs after a check that has found something later.
        steps.Step.ShouldBe(isStillAhead ? WaitStep.Wait : WaitStep.Check);
    }

    /// <summary>The interval after a silent hub holds, also if a file has brought events since.</summary>
    [Fact]
    public void Given_AfterASilentHub_DoesNotShortenTheInterval()
    {
        WaitSteps steps = AtTheEnd();
        FindNothing(steps);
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
        WaitSteps steps = new(s_times with { Silence = Seconds(14) }, new RememberedEvents());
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
        WaitSteps steps = new(s_times with { Silence = Seconds(11) }, new RememberedEvents());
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
        WaitSteps steps = new(s_times with { Silence = Seconds(26) }, new RememberedEvents());
        steps.NothingNew();
        DisagreeAhead(steps);
        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.FoundAnother();
        // The question belongs to the check.
        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.Answered(Named(5));

        ShouldWait(steps, 1);
        steps.Passed(Seconds(1), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);
    }

    /// <summary>Behind a check, the reader rests for the shorter of the two intervals. By then a listing and a check can both be due, and the listing goes first (decision 0187, point 9).</summary>
    [Fact]
    public void FoundNothing_BehindASlowCheck_RestsAndThenListsBeforeItChecksAgain()
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(4) }, new RememberedEvents());
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Check);
        steps.Passed(Seconds(1_000), isWaiting: true);

        FindNothing(steps);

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
        FindNothing(steps);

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
        steps.Answered(default);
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
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(10) }, new RememberedEvents());
        steps.NothingNew();
        steps.FoundAnother();
        for (int round = 0; round < 20; round++)
        {
            steps.Step.ShouldBe(WaitStep.Ask);
            steps.Answered(default);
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
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) }, new RememberedEvents());
        steps.NothingNew();
        steps.FoundNothing(isAway);
        steps.Step.ShouldBe(isAway ? WaitStep.Wait : WaitStep.Ask, "nobody can answer if the hub is away");
        if (!isAway)
        {
            steps.Answered(default);
        }

        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(isAway ? WaitStep.Switch : WaitStep.Wait);
    }

    /// <summary>While the hub disagrees, it has shown 9, and then a lower number. It is still ahead once the files have come to the lower one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Given_TheHubHasShownALowerNumberSince_CountsUntilTheFilesHaveComeToTheHigherOne(bool byACheck)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) }, new RememberedEvents());
        steps.NothingNew();
        steps.FoundAnother();
        steps.Answered(Named(9));
        if (byACheck)
        {
            steps.FoundLater(At(4));
        }
        else
        {
            steps.Answered(Named(4));
        }
        steps.Given(4);
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 6);

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>The hub has named 5 and a check has brought 9 before it disagrees. Both events are forgotten, but the hub stays ahead until the files have come to 9 (decision 0192, point 4).</summary>
    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void FoundAnother_TheHubWasAheadBefore_CountsUntilTheFilesHaveComeThatFar(long last, bool switches)
    {
        RememberedEvents remembered = new();
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) }, remembered);
        steps.NothingNew();
        remembered.Named(Named(5));
        steps.FoundLater(At(9));

        steps.FoundAnother();

        remembered.IsHubAhead.ShouldBeFalse();
        steps.Answered(default);
        steps.Given(last);
        steps.RanOut();
        steps.NothingNew();
        WaitWithListings(steps, 6);
        steps.Step.ShouldBe(switches ? WaitStep.Switch : WaitStep.Wait);
    }

    /// <summary>The hub disagreed, and then it can't be reached. So nobody could answer, and no question follows. A check that brings nothing while a receiver is open has one (decision 0192, points 1 and 2).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FoundNothing_TheHubDisagreed_AsksOnlyIfItIsThere(bool isAway)
    {
        WaitSteps steps = AtTheEnd();
        DisagreeAhead(steps);

        steps.FoundNothing(isAway);

        (steps.Disagrees, steps.Step).ShouldBe((true, isAway ? WaitStep.Wait : WaitStep.Ask));
    }

    /// <summary>The hub was away, and then it was there. No other check follows that could say so. The files are quiet after that, and nobody knows of a later event.</summary>
    [Theory]
    [InlineData("another event")]
    [InlineData("a later event, and the files have come to it")]
    [InlineData("live")]
    public void Passed_TheHubWasAwayAndIsBack_TheSilenceDoesNotCount(string then)
    {
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) }, new RememberedEvents());
        steps.NothingNew();
        if (then is "a later event, and the files have come to it")
        {
            steps.FoundAnother();
            steps.Answered(default);
        }
        steps.FoundNothing(isAway: true);
        switch (then)
        {
            case "another event":
                steps.FoundAnother();
                steps.Answered(default);
                break;
            case "live":
                steps.WentLive();
                break;
            default:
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
                FindNothing(steps);
                break;
            case "another event":
                steps.FoundAnother();
                steps.Answered(default);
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
                steps.Answered(default);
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
        WaitSteps steps = new(s_times with { BetweenChecks = Seconds(1_000) }, new RememberedEvents());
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
            steps.Answered(Named(5));
        }

        steps.WentLive();
        steps.RanOut();
        steps.NothingNew();

        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        FindNothing(steps);
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        FindNothing(steps);
        WaitWithListings(steps, 1);
        steps.Step.ShouldBe(WaitStep.Wait);
    }

    /// <summary>As long as the hub disagrees, its numbers say nothing of the order.</summary>
    [Fact]
    public void FoundLater_WhileTheHubDisagrees_IsNotRemembered()
    {
        RememberedEvents remembered = new();
        WaitSteps steps = AtTheEnd(remembered);
        steps.FoundAnother();
        steps.Answered(default);
        WaitWithListings(steps, 2);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);

        steps.FoundLater(At(5));

        (remembered.IsHubAhead, steps.Disagrees).ShouldBe((false, true));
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

    /// <summary>The hub was opened at the last event and gave a later one. So it no longer has the last one: no check is made, and the silence runs.</summary>
    [Fact]
    public void BroughtLater_TheReadIsAtTheEndAgain_ChecksNothingAndCountsTheSilence()
    {
        WaitSteps steps = new(s_times, new RememberedEvents());
        steps.BroughtLater(At(7));

        steps.NothingNew();

        ShouldWait(steps, 10);
        WaitWithListings(steps, 5);
        steps.Passed(Seconds(10), isWaiting: true);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
    }
}
