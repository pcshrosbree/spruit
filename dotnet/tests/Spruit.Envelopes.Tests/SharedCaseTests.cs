using System.Text;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace Spruit.Envelopes.Tests;

/// <summary>The cases in <c>testdata/envelopes/read.json</c>, which both languages share.</summary>
public sealed class SharedCaseTests
{
    private static readonly JsonElement[] s_cases = JsonSerializer
        .Deserialize<JsonElement[]>(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "read.json"))
        )
        .ShouldNotBeNull();

    public static TheoryData<string> Names() => [.. s_cases.Select(one => Text(one, "name"))];

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => Names().Count.ShouldBeGreaterThanOrEqualTo(164);

    [Theory]
    [MemberData(nameof(Names))]
    public void Read_SharedCase_GivesWhatItSays(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        Properties properties = new();
        using JsonElement.ArrayEnumerator all = one.GetProperty("properties").EnumerateArray();
        foreach (JsonElement property in all)
        {
            properties[Text(property, "name")] = Value(property);
        }

        Envelope envelope = properties.Read(
            one.TryGetProperty("contentType", out JsonElement type) ? type.GetString() : null
        );

        (string Result, string? Reason) read = Said(envelope);
        read.ShouldBe(
            (Text(one, "result"), one.TryGetProperty("reason", out JsonElement reason) ? reason.GetString() : null)
        );
        if (one.TryGetProperty("closing", out JsonElement closing))
        {
            envelope.TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
            numbered.IsClosing.ShouldBe(closing.GetBoolean());
        }
    }

    private static string Text(JsonElement one, string key) => one.GetProperty(key).GetString().ShouldNotBeNull();

    private static EnvelopeProperty Value(JsonElement property)
    {
        if (property.TryGetProperty("text", out JsonElement text))
        {
            return EnvelopeProperty.FromText(text.GetString().ShouldNotBeNull());
        }
        if (property.TryGetProperty("bytes", out JsonElement bytes))
        {
            return EnvelopeProperty.FromBytes(Convert.FromHexString(bytes.GetString().ShouldNotBeNull()));
        }
        return property.TryGetProperty("null", out _) ? EnvelopeProperty.Absent : EnvelopeProperty.NotText;
    }

    /// <summary>The result and the reason in the words of the cases. At most one of the three methods may say yes.</summary>
    private static (string Result, string? Reason) Said(Envelope envelope)
    {
        bool isNumbered = envelope.TryGetNumbered(out _);
        bool isOther = envelope.TryGetOtherCloudEvent(out _);
        bool hasFailed = envelope.TryGetFailure(out EnvelopeFailure failure);
        new[] { isNumbered, isOther, hasFailed }.Count(yes => yes).ShouldBeLessThanOrEqualTo(1);
        return isNumbered ? ("ours", null)
            : isOther ? ("another-cloud-event", null)
            : hasFailed ? ("failed", Words(failure))
            : ("ordinary", null);
    }

    private static string Words(EnvelopeFailure failure) =>
        failure switch
        {
            EnvelopeFailure.TwoPrefixes => "two-prefixes",
            EnvelopeFailure.MissingField => "missing-field",
            EnvelopeFailure.NotText => "not-text",
            EnvelopeFailure.UnknownVersion => "unknown-version",
            EnvelopeFailure.WrongCheckValue => "wrong-check-value",
            EnvelopeFailure.WrongForm => "wrong-form",
            _ => throw new InvalidOperationException($"There is no {failure}."),
        };

    [Fact]
    public void BitByBit_NineDigits_IsTheKnownValue() =>
        Properties.BitByBit(Encoding.UTF8.GetBytes("123456789")).ShouldBe(0xE3069283);
}
