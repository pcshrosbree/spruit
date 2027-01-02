using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>The rules for a start at a time, without a hub (decision 0165). The time is second 10 here, and each event is told by its number and its second.</summary>
public sealed class TimeStartTests
{
    private static readonly DateTimeOffset s_zero = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);
    private static readonly DateTimeOffset s_time = s_zero.AddSeconds(10);

    private readonly TimeStart _start = new(s_time);

    private static EventPosition At(long number, double second) => new(number, s_zero.AddSeconds(second));

    private static Reference Event(long number, double second) => new(At(number, second), "100");

    private static PartitionRange Range(long oldest, long newest, double second) =>
        new(oldest, newest, "100", s_zero.AddSeconds(second));

    [Theory]
    [InlineData(9.999, false)]
    [InlineData(10, true)]
    [InlineData(10.001, true)]
    public void Has_AnEventOfExactlyTheTime_IsPartOfTheRead(double second, bool isPart) =>
        _start.Has(s_zero.AddSeconds(second)).ShouldBe(isPart);

    /// <summary>Of the events before the time, the one with the greatest number belongs to the read only if the hub has given it. One that it has named is remembered as such (decision 0191, point 2).</summary>
    [Fact]
    public void Greatest_TheHubHasGivenSomeAndNamedAnother_IsTheGreatestOfThoseThatItHasGiven()
    {
        _start.Begin(Range(1, 9, 9));
        _start.Greatest.ShouldBeNull();

        _start.PassOver(Event(4, 5));
        _start.PassOver(Event(7, 6));
        _start.PassOver(Event(7, 7));
        _start.PassOver(Event(6, 8));

        _start.Greatest.ShouldBe(At(7, 6));
    }

    /// <summary>The files' first event of the read is 7, and a lower one comes behind it: their numbers have gone back. An event of the hub with that very number says nothing of what is missing in front, like a later one.</summary>
    [Theory]
    [InlineData(6, 7)]
    [InlineData(7, 0)]
    [InlineData(8, 0)]
    public void Join_TheNumbersGoBackAtTheFirstEvent_OnlyALowerEventOfTheHubTellsThePlace(long named, long place)
    {
        _start.Join(Event(10, 9), first: 7);

        _start.Begin(Range(1, named, 9));

        _start.Place.ShouldBe(place);
    }

    [Fact]
    public void Begin_APartitionWithoutAnEvent_IsAtItsBeginning()
    {
        _start.Begin(range: null).ShouldBe(HubPlace.Beginning);
        (_start.Place, _start.Known).ShouldBe((0, null));
    }

    [Fact]
    public void Begin_TheNewestEventIsBeforeTheTime_IsAtThatOne()
    {
        _start.Begin(Range(3, 5, 9)).ShouldBe(HubPlace.At(5));
        (_start.Place, _start.Known).ShouldBe((6, Event(5, 9)));
    }

    /// <summary>The hub leaves out an event of exactly the time that it is asked for, and knows whole milliseconds only.</summary>
    [Theory]
    [InlineData(0, -1)]
    [InlineData(1, 0)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1, 0)]
    public void Begin_TheNewestEventIsFromTheTimeOn_IsBehindTheMillisecondBefore(long ticks, int milliseconds)
    {
        TimeStart start = new(s_time.AddTicks(ticks));

        start.Begin(Range(3, 5, 11)).ShouldBe(HubPlace.After(s_time.AddMilliseconds(milliseconds)));

        start.Place.ShouldBe(3);
    }

    /// <summary>The hub counts from 1970 on. A time a little behind that is one like any other.</summary>
    [Theory]
    [InlineData(-1, nameof(HubPlaceKind.Beginning))]
    [InlineData(0, nameof(HubPlaceKind.Beginning))]
    [InlineData(1, nameof(HubPlaceKind.AfterTime))]
    public void Begin_ATimeNear1970_IsAtTheBeginningUpToThen(long ticks, string kind) =>
        new TimeStart(DateTimeOffset.UnixEpoch.AddTicks(ticks))
            .Begin(Range(3, 5, 0))
            .Kind.ShouldBe(Enum.Parse<HubPlaceKind>(kind));

    /// <summary>
    /// The files' last event before the time doesn't have a lower number than their first one from then on, 7. So nothing says where the numbers in front of 7 begin, whatever the hub names as its oldest. Only an event
    /// from before the time that the hub gives or names there does.
    /// </summary>
    [Theory]
    [InlineData(10, false)]
    [InlineData(7, false)]
    [InlineData(10, true)]
    public void Join_TheNumbersGoBackAtTheFirstEvent_IsAt0UntilTheHubShowsOne(long before, bool isNamed)
    {
        _start.Join(Event(before, 9), first: 7);

        _start.Begin(Range(4, 12, 15));
        _start.Hear(Range(5, 12, 15));
        _start.Place.ShouldBe(0);

        if (isNamed)
        {
            _start.Hear(Range(4, 5, 9));
        }
        else
        {
            _start.PassOver(Event(5, 9));
        }
        _start.Place.ShouldBe(6);
    }

    [Fact]
    public void Join_TheNumbersRise_IsBehindTheFilesLastEvent()
    {
        _start.Join(Event(6, 9), first: 7);

        _start.Begin(Range(4, 12, 15));

        _start.Place.ShouldBe(7);
    }

    /// <summary>The files have no event before the time.</summary>
    [Fact]
    public void Join_OnlyAFirstEvent_IsAtTheHubsOldest()
    {
        _start.Join(before: null, first: 7);

        _start.Begin(Range(4, 12, 15));

        _start.Place.ShouldBe(4);
    }

    [Fact]
    public void Begin_TheLeastTime_IsAtTheBeginning() =>
        new TimeStart(DateTimeOffset.MinValue).Begin(Range(3, 5, 0)).ShouldBe(HubPlace.Beginning);

    [Fact]
    public void Begin_TheGreatestTime_IsAtTheNewestEvent() =>
        new TimeStart(DateTimeOffset.MaxValue).Begin(Range(3, 5, 0)).ShouldBe(HubPlace.At(5));

    /// <summary>Only an event with a higher number moves the place, and only one from before the time.</summary>
    [Fact]
    public void Place_AfterEachEvent_IsBehindTheHighestBeforeTheTime()
    {
        _start.Begin(Range(3, 5, 9));

        _start.PassOver(Event(8, 2));
        _start.Place.ShouldBe(9);
        _start.PassOver(Event(7, 9));
        _start.Place.ShouldBe(9);
        _start.Hear(Range(3, 12, 11));
        (_start.Place, _start.Known).ShouldBe((9, Event(12, 11)));
        _start.Hear(Range(3, 10, 9));
        (_start.Place, _start.Known).ShouldBe((11, Event(12, 11)));
        _start.Hear(range: null);
        (_start.Place, _start.Known).ShouldBe((11, Event(12, 11)));
    }

    [Fact]
    public void Place_BehindTheGreatestNumber_StaysThere()
    {
        _start.Begin(Range(3, long.MaxValue, 9));
        _start.Place.ShouldBe(long.MaxValue);
    }

    /// <summary>Event 8 at second 9 is the last one before the time, and the hub had named 4 as its oldest one before it was opened.</summary>
    [Theory]
    [InlineData(9, 10, false)]
    [InlineData(9, 3_600, false)]
    [InlineData(8, 10, true)]
    [InlineData(7, 10, false)]
    [InlineData(7, 19, false)]
    [InlineData(7, 19.001, true)]
    [InlineData(4, 10, false)]
    [InlineData(3, 10, true)]
    public void Contradicts_TheFirstEvent_ByItsNumberAndTime(long number, double second, bool isAnother)
    {
        _start.Begin(Range(4, 8, 9));
        _start.Open(4);

        _start.Contradicts(At(number, second)).ShouldBe(isAnother ? Event(8, 9) : null);
    }

    /// <summary>The files' last event before the time is known from them alone until the hub has shown it too: in an answer, as one that the read passes over, or in a look.</summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("another number", true)]
    [InlineData("another time", true)]
    [InlineData("an answer", false)]
    [InlineData("passed over", false)]
    [InlineData("a look", false)]
    public void IsOnlyInFiles_TheHubShows_UntilItIsTheSameEvent(string what, bool isOnlyInFiles)
    {
        Reference inFiles = Event(6, 9);
        _start.Join(inFiles, first: null);

        switch (what)
        {
            case "another number":
                _start.PassOver(Event(5, 9));
                break;
            case "another time":
                _start.PassOver(Event(6, 8));
                break;
            case "an answer":
                _start.Hear(Range(3, 6, 9));
                break;
            case "passed over":
                _start.PassOver(Event(6, 9));
                break;
            case "a look":
                _start.Show(Event(6, 9));
                break;
            default:
                break;
        }

        (_start.IsOnlyInFiles(inFiles), _start.IsOnlyInFiles(Event(5, 9))).ShouldBe((isOnlyInFiles, false));
    }

    /// <summary>No event before the time is known. Then the oldest number alone can say it, and the newest event that the hub has named stands for its history.</summary>
    [Theory]
    [InlineData(4, false)]
    [InlineData(3, true)]
    public void Contradicts_WithoutAnEventBeforeTheTime_ByTheOldestNumberAlone(long number, bool isAnother)
    {
        _start.Begin(Range(4, 8, 11));
        _start.Open(4);

        _start.Contradicts(At(number, 10)).ShouldBe(isAnother ? Event(8, 11) : null);
    }
}
