using System.Diagnostics;

namespace Spruit.EventHubs.Storage;

/// <summary>What a listing needs next, or how it has ended.</summary>
internal enum ListingStep
{
    /// <summary>The page at <see cref="ListingSteps.Marker"/>.</summary>
    AskForPage,

    /// <summary>Nothing. All pages are there.</summary>
    Complete,

    /// <summary>It has failed: its pages lead round in a circle. Somebody has to act.</summary>
    Circle,
}

/// <summary>
/// Which page of a listing comes next, and when a listing has no end (ITEM-24, decision 0111). It is told what each page has brought, and
/// says what to do. It sends nothing and has no clock.
/// </summary>
internal sealed class ListingSteps
{
    /// <summary>
    /// One marker of an earlier page, with which each new one is compared. It is replaced after 1, 2, 4, 8 and so on pages. In a circle, one of
    /// them stays long enough for the way round to come back to it. So every circle is found in which a marker always leads to the same page, and no other
    /// marker has to be kept.
    /// </summary>
    private string? _remembered;
    private long _pages;
    private long _nextToRemember = 1;

    /// <summary>What to do now. After a failure or the end, it stays so.</summary>
    public ListingStep Step { get; private set; }

    /// <summary>Where the next page begins, in storage's own words. Null for the first page.</summary>
    public string? Marker { get; private set; }

    /// <summary>All entries of the page have been taken.</summary>
    /// <param name="next">Where the page says that the next one begins. Null if it is the last.</param>
    public void PageIsOver(string? next)
    {
        Debug.Assert(Step is ListingStep.AskForPage);
        // A page that leads to itself is the shortest circle.
        bool isCircle =
            next is not null
            && (
                string.Equals(next, Marker, StringComparison.Ordinal)
                || string.Equals(next, _remembered, StringComparison.Ordinal)
            );
        Marker = next;
        if (next is null)
        {
            Step = ListingStep.Complete;
        }
        else if (isCircle)
        {
            Step = ListingStep.Circle;
        }
        else if (++_pages == _nextToRemember)
        {
            _remembered = next;
            _nextToRemember *= 2;
        }
    }
}
