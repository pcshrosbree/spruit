using System.Text.Json;
using Shouldly;
using Spruit.Envelopes.Writing;
using Xunit;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>The cases in <c>testdata/envelopes/write.json</c>, which both languages share.</summary>
public sealed class SharedWriteCaseTests
{
    private static readonly JsonElement[] s_cases = JsonSerializer
        .Deserialize<JsonElement[]>(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "write.json"))
        )
        .ShouldNotBeNull();

    public static TheoryData<string> Names() =>
        [.. s_cases.Select(one => one.GetProperty("name").GetString().ShouldNotBeNull())];

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => Names().Count.ShouldBeGreaterThanOrEqualTo(136);

    [Theory]
    [MemberData(nameof(Names))]
    public void Write_SharedCase_GivesWhatItSays(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        JsonElement given = one.GetProperty("given");
        EnvelopeDetails details = new()
        {
            // Leaving out what is required is one of the cases.
            Type = Text(given, "type")!, // As above.
            Source = Text(given, "source")!, // As above.
            Id = Text(given, "id"),
            PartitionKey = Text(given, "partitionkey"),
            ContentType = Text(given, "contentType"),
            Attributes = given.TryGetProperty("attributes", out JsonElement attributes) ? Texts(attributes) : null,
        };
        Dictionary<string, string> own = given.TryGetProperty("properties", out JsonElement properties)
            ? Texts(properties)
            : new(StringComparer.Ordinal);

        Refusal? refusal = EventRules.Refuse(
            details,
            own.Select(each => KeyValuePair.Create(each.Key, (object?)each.Value))
        );

        if (one.TryGetProperty("refused", out JsonElement refused))
        {
            refusal.ShouldNotBeNull();
            (refusal.Value.Name, Words(refusal.Value.Reason)).ShouldBe(
                (Text(refused, "field"), Text(refused, "reason"))
            );
            return;
        }
        refusal.ShouldBeNull();
        RunPlace place = new()
        {
            Run = Text(one, "run").ShouldNotBeNull(),
            Number = one.GetProperty("sequence").GetInt64(),
            Confirmed = EnvelopeWriter.Padded(one.GetProperty("confirmed").GetInt64()),
        };
        foreach ((string written, string text) in EnvelopeWriter.Write(details, place))
        {
            own.Add(written, text);
        }
        using JsonElement.ArrayEnumerator wanted = one.GetProperty("properties").EnumerateArray();
        own.ShouldBe(
            wanted.ToDictionary(
                each => Text(each, "name").ShouldNotBeNull(),
                each => Text(each, "text").ShouldNotBeNull(),
                StringComparer.Ordinal
            ),
            ignoreOrder: true
        );
    }

    private static string? Text(JsonElement one, string key) =>
        one.TryGetProperty(key, out JsonElement value) ? value.GetString() : null;

    private static Dictionary<string, string> Texts(JsonElement one)
    {
        using JsonElement.ObjectEnumerator all = one.EnumerateObject();
        return all.ToDictionary(
            each => each.Name,
            each => each.Value.GetString().ShouldNotBeNull(),
            StringComparer.Ordinal
        );
    }

    private static string Words(RefusalReason reason) =>
        reason switch
        {
            RefusalReason.Empty => "empty",
            RefusalReason.ForbiddenCharacter => "forbidden-character",
            RefusalReason.AboveTheBasicPlane => "above-the-basic-plane",
            RefusalReason.ReadsAsAnError => "reads-as-an-error",
            RefusalReason.WrongFormat => "wrong-format",
            RefusalReason.OtherMode => "other-mode",
            RefusalReason.NameNotAllowed => "name-not-allowed",
            _ => throw new InvalidOperationException($"There is no {reason}."),
        };
}
