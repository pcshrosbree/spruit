using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using CsCheck;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>An event as bytes, and its hash (CHECK-14). The cases in <c>testdata/envelopes/form.json</c> are shared by both languages.</summary>
public sealed class EventFormTests
{
    private const string Run = "00112233445566778899aabbccddeeff";

    private static readonly JsonElement s_file = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "form.json"))
    );

    private static readonly Dictionary<string, JsonElement> s_cases = s_file
        .GetProperty("cases")
        .Deserialize<JsonElement[]>()
        .ShouldNotBeNull()
        .ToDictionary(one => Text(one, "name"), StringComparer.Ordinal);

    public static TheoryData<string> Names() => [.. s_cases.Keys];

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => s_cases.Count.ShouldBeGreaterThanOrEqualTo(34);

    [Theory]
    [MemberData(nameof(Names))]
    public void TryWrite_SharedCase_GivesItsBytesAndItsHash(string name)
    {
        JsonElement one = s_cases[name];
        JsonElement given = one.GetProperty("event");
        EventParts parts = PartsOf(given);
        RunName run = RunOf(Text(given, "run"));
        long number = given.GetProperty("number").GetInt64();
        byte[] key = Convert.FromHexString(Text(s_file, "key"));
        using EventHasher hasher = new(room => key.CopyTo(room));

        byte[]? form = FormOf(run, number, parts);
        bool isComparable = hasher.TryHash(run, number, parts.Content, out UInt128 hash);

        if (one.TryGetProperty("compared", out JsonElement compared) && !compared.GetBoolean())
        {
            form.ShouldBeNull();
            isComparable.ShouldBeFalse();
            return;
        }
        form.ShouldNotBeNull();
        if (one.TryGetProperty("bytes", out JsonElement bytes))
        {
            Convert.ToHexStringLower(form).ShouldBe(bytes.GetString());
        }
        else
        {
            form.Length.ShouldBe(one.GetProperty("length").GetInt32());
        }
        isComparable.ShouldBeTrue();
        hash.ToString("x32", CultureInfo.InvariantCulture).ShouldBe(Text(one, "hash"));
    }

    /// <summary>Two events that differ in one part have different forms.</summary>
    /// <remarks>
    /// <b>Why random inputs matter:</b> the letters of names, texts and bytes can meet in more ways than the cases show. The events have so little in them
    /// that two of them are often almost the same. That each length, count and flag is there, the comparison with the slow way shows.
    /// </remarks>
    [Fact]
    public void TryWrite_EventsThatDifferInOnePart_GivesDifferentBytes() =>
        Gen.Select(EventParts.Any, EventParts.Any, Gen.Int[0, 6])
            .Sample(
                (one, other, part) =>
                {
                    EventParts changed = part switch
                    {
                        0 => one with { PartitionKey = other.PartitionKey },
                        1 => one with { Fields = other.Fields },
                        2 => one with { Properties = other.Properties },
                        3 => one with { Annotations = other.Annotations },
                        4 => one with { Body = other.Body },
                        _ => one,
                    };
                    RunName run = RunOf(part == 5 ? Properties.OtherRun : Run);
                    long number = part == 6 ? 2 : 1;
                    if (part < 5 && one.IsSameAs(changed))
                    {
                        return;
                    }

                    byte[] form = FormOf(RunOf(Run), 1, one).ShouldNotBeNull();
                    byte[] another = FormOf(run, number, changed).ShouldNotBeNull();

                    form.ShouldNotBe(another);
                },
                iter: 20_000
            );

    /// <summary>The form is that of a second, slower way, whatever order the names come in.</summary>
    [Fact]
    public void TryWrite_AnyEventInAnyOrder_GivesTheBytesOfTheSlowWay() =>
        EventParts.Any.Sample(
            parts =>
            {
                EventParts turned = parts with { Properties = [.. parts.Properties.Reverse()] };
                byte[] slow = parts.SlowForm(Run, 5);
                FormOf(RunOf(Run), 5, parts).ShouldBe(slow);
                FormOf(RunOf(Run), 5, turned).ShouldBe(slow);
            },
            iter: 5_000
        );

    /// <summary>Texts and bytes that end just before, at and behind the end of the room in which small pieces are gathered.</summary>
    [Theory]
    [InlineData("a")]
    [InlineData("\u00E4")]
    [InlineData("\u20AC")]
    [InlineData("\U0001F600")]
    public void TryWrite_PiecesAroundTheRoom_GivesTheBytesOfTheSlowWay(string letter)
    {
        for (int length = 100; length < 540; length++)
        {
            string text = string.Concat(Enumerable.Repeat(letter, length));
            EventParts parts = new()
            {
                PartitionKey = text,
                Properties = [new NamedValue(text, ContentValue.FromBytes(new byte[length]))],
                Body = new byte[length],
            };

            FormOf(RunOf(Run), 1, parts).ShouldBe(parts.SlowForm(Run, 1), $"{length}");
        }
    }

    public static TheoryData<string> PlacesOfAText() =>
        ["key", "name of a field", "field", "name of a property", "property", "name of an annotation", "annotation"];

    /// <summary>A text with half of a pair is never mended, since two different ones would then look the same.</summary>
    [Theory]
    [MemberData(nameof(PlacesOfAText))]
    public void TryHash_HalfOfASurrogatePair_CannotBeCompared(string place)
    {
        using EventHasher hasher = new(RandomNumberGenerator.Fill);

        foreach (string half in (string[])["\uD83D", "\uDE00", "a\uD83Db", new string('a', 600) + "\uD83D"])
        {
            FormOf(RunOf(Run), 1, WithText(place, half)).ShouldBeNull();
            hasher.TryHash(RunOf(Run), 1, WithText(place, half).Content, out _).ShouldBeFalse();
        }

        hasher.TryHash(RunOf(Run), 1, WithText(place, "\uD83D\uDE00").Content, out _).ShouldBeTrue();
    }

    /// <summary>The bytes that such an event had left behind don't count for the next one.</summary>
    [Fact]
    public void TryHash_AfterAnEventThatCannotBeCompared_GivesTheSameHash()
    {
        using EventHasher hasher = new(RandomNumberGenerator.Fill);
        EventParts whole = EventParts.WithBody(1);
        hasher.TryHash(RunOf(Run), 1, whole.Content, out UInt128 before);

        // The key stands before the properties, so much is written before the half.
        EventParts half = new()
        {
            PartitionKey = new string('a', 2_000),
            Properties = [new NamedValue("p", ContentValue.FromText("\uD83D"))],
        };
        hasher.TryHash(RunOf(Run), 1, half.Content, out _).ShouldBeFalse();

        hasher.TryHash(RunOf(Run), 1, whole.Content, out UInt128 after);
        after.ShouldBe(before);
    }

    /// <summary>If nobody says whether a value was dropped, the event can't be compared.</summary>
    [Fact]
    public void TryWrite_NobodySaysWhetherAValueWasDropped_CannotBeCompared()
    {
        FormOf(RunOf(Run), 1, new EventParts { Dropped = default }).ShouldBeNull();
        FormOf(RunOf(Run), 1, new EventParts { Dropped = DroppedValues.Some }).ShouldBeNull();
        FormOf(RunOf(Run), 1, new EventParts { Dropped = DroppedValues.None }).ShouldNotBeNull();
    }

    /// <summary>Leaving a part out doesn't build, since the compiler asks for each required one.</summary>
    [Fact]
    public void EventContent_EachPart_IsRequired()
    {
        PropertyInfo[] parts = typeof(EventContent).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic);

        parts.Length.ShouldBe(7);
        parts.ShouldAllBe(part => part.IsDefined(typeof(RequiredMemberAttribute), false));
    }

    /// <summary>A time has a form only in whole milliseconds. A finer one would look like its neighbour.</summary>
    [Fact]
    public void TryWrite_TimeFinerThanAMillisecond_CannotBeCompared()
    {
        DateTimeOffset time = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        FormOf(RunOf(Run), 1, WithTime(time)).ShouldNotBeNull();
        FormOf(RunOf(Run), 1, WithTime(time.AddTicks(1))).ShouldBeNull();
        FormOf(RunOf(Run), 1, WithTime(DateTimeOffset.UnixEpoch.AddTicks(-1))).ShouldBeNull();
    }

    /// <summary>Another key gives other hashes, of an event and of a number alone.</summary>
    [Fact]
    public void TryHash_AnotherKey_GivesAnotherHash()
    {
        using EventHasher one = new(room => room.Fill(1));
        using EventHasher other = new(room => room.Fill(2));

        one.TryHash(RunOf(Run), 1, new EventParts().Content, out UInt128 hash);
        other.TryHash(RunOf(Run), 1, new EventParts().Content, out UInt128 another);

        hash.ShouldNotBe(another);
        one.HashNumber(RunOf(Run), 1).ShouldNotBe(other.HashNumber(RunOf(Run), 1));
    }

    private static EventParts WithTime(DateTimeOffset time) =>
        new() { Fields = [new NamedValue("creation-time", ContentValue.FromTime(time))] };

    private static EventParts WithText(string place, string text)
    {
        NamedValue asName = new(text, default);
        NamedValue asValue = new("p", ContentValue.FromText(text));
        return place switch
        {
            "key" => new EventParts { PartitionKey = text },
            "name of a field" => new EventParts { Fields = [asName] },
            "field" => new EventParts { Fields = [asValue] },
            "name of a property" => new EventParts { Properties = [asName] },
            "property" => new EventParts { Properties = [asValue] },
            "name of an annotation" => new EventParts { Annotations = [asName] },
            _ => new EventParts { Annotations = [asValue] },
        };
    }

    private static RunName RunOf(string digits) =>
        new(UInt128.Parse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture));

    /// <summary>The bytes that the hash gets, or null if the event can't be compared.</summary>
    private static byte[]? FormOf(RunName run, long number, EventParts parts)
    {
        List<byte> bytes = [];
        return new EventForm().TryWrite(run, number, parts.Content, new ListSink(bytes)) ? [.. bytes] : null;
    }

    // Each case has these. Without one, the test fails.
    private static string Text(JsonElement one, string key) => one.GetProperty(key).GetString()!;

    private static EventParts PartsOf(JsonElement one) =>
        new()
        {
            PartitionKey = one.GetProperty("partition_key").GetString(),
            Fields = GroupOf(one.GetProperty("fields")),
            Properties = GroupOf(one.GetProperty("properties")),
            Annotations = GroupOf(one.GetProperty("annotations")),
            Body =
                one.GetProperty("body").ValueKind is JsonValueKind.Null
                    ? null
                    : one.GetProperty("body").GetBytesFromBase64(),
            Dropped = one.GetProperty("dropped").GetArrayLength() > 0 ? DroppedValues.Some : DroppedValues.None,
        };

    private static NamedValue[] GroupOf(JsonElement group) =>
        [.. MembersOf(group).Select(one => new NamedValue(one.Key, ValueOf(MembersOf(one.Value).Single())))];

    private static Dictionary<string, JsonElement> MembersOf(JsonElement one) =>
        one.Deserialize<Dictionary<string, JsonElement>>().ShouldNotBeNull();

    private static ContentValue ValueOf(KeyValuePair<string, JsonElement> one) =>
        one.Key switch
        {
            "null" => default,
            "string" => ContentValue.FromText(one.Value.GetString()!), // It is a string by its kind.
            "long" => ContentValue.FromLong(one.Value.GetInt64()),
            "double" => ContentValue.FromDouble(
                BitConverter.UInt64BitsToDouble(
                    ulong.Parse(one.Value.GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture) // As above.
                )
            ),
            "bytes" => ContentValue.FromBytes(one.Value.GetBytesFromBase64()),
            "time" => ContentValue.FromTime(one.Value.GetDateTimeOffset()),
            _ => throw new InvalidOperationException($"No test knows the kind {one.Key}."),
        };

    private readonly struct ListSink(List<byte> all) : IFormSink
    {
        public void Append(ReadOnlySpan<byte> bytes) => all.AddRange(bytes);
    }
}
