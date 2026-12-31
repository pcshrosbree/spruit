using System.Text.Json;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>The lists of events in <c>testdata/envelopes/check.jsonl</c>, which both languages share.</summary>
public sealed class SharedCheckListTests
{
    private static readonly string[] s_lists = File.ReadAllLines(
        Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "check.jsonl")
    );

    /// <summary>What a list says was counted, in the order of <see cref="Counts"/>.</summary>
    private static readonly string[] s_counts =
    [
        "ordinary",
        "cloud-event",
        "failed",
        "new",
        "came-before",
        "cannot-tell",
        "forgotten",
    ];

    public static TheoryData<int> Lines() => [.. Enumerable.Range(1, s_lists.Length)];

    [Fact]
    public void Lines_OfTheSharedLists_AreAllThere() => s_lists.Length.ShouldBeGreaterThanOrEqualTo(111);

    [Theory]
    [MemberData(nameof(Lines))]
    public void Take_SharedList_GivesWhatItSays(int line)
    {
        JsonElement list = JsonSerializer.Deserialize<JsonElement>(s_lists[line - 1]);
        JsonElement[] steps = list.GetProperty("steps").Deserialize<JsonElement[]>().ShouldNotBeNull();
        steps.ShouldNotBeEmpty();
        foreach (bool asBytes in (bool[])[false, true])
        {
            PartitionCheck check = new(list.GetProperty("holes").GetInt32(), list.GetProperty("runs").GetInt32());
            List<Finding> findings = [];
            for (int i = 0; i < steps.Length; i++)
            {
                // Which reason a failed event has is for the test to choose, so each gets another one.
                Step step = StepOf(steps[i].GetProperty("event"), line + i);

                List<string> said = check.Play(step, findings, asBytes);

                said.ShouldBe(Said.Wanted(steps[i].GetProperty("gives")), $"step {i + 1}: {steps[i]}");
            }
            long[] wanted = WantedCounts(list.GetProperty("counts"));
            Counts(check).ShouldBe(wanted);
            check.Ours.ShouldBe(wanted[3] + wanted[4] + wanted[5]);
        }
    }

    internal static long[] WantedCounts(JsonElement counts) =>
        [.. s_counts.Select(key => counts.GetProperty(key).GetInt64())];

    internal static long[] Counts(PartitionCheck check) =>
        [
            check.Ordinary,
            check.OtherCloudEvents,
            check.Failed,
            check.New,
            check.CameBefore,
            check.CannotTell,
            check.Forgotten,
        ];

    internal static Step StepOf(JsonElement one, int reason)
    {
        if (one.ValueKind is JsonValueKind.String)
        {
            return one.GetString() switch
            {
                "ordinary" => Step.Ordinary,
                "cloud-event" => Step.CloudEvent,
                "failed" => Step.Failed(reason),
                _ => throw new InvalidOperationException($"No test knows the event {one}."),
            };
        }
        return Step.Ours(
            one.GetProperty("run").GetInt32(),
            one.GetProperty("number").GetInt64(),
            one.GetProperty("confirmed").GetInt64()
        ) with
        {
            Named = one.TryGetProperty("earlier", out JsonElement earlier)
                ? [.. earlier.Deserialize<JsonElement[]>().ShouldNotBeNull().Select(EarlierOf)]
                : [],
            More = one.TryGetProperty("more", out JsonElement more) && more.GetBoolean(),
            Closing = one.TryGetProperty("closing", out JsonElement closing) && closing.GetBoolean(),
        };
    }

    private static Earlier EarlierOf(JsonElement one) =>
        new(
            one.GetProperty("run").GetInt32(),
            one.GetProperty("confirmed").GetInt64(),
            one.GetProperty("last").GetInt64(),
            [.. one.GetProperty("unknown").Deserialize<long[][]>().ShouldNotBeNull().Select(pair => (pair[0], pair[1]))]
        );
}
