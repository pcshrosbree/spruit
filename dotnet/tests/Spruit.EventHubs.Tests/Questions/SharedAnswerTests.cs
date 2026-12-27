using System.Globalization;
using System.Text;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>The answers in <c>testdata/hub-answers/range.json</c>, which both languages share.</summary>
public sealed class SharedAnswerTests
{
    private static readonly JsonElement[] s_cases = JsonSerializer
        .Deserialize<JsonElement[]>(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "hub-answers", "range.json"))
        )
        .ShouldNotBeNull();

    public static TheoryData<string> Names() => [.. s_cases.Select(one => Text(one, "name"))];

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => Names().Count.ShouldBeGreaterThanOrEqualTo(119);

    [Theory]
    [MemberData(nameof(Names))]
    public void Read_SharedCase_GivesWhatItSays(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        JsonElement asked = one.GetProperty("asked");
        RangeQuestion question = new(
            "example.servicebus.windows.net",
            Text(asked, "hub"),
            Text(asked, "group"),
            Text(asked, "partition")
        );

        RangeAnswer? answer = RangeBody.Read(Encoding.UTF8.GetBytes(Text(one, "body")), question);

        answer.ShouldBe(Expected(one.GetProperty("result")));
    }

    private static string Text(JsonElement one, string key) => one.GetProperty(key).GetString().ShouldNotBeNull();

    private static RangeAnswer? Expected(JsonElement result)
    {
        if (result.ValueKind is JsonValueKind.Null)
        {
            return null;
        }
        if (result.ValueKind is JsonValueKind.String)
        {
            result.GetString().ShouldBe("never-had-an-event");
            return new RangeAnswer(null);
        }
        DateTimeOffset time = DateTimeOffset.ParseExact(
            Text(result, "time"),
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal
        );
        return new RangeAnswer(
            new PartitionRange(
                result.GetProperty("oldest").GetInt64(),
                result.GetProperty("newest").GetInt64(),
                Text(result, "offset"),
                time
            )
        );
    }
}
