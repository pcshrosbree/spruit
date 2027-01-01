using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>Where a gap item for a remembered event is due, by the rules alone (ITEM-18, decision 0191).</summary>
[Collection(MeasuringTests.Name)]
public sealed class RememberedEventsTests
{
    private static EventPosition At(long number, double later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number + later));

    private static KnownEvent Known(long number, double later = 0) => new(At(number, later));

    private static RememberedEvents With(string kind, params KnownEvent[] those)
    {
        RememberedEvents remembered = new();
        foreach (KnownEvent one in those)
        {
            Add(remembered, kind, one);
        }
        return remembered;
    }

    private static void Add(RememberedEvents remembered, string kind, KnownEvent one)
    {
        switch (kind)
        {
            case "seen":
                remembered.Saw(one);
                break;
            case "found":
                remembered.Found(one);
                break;
            case "brought":
                remembered.Brought(one);
                break;
            case "named":
                remembered.Named(default(KnownEvents).With(one));
                break;
            case "in files":
                remembered.InFiles(one);
                break;
            default:
                throw new InvalidOperationException(kind);
        }
    }

    public static TheoryData<string> Kinds() => ["seen", "found", "brought", "named", "in files"];

    /// <summary>Each kind keeps the lowest and the highest, whichever comes first, and forgets the one between them.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void IsDueBefore_ThreeOfAKind_KeepsTheLowestAndTheHighest(string kind)
    {
        RememberedEvents remembered = With(kind, Known(9), Known(6), Known(7));

        remembered.IsDueBefore(At(6)).ShouldBeFalse("it is that event");
        remembered.IsDueBefore(At(7)).ShouldBeTrue("6 is missing");
        remembered.Heard(6);
        remembered.IsDueBefore(At(8)).ShouldBeFalse("7 is forgotten");
        remembered.IsDueBefore(At(10)).ShouldBeTrue("9 is missing");
        remembered.Heard(9);
        remembered.IsDueBefore(At(100)).ShouldBeFalse();
    }

    /// <summary>The kinds stand apart: nothing of one pushes out something of another.</summary>
    [Fact]
    public void IsDueBefore_TwoOfEachKind_KeepsAllTen()
    {
        RememberedEvents remembered = new();
        long number = 1;
        foreach (string kind in Kinds().Select(static row => row.Data))
        {
            Add(remembered, kind, Known(number));
            Add(remembered, kind, Known(100 - number));
            number++;
        }

        foreach (long one in new long[] { 1, 2, 3, 4, 5, 95, 96, 97, 98, 99 })
        {
            remembered.IsDueBefore(At(one)).ShouldBeFalse($"nothing is missing in front of {one}");
            remembered.IsDueBefore(At(one + 1)).ShouldBeTrue($"{one} is missing");
            remembered.Heard(one);
        }
    }

    [Theory]
    [InlineData(true, 0, false)]
    // The hub counts whole milliseconds.
    [InlineData(true, 0.0001, false)]
    [InlineData(true, 0.001, true)]
    // Without a time, the number alone says which event it is.
    [InlineData(false, 5, false)]
    public void IsDueBefore_TheSameNumberComes_IsDueOnlyIfItIsKnownToBeAnotherEvent(
        bool hasTime,
        double later,
        bool isDue
    ) => With("seen", hasTime ? Known(6) : new KnownEvent(6, Time: null)).IsDueBefore(At(6, later)).ShouldBe(isDue);

    [Theory]
    [InlineData(new long[] { 4, 5, 6, 7 }, -1)]
    [InlineData(new long[] { 4, 5 }, -1)]
    [InlineData(new long[] { 4, 5, 7 }, 2)]
    [InlineData(new long[] { 7, 8 }, 0)]
    // 6 is there, and the second one that is remembered isn't.
    [InlineData(new long[] { 5, 6, 8, 10 }, 3)]
    public void FirstDue_ABatch_FindsTheEventInFrontOfWhichAnItemIsDue(long[] numbers, int place)
    {
        RememberedEvents remembered = With("found", Known(6), Known(9));

        remembered.FirstDue([.. numbers.Select(static one => EventAt(one))]).ShouldBe(place);
    }

    private static EventHubsEvent EventAt(long number) =>
        new()
        {
            SequenceNumber = number,
            Offset = FileSketch.OffsetOf($"{number}"),
            StoredBody = null,
            EnqueuedTime = At(number).EnqueuedTime,
            MergeTime = At(number).EnqueuedTime,
            PartitionKey = null,
            Properties = new EventProperties([]),
            Annotations = new EventProperties([]),
            Fields = MessageFields.None,
            Dropped = [],
        };

    /// <summary>An item for a break covers what lies between its bounds, and only this one also covers another event under the number of its next one. The others cover no break.</summary>
    [Theory]
    [InlineData(GapReason.LivePositionMissing, true, false)]
    [InlineData(GapReason.LiveContinuityUnproven, true, false)]
    [InlineData(GapReason.FilesContinuityUnproven, true, false)]
    [InlineData(GapReason.FilesPositionMissing, true, false)]
    [InlineData(GapReason.StartUnavailable, true, false)]
    [InlineData(GapReason.KnownEventMissing, true, true)]
    [InlineData(GapReason.PositionUnproven, false, false)]
    [InlineData(GapReason.PositionMismatch, false, false)]
    internal void Told_AGapItemWithANextEvent_CoversABreakUpToThat(
        GapReason reason,
        bool coversBetween,
        bool coversAnother
    )
    {
        RememberedEvents between = With("named", Known(6));
        RememberedEvents another = With("named", Known(7, later: 1));
        Gap gap = new(reason, At(5), At(7));

        between.Told(gap);
        another.Told(gap);

        between.IsDueBefore(At(7)).ShouldBe(!coversBetween);
        another.IsDueBefore(At(7)).ShouldBe(!coversAnother);
    }

    /// <summary>The event behind the item is the remembered one itself. So it is still to come, as is a later one.</summary>
    [Fact]
    public void Told_TheNextEventIsTheRememberedOne_StaysDue()
    {
        RememberedEvents remembered = With("found", Known(7), Known(9));

        remembered.Told(new Gap(GapReason.KnownEventMissing, At(5), At(7)));

        remembered.IsDueBefore(At(7)).ShouldBeFalse();
        remembered.IsDueBefore(At(8)).ShouldBeTrue();
    }

    /// <summary>An item without a next event covers what has a lower number than the one that comes next, and suspends the evidence of a stall until then.</summary>
    [Theory]
    [InlineData(8, 0, false, true)]
    [InlineData(7, 0, false, true)]
    [InlineData(7, 1, true, true)]
    [InlineData(9, 0, false, false)]
    public void Told_AGapItemWithoutANextEvent_CoversUpToTheOneThatComes(
        long next,
        double later,
        bool isDue,
        bool isAhead
    )
    {
        RememberedEvents remembered = With("found", Known(6), Known(9));
        remembered.Saw(Known(7));

        remembered.Told(new Gap(GapReason.LivePositionMissing, At(5), NextFound: null));

        (remembered.IsGapOpen, remembered.IsHubAhead, remembered.HighestOfHub).ShouldBe((true, false, null));
        remembered.IsDueBefore(At(next, later)).ShouldBe(isDue);
        remembered.Heard(next);
        (remembered.IsGapOpen, remembered.IsHubAhead).ShouldBe((false, isAhead));
    }

    /// <summary>Each event that the hub has shown, brought or named shows that it is ahead. Only the two kinds for which it was asked for the last event hold back the next check.</summary>
    [Theory]
    [InlineData("seen", true, false)]
    [InlineData("found", true, true)]
    [InlineData("brought", true, true)]
    [InlineData("named", true, false)]
    [InlineData("in files", false, false)]
    public void IsHubAhead_OneOfEachKind_IsSoForThoseOfTheHub(string kind, bool isAhead, bool holdsBack)
    {
        RememberedEvents remembered = With(kind, Known(6));

        (remembered.IsHubAhead, remembered.HoldsBackCheck).ShouldBe((isAhead, holdsBack));
        remembered.HighestOfHub.ShouldBe(isAhead ? 6 : null);

        remembered.ForgetHub();
        remembered.HighestOfHub.ShouldBeNull();
        (remembered.IsHubAhead, remembered.HoldsBackCheck).ShouldBe((false, false));
        remembered.IsDueBefore(At(7)).ShouldBe(!isAhead, "what the files have shown stays");
    }

    /// <summary>The hub jumps from 4. If it has named an event in the jump since the read came to it, the place is lost, and the hub is asked. For every other remembered event, the item is due whatever it would say.</summary>
    [Theory]
    [InlineData("seen", 6, 7, true, false)]
    [InlineData("found", 6, 7, true, false)]
    [InlineData("brought", 6, 7, true, false)]
    [InlineData("in files", 6, 7, true, false)]
    [InlineData("named", 6, 7, false, true)]
    // The event behind the jump, and another one under its number.
    [InlineData("named", 7, 7, false, false)]
    [InlineData("named", 7.5, 7, true, false)]
    // Up to the last event, nothing is missing.
    [InlineData("seen", 4, 7, false, false)]
    [InlineData("named", 4, 7, false, false)]
    public void IsDueWithoutQuestion_AJumpOfTheHub_AsksOnlyForWhatItHasNamed(
        string kind,
        double known,
        long next,
        bool isDue,
        bool isNamedBetween
    )
    {
        long number = (long)known;
        RememberedEvents remembered = With(kind, Known(number, later: known - number));

        remembered.IsDueWithoutQuestion(4, At(next)).ShouldBe(isDue);
        remembered.HasNamedBetween(4, next).ShouldBe(isNamedBetween);
    }

    /// <summary>The read has gone on in the files since. So it can't be lost at a jump any more, or the read could go round between the two.</summary>
    [Fact]
    public void GoOnInFiles_TheHubHadNamedOne_IsDueWithoutAQuestion()
    {
        RememberedEvents remembered = With("named", Known(6));

        remembered.GoOnInFiles();
        Add(remembered, "named", Known(8));

        remembered.IsDueWithoutQuestion(4, At(7)).ShouldBeTrue();
        remembered.HasNamedBetween(4, 7).ShouldBeFalse();
        remembered.HasNamedBetween(4, 9).ShouldBeTrue("8 was named since");
    }

    /// <summary>For each batch of events. Nothing may be allocated there, also while events are remembered.</summary>
    [Fact]
    public void FirstDue_EventsAreRemembered_AllocatesNothing()
    {
        List<EventHubsEvent> events = [EventAt(4), EventAt(5), EventAt(6)];
        RememberedEvents remembered = With("named", Known(6), Known(9));

        long allocated = Allocations.InRounds(100, () =>
        {
            remembered.Named(default(KnownEvents).With(Known(6)));
            _ = remembered.FirstDue(events);
            remembered.Heard(6);
        });

        allocated.ShouldBe(0);
    }
}
