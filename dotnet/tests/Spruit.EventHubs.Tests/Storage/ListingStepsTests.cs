using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>Which page of a listing comes next, and when a listing goes back (decisions 0111 and 0135).</summary>
public sealed class ListingStepsTests
{
    /// <summary>So many pages decision 0135 names. It isn't taken from the product, so that a test fails if that has another number.</summary>
    private const int EarlyPages = 100_000;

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

    /// <summary>Goes through pages that name these markers, up to the first one at which the listing no longer asks for a page.</summary>
    /// <returns>How many pages that took.</returns>
    private static int GoThrough(ListingSteps steps, IEnumerable<string> markers)
    {
        int pages = 0;
        foreach (string marker in markers)
        {
            steps.PageIsOver(marker);
            pages++;
            if (steps.Step is not ListingStep.AskForPage)
            {
                break;
            }
        }
        return pages;
    }

    private static IEnumerable<string> Markers(int from, int count) => Enumerable.Range(from, count).Select(MarkerOf);

    /// <summary>
    /// A marker comes again. At the next page, the listing could end, as if it were whole. So the page that names it has to show the fault already, wherever the marker was,
    /// and not a page before that.
    /// </summary>
    [Fact]
    public void PageIsOver_AMarkerComesAgain_IsNoticedAtThatPage() =>
        Gen.Select(Gen.Int[1, 400], Gen.Int[0, 399])
            .Where((count, again) => again < count)
            .Sample(
                (count, again) =>
                {
                    ListingSteps steps = new();

                    GoThrough(steps, Markers(0, count)).ShouldBe(count);
                    steps.Step.ShouldBe(ListingStep.AskForPage);
                    steps.PageIsOver(MarkerOf(again));

                    steps.Step.ShouldBe(ListingStep.Circle);
                }
            );

    /// <summary>The example of decision 0135. The second page is there again, and says now that it is the last.</summary>
    [Fact]
    public void PageIsOver_TheListGoesBackAndWouldThenEnd_IsNoticed()
    {
        ListingSteps steps = new();

        int pages = GoThrough(steps, ["a", "b", "c", "d", "e", "b"]);

        (steps.Step, pages).ShouldBe((ListingStep.Circle, 6));
    }

    /// <summary>Behind the first 100,000 pages, each marker is still compared with those of the first ones.</summary>
    [Theory]
    [InlineData(0, 50_000)]
    [InlineData(10, 99_999)]
    [InlineData(10, 0)]
    public void PageIsOver_ALaterPageGoesBackToAnEarlyOne_IsNoticed(int laterPages, int again)
    {
        ListingSteps steps = new();
        int count = EarlyPages + laterPages;
        GoThrough(steps, Markers(0, count)).ShouldBe(count);

        steps.PageIsOver(MarkerOf(again));

        steps.Step.ShouldBe(ListingStep.Circle);
    }

    /// <summary>
    /// Among the later pages, a circle that stays the same is found, whatever its length and wherever it begins. That takes less than four times as many pages as there are.
    /// </summary>
    [Fact]
    public void PageIsOver_ACircleBehindTheEarlyPages_IsNoticed()
    {
        foreach ((int wayIn, int round) in new[] { (0, 2), (0, 5), (3, 1), (3, 4), (200, 3), (200, 150) })
        {
            ListingSteps steps = new();
            int first = EarlyPages;
            GoThrough(steps, Markers(0, first));
            int most = 4 * (wayIn + round);

            int pages = GoThrough(
                steps,
                Enumerable
                    .Range(0, most)
                    .Select(page => MarkerOf(first + (page < wayIn ? page : wayIn + ((page - wayIn) % round))))
            );

            steps.Step.ShouldBe(ListingStep.Circle, $"{wayIn} {round}");
            pages.ShouldBeInRange(wayIn + round + 1, most);
        }
    }

    /// <summary>
    /// What the decision gives up: a later page is there again, and storage gives another answer for it. The first row is its example. In the second, the first later page comes
    /// again, so it shows a bound that is one page too great.
    /// </summary>
    [Theory]
    [InlineData("a", "b", "c", "d", "b")]
    [InlineData("a", "b", "a")]
    public void PageIsOver_ALaterMarkerComesAgainAndTheListEnds_IsNotNoticed(params string[] later)
    {
        ListingSteps steps = new();
        GoThrough(steps, Markers(0, EarlyPages));

        GoThrough(steps, later).ShouldBe(later.Length);
        steps.Step.ShouldBe(ListingStep.AskForPage);
        steps.PageIsOver(next: null);

        steps.Step.ShouldBe(ListingStep.Complete);
    }

    /// <summary>Whoever knows the fingerprints of one listing knows none of another.</summary>
    [Fact]
    public void FingerprintOf_AnotherListing_IsAnother()
    {
        ListingSteps one = new();

        one.FingerprintOf("a").ShouldBe(one.FingerprintOf("a"));
        new ListingSteps().FingerprintOf("a").ShouldNotBe(one.FingerprintOf("a"));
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

    /// <summary>The third of the later pages leaves nothing behind: "b" is still the marker that is kept. So only the page's own marker can show it at once.</summary>
    [Fact]
    public void PageIsOver_ALaterPageLeadsToItself_IsACircleAtOnce()
    {
        ListingSteps steps = new();
        GoThrough(steps, Markers(0, EarlyPages));
        GoThrough(steps, ["a", "b", "c"]).ShouldBe(3);
        steps.Step.ShouldBe(ListingStep.AskForPage);

        steps.PageIsOver("c");

        steps.Step.ShouldBe(ListingStep.Circle);
    }

    [Fact]
    public void PageIsOver_NoMarkerComesTwice_GoesOn()
    {
        ListingSteps steps = new();
        int count = EarlyPages * 2;

        GoThrough(steps, Markers(0, count)).ShouldBe(count);

        steps.Step.ShouldBe(ListingStep.AskForPage);
    }

    /// <summary>A marker is storage's own word. Nobody says that small and capital letters are the same in it, or that it has only letters of ASCII.</summary>
    [Theory]
    [InlineData("a", "A")]
    [InlineData("\u00E4", "\u00F6")]
    public void PageIsOver_MarkersDifferInALetterAlone_IsNoCircle(string one, string other)
    {
        ListingSteps steps = new();
        steps.PageIsOver(one);

        steps.PageIsOver(other);

        steps.Step.ShouldBe(ListingStep.AskForPage);
    }
}
