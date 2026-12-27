using Shouldly;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.LiveMessages;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What each AMQP type becomes (EVENT-9 to EVENT-11, EVENT-13), written down from the specification's tables.</summary>
public sealed class LiveValuesTests
{
    /// <summary>A value as the bytes that a sender writes, and what a program gets, or null if the value is dropped.</summary>
    public static TheoryData<string, string?> Values { get; } =
        new()
        {
            { "40", "null" },
            { "41", "long 1" },
            { "42", "long 0" },
            { "56 00", "long 0" },
            { "56 01", "long 1" },
            { "56 02", null },
            { "50 FF", "long 255" },
            { "51 FF", "long -1" },
            { "60 FFFF", "long 65535" },
            { "61 FFFE", "long -2" },
            { "43", "long 0" },
            { "52 FF", "long 255" },
            { "70 FFFFFFFF", "long 4294967295" },
            { "54 80", "long -128" },
            { "71 FFFFFFFD", "long -3" },
            { "44", "long 0" },
            { "53 FF", "long 255" },
            { "80 7FFFFFFFFFFFFFFF", "long 9223372036854775807" },
            { "80 8000000000000000", null },
            { "80 FFFFFFFFFFFFFFFF", null },
            { "55 FE", "long -2" },
            { "81 8000000000000000", "long -9223372036854775808" },
            { "72 3FC00000", "double 3ff8000000000000" },
            { "72 80000000", "double 8000000000000000" },
            { "72 7F800000", "double 7ff0000000000000" },
            { "72 00000001", "double 36a0000000000000" },
            // A NaN's payload moves to the top of the wider one, and the sign stays.
            { "72 7FC12345", "double 7ff82468a0000000" },
            { "72 FFC12345", "double fff82468a0000000" },
            { "72 7F812345", "double 7ff02468a0000000" },
            { "82 3FB999999999999A", "double 3fb999999999999a" },
            { "82 7FF8000000000123", "double 7ff8000000000123" },
            { "82 8000000000000000", "double 8000000000000000" },
            { "73 00000041", "string A" },
            { "73 0000D7FF", "string \uD7FF" },
            { "73 0000D800", null },
            { "73 0000DFFF", null },
            { "73 0000E000", "string \uE000" },
            { "73 0000FFFF", "string \uFFFF" },
            { "73 00010000", null },
            { "73 80000041", null },
            { "83 0000000000000000", "string 1970-01-01T00:00:00.0000000Z" },
            { "83 000001A2874447B2", "string 2026-12-18T03:48:48.6900000Z" },
            { "83 0000E677D21FDBFF", "string 9999-12-31T23:59:59.9990000Z" },
            { "83 0000E677D21FDC00", null },
            { "83 7FFFFFFFFFFFFFFF", null },
            { "83 FFFFC77CEDD32800", "string 0001-01-01T00:00:00.0000000Z" },
            { "98 00112233445566778899AABBCCDDEEFF", "string 00112233-4455-6677-8899-aabbccddeeff" },
            { "A0 02 00FF", "bytes 00FF" },
            { "B0 00000000", "bytes " },
            { "A1 02 C3A9", "string é" },
            { "B1 00000001 61", "string a" },
            { "A1 00", "string " },
            { "A1 01 FF", null },
            { "A1 03 EDA080", null },
            { "A3 01 61", "string a" },
            { "A3 01 80", null },
            { "74 00000000", null },
            { "84 0000000000000000", null },
            { "94 00000000000000000000000000000000", null },
            { "45", null },
            { "C0 02 01 41", null },
            { "C1 01 00", null },
            { "E0 03 01 50 01", null },
            { "00 53 01 41", null },
            // What Spruit drops anyway it does not look into: a count that is too large, a key without a value, wrong text.
            { "C0 01 05", null },
            { "C1 02 01 41", null },
            { "C0 04 01 A1 01 FF", null },
        };

    [Theory]
    [MemberData(nameof(Values))]
    public void Read_AnApplicationProperty_GivesTheValueOrNamesTheKey(string bytes, string? expected)
    {
        EventHubsEvent found = ReadEvent(Annotations(), Properties(Text("k"), Hex(bytes), Text("next"), Hex("41")));

        Show(found.Properties).ShouldBe(expected is null ? ["next: long 1"] : [$"k: {expected}", "next: long 1"]);
        ShowDropped(found).ShouldBe(expected is null ? ["Property k"] : []);
    }

    [Theory]
    [MemberData(nameof(Values))]
    public void Read_AnAnnotation_GivesTheValueOrNamesTheKey(string bytes, string? expected)
    {
        EventHubsEvent found = ReadEvent(Annotations(Symbol("k"), Hex(bytes), Symbol("next"), Hex("41")));

        // A null annotation is left out without a word, since Capture stores nothing for it.
        Show(found.Annotations)
            .ShouldBe(expected is null or "null" ? ["next: long 1"] : [$"k: {expected}", "next: long 1"]);
        ShowDropped(found).ShouldBe(expected is null ? ["Annotation k"] : []);
    }

    /// <summary>The one conversion that depends on the place, and the three texts that Capture stores for a value that it lost.</summary>
    [Theory]
    [InlineData("83 FFFFC77CEDD327FF", null, "string 0001-01-01T00:00:00.0000000Z")]
    [InlineData("83 8000000000000000", null, "string 0001-01-01T00:00:00.0000000Z")]
    [InlineData("0001-01-01T00:00:00.0000000", null, "string 0001-01-01T00:00:00.0000000Z")]
    [InlineData("9999-12-31T23:59:59.9999999", null, null)]
    [InlineData("x cannot be converted to an Avro type", null, null)]
    public void Read_ATimeOrATextThatIsSpecial_DependsOnThePlace(string value, string? property, string? annotation)
    {
        byte[] bytes = value.StartsWith("83 ", StringComparison.Ordinal) ? Hex(value) : Text(value);

        EventHubsEvent found = ReadEvent(Annotations(Symbol("a"), bytes), Properties(Text("p"), bytes));

        Show(found.Properties).ShouldBe(property is null ? [] : [$"p: {property}"]);
        Show(found.Annotations).ShouldBe(annotation is null ? [] : [$"a: {annotation}"]);
        ShowDropped(found).ShouldBe(annotation is null ? ["Annotation a", "Property p"] : ["Property p"]);
    }

    /// <summary>EVENT-11: from the message's own section, the two ids are strings, whatever was sent.</summary>
    [Theory]
    [InlineData("A1 02 6964", "id")]
    [InlineData("A3 02 6964", "id")]
    [InlineData("53 2A", "42")]
    [InlineData("80 8000000000000000", "9223372036854775808")]
    [InlineData("80 FFFFFFFFFFFFFFFF", "18446744073709551615")]
    [InlineData("55 FE", "-2")]
    [InlineData("50 07", "7")]
    [InlineData("98 00112233445566778899AABBCCDDEEFF", "00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData("A0 02 0AFF", "0AFF")]
    [InlineData("A0 00", "")]
    [InlineData("A1 01 FF", null)]
    [InlineData("45", null)]
    [InlineData("41", null)]
    public void Read_AnIdOfTheMessage_IsAString(string bytes, string? expected)
    {
        byte[] id = Hex(bytes);

        EventHubsEvent found = ReadEvent(Annotations(), Fields(id, Null, Null, Null, Null, id));

        found.Fields.MessageId.ShouldBe(expected);
        found.Fields.CorrelationId.ShouldBe(expected);
        ShowDropped(found).ShouldBe(expected is null ? ["Field correlation-id", "Field message-id"] : []);
    }

    /// <summary>An annotation follows EVENT-9 whatever its name, so there a number is no id.</summary>
    [Fact]
    public void Read_AnIdFromAnAnnotation_HasToBeAString()
    {
        EventHubsEvent found = ReadEvent(
            Annotations(Symbol("message-id"), Hex("53 2A"), Symbol("correlation-id"), Text("c"))
        );

        found.Fields.MessageId.ShouldBeNull();
        found.Fields.CorrelationId.ShouldBe("c");
        ShowDropped(found).ShouldBe(["Field message-id"]);
    }
}
