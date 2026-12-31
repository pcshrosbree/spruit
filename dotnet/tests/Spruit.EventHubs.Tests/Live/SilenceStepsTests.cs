using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>The rules for a live link that brings nothing (decision 0166), without a hub and without a clock.</summary>
public sealed class SilenceStepsTests
{
    private static readonly TimeSpan s_minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);

    private static SilenceSteps Steps(Func<double>? share = null) =>
        new(new SilenceTime(s_minute, share ?? (static () => 0)));

    private static EventPosition Event(long number, double milliseconds = 0) =>
        new(number, DateTimeOffset.UnixEpoch.AddSeconds(number).AddMilliseconds(milliseconds));

    /// <summary>The hub names this event as its newest one.</summary>
    private static PartitionRange Newest(long number, double milliseconds = 0) =>
        new(OldestNumber: 0, number, "100", Event(number, milliseconds).EnqueuedTime);

    private static SilentPlace Behind(EventPosition last, bool isDue = false) =>
        new(last, isDue, From: null, Newest: null);

    private static SilentPlace From(long number, EventPosition? newest) =>
        new(Last: null, IsDue: false, number, newest);

    private static NewestMeans? MeansOf(string? name) => name is null ? null : Enum.Parse<NewestMeans>(name);

    [Fact]
    public void Passed_InPieces_IsOverOnceTheyAreLongEnough()
    {
        SilenceSteps steps = Steps();
        steps.Passed(s_minute / 2);
        (steps.Left, steps.IsOver).ShouldBe((s_minute / 2, false));
        steps.Passed((s_minute / 2) - s_tick);
        steps.IsOver.ShouldBeFalse();
        steps.Passed(s_tick);
        (steps.Left, steps.IsOver).ShouldBe((TimeSpan.Zero, true));
        steps.BeginAnew();
        (steps.Left, steps.IsOver).ShouldBe((s_minute, false));
    }

    /// <summary>Without a share of its own, each partition of a hub whose senders stop together would ask at the same moment, and again each minute.</summary>
    [Fact]
    public void BeginAnew_DrawsAShareOfUpToHalfOnTopEachTime()
    {
        Queue<double> shares = new([0, 0.5, 1]);
        SilenceSteps steps = Steps(shares.Dequeue);
        steps.Left.ShouldBe(s_minute);
        steps.BeginAnew();
        steps.Left.ShouldBe(s_minute * 1.25);
        steps.BeginAnew();
        steps.Left.ShouldBe(s_minute * 1.5);
    }

    [Fact]
    public void Default_IsOneMinuteWithARandomShare()
    {
        SilenceTime.Default.Time.ShouldBe(s_minute);
        double[] drawn = [.. Enumerable.Range(0, 100).Select(static _ => SilenceTime.Default.Share())];
        drawn.ShouldAllBe(static one => one >= 0 && one < 1);
        drawn.Distinct().Count().ShouldBeGreaterThan(1);
    }

    /// <summary>The reader has got event 5. A finer time than whole milliseconds, as a checkpoint can have it, makes no other event.</summary>
    [Theory]
    [InlineData(5L, 0, false, "Quiet")]
    [InlineData(5L, 0.4, false, "Quiet")]
    [InlineData(5L, 1, false, "Unclear")]
    [InlineData(4L, 0, false, "Unclear")]
    [InlineData(null, 0, false, "Unclear")]
    [InlineData(6L, 0, false, "Later")]
    [InlineData(5L, 0, true, "Later")]
    [InlineData(5L, 1, true, "Unclear")]
    [InlineData(4L, 0, true, "Unclear")]
    [InlineData(6L, 0, true, "Later")]
    public void Judge_BehindAnEvent_GoesByNumberAndTime(long? named, double milliseconds, bool isDue, string means) =>
        Steps()
            .Judge(Behind(Event(5), isDue), named is { } number ? Newest(number, milliseconds) : null)
            .ToString()
            .ShouldBe(means);

    /// <summary>Event 5 was the newest one at the start, or there was none yet.</summary>
    [Theory]
    [InlineData(6, true, 5L, 0, "Quiet")]
    [InlineData(6, true, 6L, 0, "Later")]
    [InlineData(6, true, 5L, 1, "AnotherHistory")]
    [InlineData(6, true, 4L, 0, "BeforeNewest")]
    [InlineData(6, true, null, 0, "BeforeNewest")]
    [InlineData(9, true, 5L, 0, "Quiet")]
    [InlineData(9, true, 8L, 0, "Quiet")]
    [InlineData(9, true, 9L, 0, "Later")]
    [InlineData(3, true, 5L, 0, "Later")]
    [InlineData(3, true, 4L, 0, "BeforeNewest")]
    [InlineData(2, false, null, 0, "Quiet")]
    [InlineData(2, false, 1L, 0, "Quiet")]
    [InlineData(2, false, 2L, 0, "Later")]
    public void Judge_BeforeTheFirstEvent_GoesByTheStart(
        long from,
        bool hadOne,
        long? named,
        double milliseconds,
        string means
    ) =>
        Steps()
            .Judge(From(from, hadOne ? Event(5) : null), named is { } number ? Newest(number, milliseconds) : null)
            .ToString()
            .ShouldBe(means);

    /// <summary>The program has named no event, so nothing is missing for it. A new receiver mends a link that has stalled, once for each event that the hub names.</summary>
    [Fact]
    public void Judge_AtTheEarliestEvent_LooksOnceForEachOneAndReportsNothing()
    {
        SilenceSteps steps = Steps();
        steps.Judge(default, range: null).ShouldBe(NewestMeans.Quiet);
        steps.Judge(default, Newest(0)).ShouldBe(NewestMeans.Later);
        steps.LookedInVain(default, NewestMeans.Later, Newest(0)).ShouldBe(EmptyLook.Wait);
        steps.Covers.ShouldBeFalse();
        steps.Judge(default, Newest(0)).ShouldBe(NewestMeans.Quiet);
        steps.Judge(default, Newest(1)).ShouldBe(NewestMeans.Later);
    }

    [Theory]
    [InlineData("Quiet", "Wait")]
    [InlineData("Later", "Gone")]
    [InlineData("Unclear", "Failed")]
    [InlineData("BeforeNewest", "Failed")]
    [InlineData(null, "Failed")]
    public void LookedInVain_NothingOpen_GoesByTheAnswer(string? means, string follows) =>
        Steps().LookedInVain(Behind(Event(5)), MeansOf(means), Newest(8)).ToString().ShouldBe(follows);

    /// <summary>One item covers all up to the next event. Until that comes, no look counts as failed, and none brings another item.</summary>
    [Theory]
    [InlineData("Quiet")]
    [InlineData("Later")]
    [InlineData("Unclear")]
    [InlineData("BeforeNewest")]
    [InlineData(null)]
    public void LookedInVain_AnItemIsOpen_OnlyWaits(string? means)
    {
        SilenceSteps steps = Steps();
        steps.LookedInVain(Behind(Event(5)), NewestMeans.Later, Newest(8)).ShouldBe(EmptyLook.Gone);
        steps.LookedInVain(Behind(Event(5)), MeansOf(means), Newest(9)).ShouldBe(EmptyLook.Wait);
        steps.Covers.ShouldBeTrue();
        steps.Came();
        steps.Covers.ShouldBeFalse();
    }

    /// <summary>
    /// At a start at a time, a look for event 6 was in vain. Named once more, 6 says nothing new. But if the reader knows of a greater one by then, or of another event under that number, the hub contradicts itself,
    /// and that goes first.
    /// </summary>
    [Theory]
    [InlineData(6, 0, "Quiet")]
    [InlineData(6, 1, "BeforeNewest")]
    [InlineData(8, 0, "BeforeNewest")]
    public void Judge_TheEventOfALookInVain_IsQuietOnlyBesideWhatIsKnown(long known, double later, string means)
    {
        SilenceSteps steps = Steps();
        SilentPlace place = From(5, Event(4)) with { Time = Event(5).EnqueuedTime };
        steps.LookedInVain(place, NewestMeans.Later, Newest(6)).ShouldBe(EmptyLook.Gone);

        steps.Judge(place with { Newest = Event(known, later) }, Newest(6)).ToString().ShouldBe(means);
    }

    /// <summary>At a start at a time, an event counts as a later one only if it is from then on. An event of exactly that time is.</summary>
    [Theory]
    [InlineData(-1, "Quiet")]
    [InlineData(0, "Later")]
    public void Judge_AtATime_GoesByTheTimeToo(double milliseconds, string means)
    {
        EventPosition named = Event(6, milliseconds);
        SilentPlace place = From(6, named) with { Time = Event(6).EnqueuedTime };

        Steps().Judge(place, Newest(6, milliseconds)).ToString().ShouldBe(means);
    }

    /// <summary>Event 6 comes late after the item for all up to 8. If the hub then still names 8, 7 and 8 are missing anew.</summary>
    [Fact]
    public void Judge_TheSameNewestEventAfterAnotherHasCome_CountsAgain()
    {
        SilenceSteps steps = Steps();
        steps.LookedInVain(Behind(Event(5)), NewestMeans.Later, Newest(8)).ShouldBe(EmptyLook.Gone);
        steps.Judge(Behind(Event(5)), Newest(8)).ShouldBe(NewestMeans.Quiet);
        steps.Came();
        steps.Judge(Behind(Event(6)), Newest(8)).ShouldBe(NewestMeans.Later);
    }
}
