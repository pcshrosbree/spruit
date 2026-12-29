using System.Text;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests;

/// <summary>The three answers of <see cref="EventHubsEvent.FindProperty"/>, and that it allocates nothing.</summary>
[Collection(MeasuringTests.Name)]
public sealed class EventHubsEventTests
{
    private static StoredProperty Long(string key, long value) => new(key, BorrowedValue.OfLong(value));

    /// <summary>The event as the reader makes it from these entries, so that the list of dropped keys is the reader's own.</summary>
    private static EventHubsEvent Resolved(StoredProperty[] annotations, params StoredProperty[] properties)
    {
        StoredProperty[] system = [Long("x-opt-enqueued-time", 1_797_546_074_123), .. annotations];
        StoredEvent stored = new()
        {
            SequenceNumber = 1,
            Offset = "100",
            SystemProperties = system,
            Properties = properties,
            Body = null,
        };
        List<EventHubsEvent> events = [];
        new EventResolver().ResolveBlock([stored], events).ShouldBeNull();
        return events.ShouldHaveSingleItem();
    }

    private static EventHubsEvent WithDropped(params DroppedKey[] dropped) =>
        new() { Dropped = Array.AsReadOnly(dropped) };

    [Fact]
    public void FindProperty_NameThatIsThere_GivesItsValue()
    {
        EventHubsEvent found = Resolved([], Long("a", 1), Long("b", 2));

        found.FindProperty("b", out PropertyValue value).ShouldBe(PropertyPresence.Present);

        value.TryGetLong(out long number).ShouldBeTrue();
        number.ShouldBe(2);
    }

    /// <summary>The sender gave a null, so nothing is lost.</summary>
    [Fact]
    public void FindProperty_ValueThatIsNull_IsPresent()
    {
        EventHubsEvent found = Resolved([], new StoredProperty("a", BorrowedValue.Null));

        found.FindProperty("a", out PropertyValue value).ShouldBe(PropertyPresence.Present);

        value.Kind.ShouldBe(PropertyKind.Null);
    }

    [Fact]
    public void FindProperty_NameThatWasNeverThere_IsAbsent()
    {
        EventHubsEvent found = Resolved([], Long("a", 1), Long("twice", 1), Long("twice", 2));

        found.FindProperty("b", out PropertyValue value).ShouldBe(PropertyPresence.Absent);

        value.ShouldBe(default);
    }

    /// <summary>So it is with almost every event that lacks a property.</summary>
    [Fact]
    public void FindProperty_NothingWasDropped_IsAbsent()
    {
        EventHubsEvent found = Resolved([]);
        // The lookup knows this list by its reference, and then calls nothing through its interface.
        found.Dropped.ShouldBeSameAs(EventHubsEvent.NothingDropped);
        found.Dropped.ShouldBeEmpty();

        found.FindProperty("a", out PropertyValue value).ShouldBe(PropertyPresence.Absent);

        value.ShouldBe(default);
    }

    [Fact]
    public void FindProperty_AnotherEmptyList_IsAbsent() =>
        WithDropped().FindProperty("a", out _).ShouldBe(PropertyPresence.Absent);

    [Fact]
    public void FindProperty_EmptyName_IsANameLikeAnother() =>
        Resolved([], Long("", 1)).FindProperty("", out _).ShouldBe(PropertyPresence.Present);

    [Fact]
    public void FindProperty_NameThatWasThereTwice_IsDropped()
    {
        EventHubsEvent found = Resolved(
            [],
            Long("a", 1),
            Long("first", 1),
            Long("first", 1),
            Long("twice", 1),
            Long("twice", 2)
        );

        found.FindProperty("twice", out PropertyValue value).ShouldBe(PropertyPresence.Dropped);

        value.ShouldBe(default);
    }

    [Fact]
    public void FindProperty_NoPropertyIsLeft_IsStillDropped() =>
        Resolved([], Long("twice", 1), Long("twice", 2))
            .FindProperty("twice", out _)
            .ShouldBe(PropertyPresence.Dropped);

    [Fact]
    public void FindProperty_AnnotationAndPropertyOfTheSameNameDropped_IsDropped()
    {
        EventHubsEvent found = Resolved([Long("twice", 1), Long("twice", 2)], Long("twice", 3), Long("twice", 4));
        found.Dropped.ShouldBe(
            [new DroppedKey(DroppedPlace.Annotation, "twice"), new DroppedKey(DroppedPlace.Property, "twice")],
            ignoreOrder: true
        );

        found.FindProperty("twice", out _).ShouldBe(PropertyPresence.Dropped);
    }

    [Fact]
    public void FindProperty_DroppedAnnotationOfTheSameName_IsAbsent()
    {
        EventHubsEvent found = Resolved([Long("twice", 1), Long("twice", 2)], Long("a", 1));
        found.Dropped.ShouldBe([new DroppedKey(DroppedPlace.Annotation, "twice")]);

        found.FindProperty("twice", out _).ShouldBe(PropertyPresence.Absent);
    }

    [Fact]
    public void FindProperty_DroppedFieldOfTheSameName_IsAbsent() =>
        WithDropped(new DroppedKey(DroppedPlace.Field, "subject"))
            .FindProperty("subject", out _)
            .ShouldBe(PropertyPresence.Absent);

    /// <summary>The event cannot say which name it was.</summary>
    [Theory]
    [InlineData("a")]
    [InlineData("")]
    public void FindProperty_NameThatCouldNotBeUsed_IsAbsent(string name) =>
        WithDropped(new DroppedKey(DroppedPlace.Property, null))
            .FindProperty(name, out _)
            .ShouldBe(PropertyPresence.Absent);

    /// <summary>Another case, and an e with an accent in two forms, which look the same and have other characters.</summary>
    [Theory]
    [InlineData("twice", "Twice")]
    [InlineData("\u00e9", "e\u0301")]
    public void FindProperty_DroppedNameThatOnlyLooksAlike_IsAbsent(string dropped, string name) =>
        WithDropped(new DroppedKey(DroppedPlace.Property, dropped))
            .FindProperty(name, out _)
            .ShouldBe(PropertyPresence.Absent);

    [Fact]
    public void FindProperty_WithoutAName_Throws()
    {
        ArgumentNullException error = Should.Throw<ArgumentNullException>(() =>
            WithDropped().FindProperty(null!, out _)
        );

        error.ParamName.ShouldBe("name");
    }

    /// <summary>A program can ask for many names of each event. Each of the three answers is measured alone.</summary>
    [Theory]
    [InlineData("there", PropertyPresence.Present)]
    [InlineData("twice", PropertyPresence.Dropped)]
    [InlineData("never", PropertyPresence.Absent)]
    public void FindProperty_AnyAnswer_AllocatesNothing(string name, PropertyPresence expected)
    {
        EventHubsEvent found = Resolved([], Long("there", 1), Long("twice", 1), Long("twice", 2));
        // Another string with the same text, so that the comparison reads it.
        string asked = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name));
        PropertyPresence answer = default;

        long allocated = Allocations.InRounds(1_000, () => answer = found.FindProperty(asked, out _));

        answer.ShouldBe(expected);
        allocated.ShouldBe(0);
    }
}
