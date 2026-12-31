using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What the hub gives after it was opened again shows whether the read goes on there.</summary>
public sealed class PlaceAgainTests
{
    private static Reference Event(long number, int seconds = 0, string? offset = null) =>
        new(
            new EventPosition(number, DateTimeOffset.UnixEpoch.AddSeconds(number + seconds)),
            offset ?? (number * 10).ToString(CultureInfo.InvariantCulture)
        );

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Take_TheLastEventAsItWas_ProvesThePlace(bool isReadable) =>
        new PlaceAgain(Event(5), unreadable: null).Take(Event(5), isReadable).ShouldBe(PlaceAgainStep.Proven);

    /// <summary>Only one of the three fields differs in each row.</summary>
    [Theory]
    [InlineData("a greater number")]
    [InlineData("a lower number")]
    [InlineData("the time")]
    [InlineData("the offset")]
    public void Take_SomethingElseFirst_IsAnother(string what)
    {
        Reference last = Event(5);
        Reference came = what switch
        {
            "a greater number" => last with { Position = last.Position with { SequenceNumber = 6 } },
            "a lower number" => last with { Position = last.Position with { SequenceNumber = 4 } },
            "the time" => Event(5, seconds: 1),
            _ => Event(5, offset: "51"),
        };
        new PlaceAgain(last, unreadable: null).Take(came, isReadable: true).ShouldBe(PlaceAgainStep.Another);
    }

    [Fact]
    public void Take_WithUnreadableOnesBehindTheLast_IsProvenOnlyByTheNewest()
    {
        PlaceAgain place = new(Event(5), Event(8));
        place.Take(Event(5), isReadable: true).ShouldBe(PlaceAgainStep.NotYet);
        place.Take(Event(6), isReadable: false).ShouldBe(PlaceAgainStep.NotYet);
        place.Take(Event(8), isReadable: false).ShouldBe(PlaceAgainStep.Proven);
    }

    /// <summary>The hub has confirmed the place, or a gap item covers what comes. So the last event may have gone, though the unreadable one behind it is still there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Take_NothingHasToComeBack_TheUnreadableOneCanComeAlone(bool isReadable)
    {
        PlaceAgain place = new(Event(5), Event(8)) { NeedNotComeBack = true };

        place.Take(Event(8), isReadable).ShouldBe(isReadable ? PlaceAgainStep.Another : PlaceAgainStep.Proven);
    }

    /// <summary>The read has reported unreadable events alone, and began where no event was named.</summary>
    [Fact]
    public void Take_WithoutALastEvent_IsProvenByTheNewestUnreadableOne()
    {
        PlaceAgain place = new(last: null, Event(2));
        place.NeedsNothing.ShouldBeFalse();
        place.Take(Event(1), isReadable: false).ShouldBe(PlaceAgainStep.NotYet);
        place.Take(Event(2), isReadable: false).ShouldBe(PlaceAgainStep.Proven);
    }

    [Theory]
    [InlineData("it can be read now")]
    [InlineData("the time")]
    [InlineData("the offset")]
    [InlineData("one behind it")]
    [InlineData("a readable one before it")]
    [InlineData("the last event once more")]
    public void Take_SomethingElseThanTheNewestUnreadableOne_IsAnother(string what)
    {
        PlaceAgain place = new(Event(5), Event(8));
        place.Take(Event(5), isReadable: true).ShouldBe(PlaceAgainStep.NotYet);
        (Reference came, bool isReadable) = what switch
        {
            "it can be read now" => (Event(8), true),
            "the time" => (Event(8, seconds: 1), false),
            "the offset" => (Event(8, offset: "81"), false),
            "one behind it" => (Event(9), false),
            "a readable one before it" => (Event(7), true),
            _ => (Event(5), false),
        };
        place.Take(came, isReadable).ShouldBe(PlaceAgainStep.Another);
    }

    [Fact]
    public void NeedsNothing_WithNeitherOfTheTwo_IsSo()
    {
        new PlaceAgain(last: null, unreadable: null).NeedsNothing.ShouldBeTrue();
        new PlaceAgain(Event(5), unreadable: null).NeedsNothing.ShouldBeFalse();
    }

    /// <summary>
    /// Any history behind the last event, of which the newest unreadable one is remembered. The same history proves the place at that one and not before. If one
    /// field of one of the two remembered events differs, or the newest one is missing, the place is never proven.
    /// </summary>
    [Fact]
    public void Take_AnyHistory_IsProvenOnlyIfBothComeBackAsTheyWere() =>
        Gen.Select(Gen.Int[0, 6].Array[0, 5], Gen.Int[0, 6])
            .Sample(
                (steps, change) =>
                {
                    List<Reference> history = [Event(5)];
                    foreach (int step in steps)
                    {
                        history.Add(Event(history[^1].Position.SequenceNumber + 1 + step));
                    }
                    Reference? newest = history.Count > 1 ? history[^1] : null;
                    int at = change % 2 == 0 ? 0 : history.Count - 1;
                    List<Reference> now = [.. history];
                    now[at] = change switch
                    {
                        0 or 1 => now[at] with { Offset = "another" },
                        2 or 3 => now[at] with
                        {
                            Position = now[at].Position with
                            {
                                EnqueuedTime = now[at].Position.EnqueuedTime.AddMilliseconds(1),
                            },
                        },
                        4 or 5 => now[at] with
                        {
                            Position = now[at].Position with { SequenceNumber = now[at].Position.SequenceNumber + 1 },
                        },
                        _ => now[at],
                    };
                    PlaceAgain place = new(history[0], newest);
                    List<PlaceAgainStep> said = [];
                    foreach (Reference came in now)
                    {
                        said.Add(place.Take(came, isReadable: said.Count == 0));
                        if (said[^1] is not PlaceAgainStep.NotYet)
                        {
                            break;
                        }
                    }
                    if (change == 6)
                    {
                        said.Count.ShouldBe(history.Count);
                        said[^1].ShouldBe(PlaceAgainStep.Proven);
                    }
                    else
                    {
                        said.ShouldNotContain(PlaceAgainStep.Proven);
                        said[^1].ShouldBe(PlaceAgainStep.Another);
                    }
                }
            );
}
