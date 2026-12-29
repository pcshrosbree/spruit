using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>Which page of a listing comes next, and when a listing has no end (decision 0111, points 4 to 6).</summary>
public sealed class ListingStepsTests
{
    private static string MarkerOf(int page) => page.ToString(CultureInfo.InvariantCulture);

    [Fact]
    public void Step_AtTheBeginning_AsksForTheFirstPage()
    {
        ListingSteps steps = new();

        (steps.Step, steps.Marker).ShouldBe((ListingStep.AskForPage, null));
    }

    [Fact]
    public void PageIsOver_AnotherPageFollows_AsksForThatOne()
    {
        ListingSteps steps = new();

        steps.PageIsOver("a");

        (steps.Step, steps.Marker).ShouldBe((ListingStep.AskForPage, "a"));
    }

    [Fact]
    public void PageIsOver_ItIsTheLast_IsComplete()
    {
        ListingSteps steps = new();
        steps.PageIsOver("a");

        steps.PageIsOver(next: null);

        steps.Step.ShouldBe(ListingStep.Complete);
    }

    /// <summary>
    /// The pages lead to the one behind the first few, and round again from there. That is noticed for each length of the way in and of the circle, and
    /// before four times as many pages have come as there are.
    /// </summary>
    [Fact]
    public void PageIsOver_AnyCircle_IsNoticed() =>
        Gen.Select(Gen.Int[0, 200], Gen.Int[1, 200])
            .Sample(
                (wayIn, round) =>
                {
                    ListingSteps steps = new();
                    int pages = 0;
                    while (steps.Step is ListingStep.AskForPage && pages < 4 * (wayIn + round))
                    {
                        steps.PageIsOver(MarkerOf(pages < wayIn ? pages : wayIn + ((pages - wayIn) % round)));
                        pages++;
                    }
                    steps.Step.ShouldBe(ListingStep.Circle);
                    // Not before one marker has come twice.
                    pages.ShouldBeGreaterThan(wayIn + round);
                    pages.ShouldBeLessThan(4 * (wayIn + round));
                }
            );

    /// <summary>One circle of each short length, by name: which page shows it follows from the pages after which a marker is remembered.</summary>
    [Theory]
    [InlineData("a", 2)]
    [InlineData("ab", 4)]
    [InlineData("abc", 7)]
    [InlineData("abcd", 8)]
    [InlineData("abcde", 13)]
    public void PageIsOver_AShortCircle_IsNoticedAtThisPage(string round, int expected)
    {
        ListingSteps steps = new();
        int pages = 0;
        while (steps.Step is ListingStep.AskForPage && pages < 100)
        {
            steps.PageIsOver($"{round[pages % round.Length]}");
            pages++;
        }

        (steps.Step, pages).ShouldBe((ListingStep.Circle, expected));
    }

    /// <summary>Three pages lead round, far behind the first one. One marker is still remembered there.</summary>
    [Fact]
    public void PageIsOver_AShortCircleBehindALongWayIn_IsNoticed()
    {
        const int WayIn = 5000;
        ListingSteps steps = new();
        int pages = 0;
        while (steps.Step is ListingStep.AskForPage && pages < 4 * WayIn)
        {
            steps.PageIsOver(MarkerOf(pages < WayIn ? pages : WayIn + ((pages - WayIn) % 3)));
            pages++;
        }

        steps.Step.ShouldBe(ListingStep.Circle);
    }

    /// <summary>The page at a marker names that marker again. Nothing has to be remembered for that, so it is noticed at once.</summary>
    [Fact]
    public void PageIsOver_APageLeadsToItself_IsACircleAtOnce()
    {
        ListingSteps steps = new();
        foreach (string marker in new[] { "a", "b", "c" })
        {
            steps.PageIsOver(marker);
        }

        steps.PageIsOver("c");

        steps.Step.ShouldBe(ListingStep.Circle);
    }

    [Fact]
    public void PageIsOver_NoMarkerComesTwice_GoesOn()
    {
        ListingSteps steps = new();
        for (int page = 0; page < 100_000; page++)
        {
            steps.PageIsOver(MarkerOf(page));
        }

        steps.Step.ShouldBe(ListingStep.AskForPage);
    }

    /// <summary>A marker is storage's own word. Nobody says that small and capital letters are the same in it.</summary>
    [Fact]
    public void PageIsOver_MarkersDifferInALetterAlone_IsNoCircle()
    {
        ListingSteps steps = new();
        steps.PageIsOver("a");

        steps.PageIsOver("A");

        steps.Step.ShouldBe(ListingStep.AskForPage);
    }
}
