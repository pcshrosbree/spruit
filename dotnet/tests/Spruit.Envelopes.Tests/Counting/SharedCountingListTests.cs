using System.Text.Json;
using Shouldly;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>The lists of steps in <c>testdata/envelopes/counting.jsonl</c>, which both languages share.</summary>
public sealed class SharedCountingListTests
{
    private static readonly string[] s_lists = File.ReadAllLines(
        Path.Combine(AppContext.BaseDirectory, "testdata", "envelopes", "counting.jsonl")
    );

    public static TheoryData<int> Lines() => [.. Enumerable.Range(1, s_lists.Length)];

    [Fact]
    public void Lines_OfTheSharedLists_AreAllThere() => s_lists.Length.ShouldBeGreaterThanOrEqualTo(291);

    [Theory]
    [MemberData(nameof(Lines))]
    public async Task Numbering_SharedList_GivesWhatItSays(int line)
    {
        JsonElement list = JsonSerializer.Deserialize<JsonElement>(s_lists[line - 1]);
        ListPlayer player = new(list.GetProperty("limit").GetInt64());
        int number = 0;
        foreach (JsonElement step in list.GetProperty("steps").Deserialize<JsonElement[]>().ShouldNotBeNull())
        {
            number++;
            try
            {
                await player.PlayAsync(step);
            }
            catch (ShouldAssertException wrong)
            {
                throw new ShouldAssertException($"Step {number}, {step}: {wrong.Message}", wrong);
            }
        }
    }
}
