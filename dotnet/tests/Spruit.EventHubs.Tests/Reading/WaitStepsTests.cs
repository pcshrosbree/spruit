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

        steps.FoundNothing();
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
        steps.FoundNothing();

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
        steps.FoundNothing();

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
            steps.FoundNothing();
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
        steps.FoundNothing();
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

    /// <summary>A file can have come between the beginning of such a listing and the end of the silence.</summary>
    [Fact]
    public void Passed_TheSilenceEndsDuringAListing_ListsOnceMore()
    {
        WaitSteps steps = new(s_times with { Silence = Seconds(11) });
        steps.NothingNew();
        steps.FoundLater(At(5));
        steps.Passed(Seconds(10), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.List);

        steps.Passed(Seconds(3), isWaiting: true);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
        steps.Step.ShouldBe(WaitStep.Switch);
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

    /// <summary>A check and a listing take their time too.</summary>
    [Fact]
    public void Passed_BeforeAnEventIsRemembered_IsNoSilence()
    {
        WaitSteps steps = AtTheEnd();
        steps.Passed(Seconds(1_000), isWaiting: true);
        steps.FoundLater(At(5));

        steps.Step.ShouldBe(WaitStep.List);
        steps.NothingNew();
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
    public void FoundAnother_TheHubDisagrees_IsAskedAgainAfterTheIntervalAndTheSilenceRuns()
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundAnother();
        steps.Disagrees.ShouldBeTrue();

        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
        steps.Passed(Seconds(5), isWaiting: true);
        steps.Step.ShouldBe(WaitStep.Check);
        steps.FoundAnother();
        steps.Passed(Seconds(35), isWaiting: true);
        steps.NothingNew();

        steps.Step.ShouldBe(WaitStep.Switch);
    }

    /// <summary>As long as the hub disagrees, its numbers say nothing of the order.</summary>
    [Fact]
    public void FoundLater_WhileTheHubDisagrees_IsNotRemembered()
    {
        WaitSteps steps = AtTheEnd();
        steps.FoundAnother();

        steps.FoundLater(At(5));

        (steps.Remembered, steps.Disagrees).ShouldBe((null, true));
        WaitWithListings(steps, 2);
        ShouldWait(steps, 5);
    }
}
