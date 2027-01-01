using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What the hub's answers have named, until the read takes it over (decision 0191, points 1 and 4).</summary>
public sealed class NamedInboxTests
{
    private static void Hear(NamedInbox inbox, long oldest, long newest, long? past) =>
        inbox.Hear(new PartitionRange(oldest, newest, "0", DateTimeOffset.UnixEpoch), past);

    private static void ShouldKnow(KnownEvents taken, long? lowest, long? highest)
    {
        (taken.Lowest?.Number).ShouldBe(lowest);
        (taken.Highest?.Number).ShouldBe(highest);
    }

    /// <summary>The read has come to 8 when the third answer is there. So 5 takes no place any more, and 14 doesn't push out the 9.</summary>
    [Fact]
    public void Hear_TheReadHasGonePastAnEarlierOne_KeepsTheLowestBehindThat()
    {
        NamedInbox inbox = new(past: 4, hasReference: true);
        Hear(inbox, 5, 9, past: 4);
        Hear(inbox, 8, 14, past: 4);
        Hear(inbox, 13, 15, past: 8);

        KnownEvents taken = inbox.Take(last: 8, keepsLast: true);

        (taken.Lowest?.Number).ShouldBe(9);
        (taken.Highest?.Number).ShouldBe(14);
    }

    /// <summary>Both answers came before the read came to 8. Once it has, 5 takes no place, and 14 doesn't push out the 9.</summary>
    [Fact]
    public void Take_TheReadHasComeFurtherThanWithTheAnswers_KeepsTheLowestBehindThat()
    {
        NamedInbox inbox = new(past: 4, hasReference: true);
        Hear(inbox, 5, 9, past: 4);
        Hear(inbox, 8, 14, past: 4);

        KnownEvents taken = inbox.Take(last: 8, keepsLast: false);

        (taken.Lowest?.Number).ShouldBe(9);
        (taken.Highest?.Number).ShouldBe(14);
    }

    /// <summary>The last answer has settled a jump, and stays. Of the earlier one, only what is still to come counts.</summary>
    [Fact]
    public void Take_TheLastAnswerStays_LeavesOutWhatHasComeOfTheEarlierOne()
    {
        NamedInbox inbox = new(past: 4, hasReference: true);
        Hear(inbox, 5, 9, past: 4);
        Hear(inbox, 6, 14, past: 4);

        KnownEvents taken = inbox.Take(last: 5, keepsLast: true);

        (taken.Lowest?.Number).ShouldBe(9);
        (taken.Highest?.Number).ShouldBe(9);
    }

    /// <summary>The stream's first event isn't known while the answers come. It is 6, and neither that nor a name in front of it has pushed out the 8.</summary>
    [Fact]
    public void Take_TheFirstEventIsKnownOnlyNow_KeepsTheLowestBehindThat()
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        Hear(inbox, 1, 8, past: null);
        Hear(inbox, 1, 6, past: null);
        Hear(inbox, 1, 20, past: null);

        ShouldKnow(inbox.Take(last: 6, keepsLast: false), 8, 20);
    }

    /// <summary>At a start at 5, a name in front of that takes no place, and the one at 5 does.</summary>
    [Theory]
    [InlineData(4, 8)]
    [InlineData(5, 5)]
    public void Take_NothingBeginsInFrontOfTheStart_LeavesThatOut(long oldest, long lowest)
    {
        NamedInbox inbox = new(past: 4, hasReference: false);
        Hear(inbox, oldest, 8, past: null);

        ShouldKnow(inbox.Take(last: null, keepsLast: false), lowest, 8);
    }

    /// <summary>
    /// Seventeen names before the first event is known: 10, and 20 to 35. The lowest but one goes, whether it came as the last one or before, and the lowest and the highest stay.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Take_MoreNamesThanAreKept_TheLowestButOneIsForgotten(bool falls)
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        foreach (int place in Enumerable.Range(0, NamedInbox.MostAtStart))
        {
            Hear(inbox, 10, falls ? 35 - place : 20 + place, past: null);
        }

        ShouldKnow(inbox.Take(last: 10, keepsLast: false), 21, 35);
    }

    /// <summary>A number that is there already takes no second place, and what was known of its event stays. An answer that names one number twice says its time.</summary>
    [Fact]
    public void Hear_TheNumberIsThereAlready_TheFirstOneStays()
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        Hear(inbox, 7, 9, past: null);
        Hear(inbox, 7, 7, past: null);
        Hear(inbox, 8, 8, past: null);
        Hear(inbox, 8, 9, past: null);

        inbox.Take(last: 1, keepsLast: false).Lowest.ShouldBe(new KnownEvent(7, Time: null));
        Hear(inbox, 8, 8, past: 7);
        Hear(inbox, 8, 9, past: 7);
        inbox.Take(last: 7, keepsLast: false).Lowest.ShouldBe(new KnownEvent(8, DateTimeOffset.UnixEpoch));
    }

    /// <summary>With sixteen, all are there.</summary>
    [Fact]
    public void Take_AsManyNamesAsAreKept_NoneIsForgotten()
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        foreach (int place in Enumerable.Range(0, NamedInbox.MostAtStart - 1))
        {
            Hear(inbox, 10, 20 + place, past: null);
        }

        ShouldKnow(inbox.Take(last: 10, keepsLast: false), 20, 34);
    }

    /// <summary>Once the first event is known, two are kept. Of 9, 12 and 13, the 12 is forgotten. Then 9 comes, and there is room for 14.</summary>
    [Fact]
    public void Take_TheFirstEventWasKnownBefore_KeepsTwo()
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        inbox.Take(last: 8, keepsLast: false).ShouldBe(default);
        Hear(inbox, 1, 9, past: 8);
        Hear(inbox, 1, 12, past: 8);
        Hear(inbox, 1, 13, past: 8);
        Hear(inbox, 1, 14, past: 8);

        ShouldKnow(inbox.Take(last: 9, keepsLast: false), 13, 14);
    }

    /// <summary>The first event is known, and nothing has come out yet when the next answer is there. What it names in front of that event takes no place.</summary>
    [Fact]
    public void Hear_TheFirstEventIsKnownAndHasNotComeOut_LeavesOutWhatLiesInFrontOfIt()
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        inbox.Take(last: 8, keepsLast: false).ShouldBe(default);
        Hear(inbox, 1, 12, past: null);

        ShouldKnow(inbox.Take(last: null, keepsLast: false), 12, 12);
    }

    /// <summary>A look has refuted the last answer. Nothing of it stays, and it has pushed nothing out. The event that the look has brought counts, if it is behind the first one.</summary>
    [Theory]
    [InlineData(null, 7)]
    [InlineData(6, 6)]
    [InlineData(4, 7)]
    public void TakeBack_BeforeTheFirstEventIsKnown_LeavesNothingOfThatAnswer(int? real, long lowest)
    {
        NamedInbox inbox = new(past: null, hasReference: false);
        Hear(inbox, 1, 7, past: null);
        Hear(inbox, 6, 9, past: null);

        inbox.TakeBack(real is { } number ? new EventPosition(number, DateTimeOffset.UnixEpoch) : null);

        ShouldKnow(inbox.Take(last: 5, keepsLast: false), lowest, 7);
    }

    /// <summary>What the hub has named while it disagreed counts for nothing, neither the last answer nor an earlier one.</summary>
    [Fact]
    public void Forget_TwoAnswersHaveCome_LeavesNothing()
    {
        NamedInbox inbox = new(past: 4, hasReference: true);
        Hear(inbox, 5, 9, past: 4);
        Hear(inbox, 6, 14, past: 4);

        inbox.Forget();

        inbox.Take(last: 4, keepsLast: false).ShouldBe(default);
    }
}
