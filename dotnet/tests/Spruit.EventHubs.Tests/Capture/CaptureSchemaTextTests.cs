using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// Which schema a file has. The shared cases hold most of the rules; what is here goes through each part of the schema, and
/// through more ways in which a text is no JSON that every program reads in the same way.
/// </summary>
public sealed class CaptureSchemaTextTests
{
    /// <summary>Where the text starts, for the errors.</summary>
    private const int Start = 42;

    private const string Observed = """
        {"type":"record","name":"EventData","namespace":"Microsoft.ServiceBus.Messaging","fields":[
        {"name":"SequenceNumber","type":"long"},{"name":"Offset","type":"string"},{"name":"EnqueuedTimeUtc","type":"string"},
        {"name":"SystemProperties","type":{"type":"map","values":["long","double","string","bytes"]}},
        {"name":"Properties","type":{"type":"map","values":["long","double","string","bytes","null"]}},
        {"name":"Body","type":["null","bytes"]}]}
        """;

    /// <summary>The types in the schema that are a name: where they are, and the name.</summary>
    private static readonly (string Path, string Name)[] s_namedTypes =
    [
        ("fields/0/type", "long"),
        ("fields/1/type", "string"),
        ("fields/2/type", "string"),
        ("fields/3/type/values/0", "long"),
        ("fields/3/type/values/1", "double"),
        ("fields/3/type/values/2", "string"),
        ("fields/3/type/values/3", "bytes"),
        ("fields/4/type/values/0", "long"),
        ("fields/4/type/values/1", "double"),
        ("fields/4/type/values/2", "string"),
        ("fields/4/type/values/3", "bytes"),
        ("fields/4/type/values/4", "null"),
        ("fields/5/type/0", "null"),
        ("fields/5/type/1", "bytes"),
    ];

    /// <summary>
    /// Every logical type that Avro 1.12 defines, with the type that it needs. The schemas have no <c>int</c> and no
    /// <c>fixed</c>. The last two are not Avro's: names are compared character by character.
    /// </summary>
    private static readonly (string Logical, string On)[] s_logicalTypes =
    [
        ("decimal", "bytes"),
        ("big-decimal", "bytes"),
        ("uuid", "string"),
        ("date", "int"),
        ("time-millis", "int"),
        ("time-micros", "long"),
        ("timestamp-millis", "long"),
        ("timestamp-micros", "long"),
        ("timestamp-nanos", "long"),
        ("local-timestamp-millis", "long"),
        ("local-timestamp-micros", "long"),
        ("local-timestamp-nanos", "long"),
        ("duration", "fixed"),
        ("UUID", "none"),
        ("made-up", "none"),
    ];

    private static CaptureSchema Identify(string text) =>
        CaptureSchemaText.Identify(new CaptureHeader(text, Start, CaptureCodec.Null, default, 0));

    private static void ShouldBeRefused(string text, CaptureError error)
    {
        CaptureFormatException refusal = Should.Throw<CaptureFormatException>(() => Identify(text), text);
        (refusal.Error, refusal.Offset, refusal.InnerException).ShouldBe((error, Start, null), text);
    }

    private static void ShouldBeUnexpected(JsonNode schema) =>
        ShouldBeRefused(schema.ToJsonString(), CaptureError.UnexpectedSchema);

    /// <summary>The observed schema with the value at <paramref name="path"/> replaced.</summary>
    private static JsonNode With(string path, JsonNode? value)
    {
        JsonNode schema = Parse(Observed);
        (JsonNode parent, string last) = Find(schema, path);
        if (parent is JsonArray items)
        {
            items[Index(last)] = value;
        }
        else
        {
            parent[last] = value;
        }
        return schema;
    }

    /// <summary>What holds the value at <paramref name="path"/>, and the last part of the path.</summary>
    private static (JsonNode Parent, string Last) Find(JsonNode schema, string path)
    {
        string[] parts = path.Split('/');
        JsonNode parent = schema;
        foreach (string part in parts[..^1])
        {
            parent = (parent is JsonArray items ? items[Index(part)] : parent[part])
                ?? throw new ArgumentException($"Nothing is at {path}.", nameof(path));
        }
        return (parent, parts[^1]);
    }

    private static JsonNode Parse(string text) =>
        JsonNode.Parse(text) ?? throw new ArgumentException("The text is JSON's null.", nameof(text));

    private static int Index(string part) => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The paths to all values in <paramref name="value"/>, without itself.</summary>
    private static IEnumerable<string> Paths(JsonNode? value, string here = "")
    {
        IEnumerable<(string Name, JsonNode? Inner)> inner = value switch
        {
            JsonArray items => items.Select((item, i) => ($"{i}", item)),
            JsonObject members => members.Select(member => (member.Key, member.Value)),
            _ => [],
        };
        return inner.SelectMany(x => Paths(x.Inner, $"{here}{x.Name}/").Prepend($"{here}{x.Name}"));
    }

    [Fact]
    public void Identify_EachExpectedSchema_IsToldApart()
    {
        Identify(Observed).ShouldBe(CaptureSchema.Observed);
        JsonNode documented = Parse(Observed);
        Find(documented, "fields/4/type/values/4").Parent.AsArray().RemoveAt(4);
        Identify(documented.ToJsonString()).ShouldBe(CaptureSchema.Documented);
    }

    /// <summary>Every value in the schema counts: none can be another text, a number, or of another kind.</summary>
    [Fact]
    public void Identify_AnyValueReplaced_IsUnexpected()
    {
        string[] paths = [.. Paths(JsonNode.Parse(Observed))];
        paths.Length.ShouldBe(37);
        foreach (string path in paths)
        {
            foreach (string other in (string[])["\"other\"", "1", "[]", "{}", "null"])
            {
                ShouldBeUnexpected(With(path, JsonNode.Parse(other)));
            }
        }
        foreach (string whole in (string[])["\"other\"", "1", "[]", "{}", "null"])
        {
            ShouldBeRefused(whole, CaptureError.UnexpectedSchema);
        }
    }

    /// <summary>Without the last member of the Properties union it is the documented schema, so that one is left out.</summary>
    [Fact]
    public void Identify_AnyMemberOrItemMissing_IsUnexpected()
    {
        foreach (string path in Paths(JsonNode.Parse(Observed)).Where(path => path is not "fields/4/type/values/4"))
        {
            JsonNode schema = Parse(Observed);
            (JsonNode parent, string last) = Find(schema, path);
            if (parent is JsonArray items)
            {
                items.RemoveAt(Index(last));
            }
            else
            {
                parent.AsObject().Remove(last).ShouldBeTrue(path);
            }
            ShouldBeUnexpected(schema);
        }
    }

    [Fact]
    public void Identify_FullNameInName_CountsWithoutTheNamespace()
    {
        foreach (string beside in (string[])["\"another\"", "5", "\"\""])
        {
            JsonNode schema = With("name", "Microsoft.ServiceBus.Messaging.EventData");
            schema["namespace"] = JsonNode.Parse(beside);
            Identify(schema.ToJsonString()).ShouldBe(CaptureSchema.Observed);
        }
    }

    /// <summary>With a dot in it, a name is a full one, whatever the namespace would add.</summary>
    [Fact]
    public void Identify_AnotherFullName_IsUnexpected()
    {
        JsonNode split = With("name", "Messaging.EventData");
        split["namespace"] = "Microsoft.ServiceBus";
        ShouldBeUnexpected(split);
        ShouldBeUnexpected(With("name", ".EventData"));
        ShouldBeUnexpected(With("name", "Microsoft.ServiceBus.Messaging.EventData."));
    }

    /// <summary>An attribute counts only where the rule names it, so the others in the object do nothing.</summary>
    [Fact]
    public void Identify_TypeAsAnObject_CountsAsTheNameInIt()
    {
        foreach ((string path, string name) in s_namedTypes)
        {
            JsonObject type = new() { ["type"] = name };
            Identify(With(path, type).ToJsonString()).ShouldBe(CaptureSchema.Observed, path);
            JsonObject more = new()
            {
                ["type"] = name,
                ["fields"] = 5,
                ["values"] = 5,
                ["name"] = 5,
            };
            Identify(With(path, more).ToJsonString()).ShouldBe(CaptureSchema.Observed, path);
            ShouldBeUnexpected(With(path, new JsonObject { ["type"] = name is "long" ? "string" : "long" }));
            ShouldBeUnexpected(With(path, new JsonObject { ["type"] = new JsonObject { ["type"] = name } }));
        }
    }

    [Theory]
    [InlineData("fields/3/type", "\"map\"")]
    [InlineData("fields/3/type", """{"type":{"type":"map","values":["long","double","string","bytes"]}}""")]
    [InlineData("fields/3/type", """{"type":"array","values":["long","double","string","bytes"]}""")]
    [InlineData("fields/3/type/values", "\"long\"")]
    [InlineData("fields/5/type", """{"type":["null","bytes"]}""")]
    [InlineData("fields/0/type", """["long"]""")]
    public void Identify_MapOrUnionInAnotherForm_IsUnexpected(string path, string type)
    {
        ShouldBeUnexpected(With(path, JsonNode.Parse(type)));
    }

    [Fact]
    public void Identify_LogicalType_CountsOnTheTypeThatItIsFor()
    {
        foreach ((string path, string name) in s_namedTypes)
        {
            foreach ((string logical, string on) in s_logicalTypes)
            {
                JsonNode schema = With(path, new JsonObject { ["type"] = name, ["logicalType"] = logical });
                if (string.Equals(on, name, StringComparison.Ordinal))
                {
                    ShouldBeUnexpected(schema);
                }
                else
                {
                    Identify(schema.ToJsonString()).ShouldBe(CaptureSchema.Observed, $"{logical} at {path}");
                }
            }
        }
    }

    [Theory]
    [InlineData("fields/0/logicalType")]
    [InlineData("fields/3/type/logicalType")]
    public void Identify_LogicalTypeOnAFieldOrAMap_IsIgnored(string path)
    {
        Identify(With(path, "timestamp-millis").ToJsonString()).ShouldBe(CaptureSchema.Observed);
    }

    /// <summary>Each is put into an attribute that does not count, where nothing but the rules on JSON can refuse it.</summary>
    [Theory]
    [InlineData("""{"a":1,"a":1}""")]
    [InlineData("""{"a":1,"b":2,"\u0061":3}""")]
    [InlineData("""[{"x":{"a":1,"a":2}}]""")]
    [InlineData("""{"":1,"":2}""")]
    [InlineData(
        """
        "\ud800"
        """
    )]
    [InlineData(
        """
        "\udc00"
        """
    )]
    [InlineData(
        """
        "\ud800x"
        """
    )]
    [InlineData(
        """
        "\ud800\n"
        """
    )]
    [InlineData(
        """
        "\ud800\ud800"
        """
    )]
    [InlineData(
        """
        "\udc00\ud800"
        """
    )]
    [InlineData("""["\ud800"]""")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"x":{"y":"\ud800"}}""")]
    [InlineData("[1,]")]
    [InlineData("""{"a":1,}""")]
    [InlineData("[1 /* no */]")]
    [InlineData("01")]
    [InlineData("1.")]
    [InlineData("+1")]
    [InlineData("1e")]
    [InlineData("NaN")]
    [InlineData("True")]
    [InlineData("'a'")]
    [InlineData("\"a\nb\"")]
    [InlineData("\"a\u001fb\"")]
    [InlineData("\u00A01")]
    [InlineData("\u000C1")]
    public void Identify_ValueThatIsNotAllowed_IsInvalid(string value)
    {
        ShouldBeRefused(WithAttribute(value), CaptureError.InvalidSchema);
    }

    [Theory]
    [InlineData("""{"a":{"a":1},"A":[{"a":1},{"a":1}]}""")]
    [InlineData(
        """
        "\ud7ff\ue000\ud800\udc00\udbff\udfff"
        """
    )]
    [InlineData(
        """
        "\"\\\/\b\f\n\r\t"
        """
    )]
    [InlineData("1e400")]
    [InlineData("-0.50E-999999")]
    [InlineData("[ ]")]
    [InlineData("\"\u007F\"")]
    public void Identify_ValueThatIsAllowed_IsPassedOver(string value)
    {
        Identify(WithAttribute(value)).ShouldBe(CaptureSchema.Observed);
    }

    /// <summary>The record's object is the first level.</summary>
    [Fact]
    public void Identify_Nesting_IsAllowedUpTo64Levels()
    {
        Identify(WithAttribute(Nested("[", "]", 63))).ShouldBe(CaptureSchema.Observed);
        ShouldBeRefused(WithAttribute(Nested("[", "]", 64)), CaptureError.InvalidSchema);
        Identify(WithAttribute(Nested("{\"a\":", "}", 63))).ShouldBe(CaptureSchema.Observed);
        ShouldBeRefused(WithAttribute(Nested("{\"a\":", "}", 64)), CaptureError.InvalidSchema);
        ShouldBeRefused(Nested("[", "]", 1_000_000), CaptureError.InvalidSchema);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("{")]
    [InlineData(Observed + "{}")]
    [InlineData("\uFEFF" + Observed)]
    public void Identify_TextThatIsNoJson_IsInvalid(string text)
    {
        ShouldBeRefused(text, CaptureError.InvalidSchema);
    }

    /// <summary>The header is read first here, with the codec before the schema, so that the place is a real one.</summary>
    [Theory]
    [InlineData("""{"type":"another"}""", (int)CaptureError.UnexpectedSchema)]
    [InlineData("""{"type":""", (int)CaptureError.InvalidSchema)]
    public void Identify_RefusedSchemaOfAFile_IsPlacedWhereItsTextStarts(string text, int error)
    {
        byte[] file = Header(Entry(CodecKey, "deflate"), Entry(SchemaKey, text));
        CaptureFormatException refusal = Should.Throw<CaptureFormatException>(() =>
            CaptureSchemaText.Identify(CaptureHeader.Read(CaptureWindow.Whole(file), CaptureLimits.Default))
        );
        int start = file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text));
        (refusal.Error, refusal.Offset).ShouldBe(((CaptureError)error, start));
    }

    [Theory]
    [InlineData("""{"secret":1}""")]
    [InlineData("secret")]
    public void Identify_Error_DoesNotQuoteTheText(string text)
    {
        Should.Throw<CaptureFormatException>(() => Identify(text)).ToString().ShouldNotContain("secret");
    }

    private static string WithAttribute(string value) => $"{Observed.TrimEnd()[..^1]},\"sample\":{value}}}";

    private static string Nested(string open, string close, int levels)
    {
        // An object needs a value inside, which an array may do without.
        string inside = open is "[" ? "" : "1";
        return string.Concat(Enumerable.Repeat(open, levels))
            + inside
            + string.Concat(Enumerable.Repeat(close, levels));
    }
}
