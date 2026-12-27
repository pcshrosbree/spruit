using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests;

[Collection(MeasuringTests.Name)]
public sealed class PropertyValueTests
{
    private static PropertyValue Double(long bits) => new(PropertyKind.Double, bits, null);

    private static PropertyValue[] Different() =>
        [
            new(PropertyKind.Long, 0, null),
            new(PropertyKind.Long, 1, null),
            Double(0),
            Double(BitConverter.DoubleToInt64Bits(-0.0)),
            Double(0x7FF8_0000_0000_0001),
            Double(0x7FF8_0000_0000_0002),
            new(PropertyKind.String, 0, ""),
            new(PropertyKind.String, 0, new string('a', 1)),
            new(PropertyKind.String, 0, new string('A', 1)),
            new(PropertyKind.Bytes, 0, Array.Empty<byte>()),
            new(PropertyKind.Bytes, 0, "a"u8.ToArray()),
            new(PropertyKind.Bytes, 0, "b"u8.ToArray()),
            new(PropertyKind.Bytes, 0, "ab"u8.ToArray()),
            new(PropertyKind.Bytes, 0, "ac"u8.ToArray()),
            new(PropertyKind.Null, 0, null),
        ];

    [Fact]
    public void Equals_EachPairOfValues_IsTrueOnlyForTheSame()
    {
        // Made twice, so that equal bytes and texts are not the same object.
        (PropertyValue[] values, PropertyValue[] others) = (Different(), Different());
        for (int one = 0; one < values.Length; one++)
        {
            for (int other = 0; other < others.Length; other++)
            {
                values[one].Equals(others[other]).ShouldBe(one == other, $"{one} {other}");
                values[one].Equals((object)others[other]).ShouldBe(one == other, $"{one} {other}");
                (values[one] == others[other]).ShouldBe(one == other, $"{one} {other}");
                (values[one] != others[other]).ShouldBe(one != other, $"{one} {other}");
            }
            values[one].GetHashCode().ShouldBe(others[one].GetHashCode());
        }
        values.ToHashSet().Count.ShouldBe(values.Length);
    }

    /// <summary>For another type, it gives false and an empty value, and not what it finds there.</summary>
    [Fact]
    public void TryGet_EachValue_SucceedsOnlyForItsType()
    {
        foreach (PropertyValue value in Different())
        {
            bool isLong = value.TryGetLong(out long number);
            isLong.ShouldBe(value.Kind is PropertyKind.Long);
            (isLong || number == 0).ShouldBeTrue();
            bool isDouble = value.TryGetDouble(out double real);
            isDouble.ShouldBe(value.Kind is PropertyKind.Double);
            (isDouble || BitConverter.DoubleToInt64Bits(real) == 0).ShouldBeTrue();
            value.TryGetString(out string? text).ShouldBe(value.Kind is PropertyKind.String);
            (text is not null).ShouldBe(value.Kind is PropertyKind.String);
            bool isBytes = value.TryGetBytes(out ReadOnlyMemory<byte> bytes);
            isBytes.ShouldBe(value.Kind is PropertyKind.Bytes);
            (isBytes || bytes.IsEmpty).ShouldBeTrue();
        }
    }

    [Fact]
    public void Default_OfEachPublicStruct_IsEmpty()
    {
        default(PropertyValue).ShouldBe(new PropertyValue(PropertyKind.Null, 0, null));
        default(DroppedKey).Key.ShouldBeNull();
        default(DroppedKey).ShouldBe(new DroppedKey(DroppedPlace.Annotation, null));
        default(DroppedKey).GetHashCode().ShouldBe(new DroppedKey(DroppedPlace.Annotation, null).GetHashCode());
        default(EventProperties).Count.ShouldBe(0);
        EventProperties.Enumerator none = default;
        none.MoveNext().ShouldBeFalse();
        none.Current.Key.ShouldBeNull();
    }

    [Fact]
    public void ToString_EachType_IsTheSameInEveryCulture()
    {
        System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            Double(BitConverter.DoubleToInt64Bits(1.5)).ToString().ShouldBe("1.5");
            new PropertyValue(PropertyKind.Long, -7, null).ToString().ShouldBe("-7");
            new PropertyValue(PropertyKind.String, 0, "a b").ToString().ShouldBe("a b");
            new PropertyValue(PropertyKind.Bytes, 0, new byte[3]).ToString().ShouldBe("3 bytes");
            new PropertyValue(PropertyKind.Null, 0, null).ToString().ShouldBe("null");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Equals_DroppedKeys_ComparesThePlaceAndTheKey()
    {
        DroppedKey key = new(DroppedPlace.Field, "key");

        key.ShouldBe(new DroppedKey(DroppedPlace.Field, new string("key".AsSpan())));
        key.ShouldNotBe(new DroppedKey(DroppedPlace.Property, "key"));
        key.ShouldNotBe(new DroppedKey(DroppedPlace.Field, "Key"));
        new DroppedKey(DroppedPlace.Field, "").ShouldNotBe(new DroppedKey(DroppedPlace.Field, null));
    }

    private static EventProperties PropertiesOfACase(long number = 1)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "testdata", "stream");
        byte[] file = File.ReadAllBytes(Path.Combine(root, "property-values", "blobs", "events.avro"));
        return CaptureFile.ReadEvents(file).Single(found => found.SequenceNumber == number).Properties;
    }

    [Fact]
    public void Current_BeforeTheFirstEntry_IsNone()
    {
        PropertiesOfACase().GetEnumerator().Current.Key.ShouldBeNull();
    }

    [Fact]
    public void Current_AfterTheLastEntry_IsStillTheLast()
    {
        EventProperties properties = PropertiesOfACase();
        EventProperties.Enumerator entries = properties.GetEnumerator();
        for (int entry = 0; entry < properties.Count; entry++)
        {
            entries.MoveNext().ShouldBeTrue();
        }
        KeyValuePair<string, PropertyValue> last = entries.Current;
        last.Key.ShouldNotBeNull();

        // Asking again must not move it either.
        for (int call = 0; call < 2; call++)
        {
            entries.MoveNext().ShouldBeFalse();
            entries.Current.ShouldBe(last);
        }
    }

    /// <summary>What a program does with each event must cost nothing more than the event.</summary>
    [Fact]
    public void Properties_WalkedAndLookedUp_AllocateNothing()
    {
        const int Rounds = 10;
        EventProperties properties = PropertiesOfACase();
        int found = 0;

        long allocated = Allocations.InRounds(Rounds, () =>
        {
            foreach (KeyValuePair<string, PropertyValue> entry in properties)
            {
                found += properties.TryGetValue(entry.Key, out PropertyValue value) ? 1 : 0;
                _ = value.TryGetLong(out long _);
                _ = value.TryGetDouble(out double _);
                _ = value.TryGetString(out string? _);
                _ = value.TryGetBytes(out ReadOnlyMemory<byte> _);
            }
            _ = properties.TryGetValue("no such key", out _);
        });

        allocated.ShouldBe(0);
        found.ShouldBe(properties.Count * Rounds * Allocations.Groups);
    }

    /// <summary>Two events of the case: the first has a null value under the key, the second does not have the key.</summary>
    [Fact]
    public void TryGetValue_NullValue_IsNotAMissingKey()
    {
        PropertiesOfACase(16).TryGetValue("v", out PropertyValue value).ShouldBeTrue();
        value.Kind.ShouldBe(PropertyKind.Null);
        PropertiesOfACase(17).TryGetValue("v", out _).ShouldBeFalse();
    }

    [Fact]
    public void TryGetValue_EachKeyAndAnother_FindsOnlyThoseThere()
    {
        EventProperties properties = PropertiesOfACase();

        properties.Count.ShouldBeGreaterThan(1);
        foreach ((string key, PropertyValue value) in properties)
        {
            properties.TryGetValue(key, out PropertyValue found).ShouldBeTrue();
            found.ShouldBe(value);
        }
        properties.TryGetValue("no such key", out PropertyValue none).ShouldBeFalse();
        none.Kind.ShouldBe(PropertyKind.Null);
        properties.TryGetValue("KIND", out _).ShouldBeFalse("keys are compared exactly");
        // The other enumerator, which LINQ uses, gives the same.
        List<KeyValuePair<string, PropertyValue>> walked = [];
        foreach (KeyValuePair<string, PropertyValue> entry in properties)
        {
            walked.Add(entry);
        }
        properties.ToList().ShouldBe(walked);
        Should.Throw<ArgumentNullException>(() => properties.TryGetValue(null!, out _));
    }
}
