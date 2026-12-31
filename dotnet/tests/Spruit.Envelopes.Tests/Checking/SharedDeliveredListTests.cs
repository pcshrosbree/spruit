using System.Text.Json;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>The lists of events in <c>testdata/envelopes/delivered.jsonl</c>, which both languages share.</summary>
public sealed class SharedDeliveredListTests
{
    private static readonly string[] s_lists = File.ReadAllLines(
        Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "delivered.jsonl")
    );

    public static TheoryData<int> Lines() => [.. Enumerable.Range(1, s_lists.Length)];

    [Fact]
    public void Lines_OfTheSharedLists_AreAllThere() => s_lists.Length.ShouldBeGreaterThanOrEqualTo(1);

    [Theory]
    [MemberData(nameof(Lines))]
    public void Take_SharedList_GivesWhatItSays(int line)
    {
        JsonElement list = JsonSerializer.Deserialize<JsonElement>(s_lists[line - 1]);
        using EventCheck check = new(
            list.GetProperty("holes").GetInt32(),
            list.GetProperty("runs").GetInt32(),
            list.GetProperty("events").GetInt32(),
            room => room.Fill((byte)line)
        );
        List<Finding> findings = [];
        int step = 0;
        foreach (JsonElement one in list.GetProperty("steps").Deserialize<JsonElement[]>().ShouldNotBeNull())
        {
            step++;
            JsonElement given = one.GetProperty("event");
            JsonElement gives = one.GetProperty("gives");

            Verdict verdict = check.Take(
                SharedCheckListTests.StepOf(given, line).Read(),
                PartsOf(given).Content,
                0,
                findings
            );

            List<string> said = [.. findings.Select(Said.Text), Said.Text(verdict.Answer)];
            said.ShouldBe(Said.Wanted(gives), $"step {step}: {one}");
            verdict.IsDelivered.ShouldBe(gives.GetProperty("delivered").GetBoolean(), $"step {step}: {one}");
        }
        step.ShouldBeGreaterThan(0);
        JsonElement counts = list.GetProperty("counts");
        SharedCheckListTests.Counts(check.Numbers).ShouldBe(SharedCheckListTests.WantedCounts(counts));
        check.Repeats.ShouldBe(counts.GetProperty("repeats").GetInt64());
        check.NotCompared.ShouldBe(counts.GetProperty("not-compared").GetInt64());
    }

    private static EventParts PartsOf(JsonElement given)
    {
        if (given.ValueKind is JsonValueKind.String)
        {
            return new EventParts();
        }
        bool isDropped = given.TryGetProperty("dropped", out JsonElement dropped) && dropped.GetBoolean();
        return EventParts.WithBody(given.GetProperty("content").GetInt32()) with
        {
            Dropped = isDropped ? DroppedValues.Some : DroppedValues.None,
        };
    }
}
