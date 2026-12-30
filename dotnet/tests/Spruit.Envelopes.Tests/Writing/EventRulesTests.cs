using System.Diagnostics;
using System.Text;
using CsCheck;
using Shouldly;
using Spruit.Envelopes.Writing;
using Xunit;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>What the shared cases can't show of ENV-8: the order of all reasons and names, half pairs, and values that are no texts.</summary>
public sealed class EventRulesTests
{
    private const string High = "\ud83d";
    private const string Low = "\ude00";

    private static readonly string[] s_texts =
    [
        "a",
        "a",
        "a",
        "",
        "/plant-7/line 2",
        "pump-\u00e9",
        "a\u0007",
        "\u0085",
        "\ufffe",
        "\ufdd0",
        "\ud83d\ude00",
        "\ud83f\udfff",
        High,
        Low,
        Low + High,
        "x cannot be converted to an Avro type",
        "xcannot be converted to an Avro type",
        "0001-01-01T00:00:00.0000000",
        "9999-12-31T23:59:59.9999999",
        "2026-12-29T19:00:00Z",
        "urn:a",
        "urn:a#b",
        "\ud83d\ude00\u0007",
        "\ufffd",
    ];

    private static readonly string[] s_contentTypes =
    [
        "application/json",
        "application/json",
        "text/plain; charset=utf-8",
        "",
        "text",
        "text/plain;",
        "application/cloudevents+json",
        "Application/CloudEvents",
        "application/cloudevents; charset=utf-8",
        "application/cloudevents" + High,
        "text/plain\u0001",
        "text/plain;a=\"\ud83d\ude00\"",
    ];

    private static readonly string[] s_attributes =
    [
        "subject",
        "time",
        "dataschema",
        "traceparent",
        "a1",
        "source",
        "id",
        "specversion",
        "data",
        "sequence",
        "sequencetype",
        "spruitnumber",
        "datacontenttype",
        "spruitrun",
        "spruitnew",
        "Upper",
        "a-b",
        "",
        "\u00e9",
        "\uffee",
        "\ud83d\ude00",
    ];

    private static readonly string[] s_properties =
    [
        "temperature",
        "content-type",
        "content-type",
        "Content-Type",
        "cloudEvents:type",
        "cloudEvents_x",
        "ce_",
        "ce_\uffee",
        "ce_\ud83d\ude00",
        "ce",
        "CE_type",
        "cloudevents:type",
    ];

    private static EnvelopeDetails Good(IReadOnlyDictionary<string, string>? attributes = null) =>
        new()
        {
            Type = "com.example.reading",
            Source = "/plant-7/line-2",
            Attributes = attributes,
        };

    [Fact]
    public void Refuse_AnythingAtAll_IsTheSameInBothWays()
    {
        Gen<string> text = One.Of(s_texts);
        Gen<string?> maybe = Gen.OneOf(
            Gen.Const((string?)null),
            Gen.Const((string?)"a"),
            text.Select(one => (string?)one)
        );
        Gen<EnvelopeDetails> details = Gen.Select(
            maybe,
            maybe,
            maybe,
            maybe,
            Gen.OneOf(Gen.Const((string?)null), One.Of(s_contentTypes).Select(one => (string?)one)),
            Gen.Dictionary(One.Of(s_attributes), text)[0, 3],
            (type, source, id, key, contentType, attributes) =>
                new EnvelopeDetails
                {
                    Type = type!, // A program can leave it out, whatever the compiler says.
                    Source = source!, // As above.
                    Id = id,
                    PartitionKey = key,
                    ContentType = contentType,
                    Attributes = attributes,
                }
        );
        Gen<Dictionary<string, object?>> own = Gen.Dictionary(
            One.Of(s_properties),
            One.Of(s_contentTypes).Select(one => (object?)one)
        )[0, 3];
        int[] seen = new int[Enum.GetValues<RefusalReason>().Length + 1];

        Gen.Select(details, own)
            .Sample(
                (given, properties) =>
                {
                    Refusal? refusal = EventRules.Refuse(given, properties);

                    refusal.ShouldBe(SecondWay.Refuse(given, properties));
                    Interlocked.Increment(ref seen[refusal is { } one ? (int)one.Reason : ^1]);
                },
                iter: 200_000
            );

        seen.ShouldAllBe(count => count > 100);
    }

    /// <summary>In UTF-8, U+FFEE comes before U+1F600. In .NET's own order, it is the other way round.</summary>
    [Fact]
    public void Refuse_TwoNamesWithOneReason_NamesTheFirstByItsBytes()
    {
        Dictionary<string, string> attributes = new(StringComparer.Ordinal)
        {
            ["\ud83d\ude00"] = "a",
            ["\uffee"] = "a",
            ["\uffeeb"] = "a",
        };
        EventRules.Refuse(Good(attributes), null).ShouldBe(new Refusal(RefusalReason.NameNotAllowed, "\uffee"));

        // A name with half of a pair comes before all others, wherever it stands.
        const string Half = "\ufffd" + High;
        attributes[Half] = "a";
        EventRules.Refuse(Good(attributes), null).ShouldBe(new Refusal(RefusalReason.NameNotAllowed, Half));
        EventRules
            .Refuse(Good(), [new("ce_" + Half, null), new("ce_a", null)])
            .ShouldBe(new Refusal(RefusalReason.NameNotAllowed, "ce_" + Half));
    }

    [Fact]
    public void IsBefore_AnyWholeNames_IsTheOrderOfTheirBytes()
    {
        Gen<string> name = One.Of(
                "a",
                "b",
                "\u00e9",
                "\ud7ff",
                "\ue000",
                "\uffee",
                "\ud800\udc00",
                "\ud83d\ude00",
                "\ud83d\ude01"
            )
            .Array[0, 4]
            .Select(some => string.Concat(some));

        Gen.Select(name, name)
            .Sample(
                (one, other) =>
                    NameOrder
                        .IsBefore(one, other)
                        .ShouldBe(
                            Encoding.UTF8.GetBytes(one).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(other)) < 0
                        )
            );
    }

    /// <summary>
    /// One long name, which stays the first, and many short ones. If each of them went through the long one again, that would be 50 billion
    /// characters, and take far longer than the limit here.
    /// </summary>
    [Fact]
    public void Refuse_ManyNamesBesideALongOne_GoesThroughEachOnce()
    {
        List<KeyValuePair<string, object?>> properties = [new("ce_" + new string('a', 500_000), null)];
        for (int i = 0; i < 100_000; i++)
        {
            properties.Add(new($"ce_b{i}", null));
        }
        long begun = Stopwatch.GetTimestamp();

        Refusal? refusal = EventRules.Refuse(Good(), properties);

        refusal.ShouldBe(new Refusal(RefusalReason.NameNotAllowed, properties[0].Key));
        Stopwatch.GetElapsedTime(begun).ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    /// <summary>These texts can't stand in an attribute of a test, since it keeps them in UTF-8.</summary>
    [Fact]
    public void Refuse_HalfOfAPair_IsAForbiddenCharacter()
    {
        string[] keys = ["a" + High, Low + "a", Low + High, High + High + Low];
        foreach (string key in keys)
        {
            EnvelopeDetails details = new()
            {
                Type = "a",
                Source = "a",
                PartitionKey = key,
            };

            EventRules.Refuse(details, null).ShouldBe(new Refusal(RefusalReason.ForbiddenCharacter, "partitionkey"));
        }
    }

    [Fact]
    public void Refuse_ContentTypePropertyInBytes_IsTheOtherModeToo()
    {
        byte[] mode = Encoding.UTF8.GetBytes("\tapplication/CLOUDEVENTS+json");
        object?[] values = [mode, new ArraySegment<byte>(mode), new Memory<byte>(mode), new ReadOnlyMemory<byte>(mode)];
        foreach (object? value in values)
        {
            Refusal? refusal = EventRules.Refuse(Good(), [KeyValuePair.Create("content-type", value)]);

            refusal.ShouldBe(new Refusal(RefusalReason.OtherMode, "content-type"));
        }

        object?[] others = [null, 7, new byte[] { 0xFF }, (byte[])[.. mode, 0xFF], "application/json"];
        foreach (object? other in others)
        {
            EventRules.Refuse(Good(), [KeyValuePair.Create("content-type", other)]).ShouldBeNull();
        }
    }

    [Fact]
    public void Refuse_PropertyWithoutAName_Throws() =>
        Should
            .Throw<ArgumentException>(() => EventRules.Refuse(Good(), [new KeyValuePair<string, object?>(null!, "a")]))
            .ParamName.ShouldBe("properties");

    [Fact]
    public void Refuse_AttributeWithoutAValue_Throws()
    {
        Dictionary<string, string> attributes = new(StringComparer.Ordinal) { ["subject"] = null! };

        Should
            .Throw<ArgumentException>(() => EventRules.Refuse(Good(attributes), null))
            .ParamName.ShouldBe("attributes");
    }
}
