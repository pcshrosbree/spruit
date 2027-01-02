using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The partition cases (<c>testdata/partition</c>) once more: the read stops behind each event, and another one goes on from the checkpoint there, over the same files.
/// </summary>
public sealed class CheckpointRestartTests
{
    /// <summary>The restarts that rightly give another rest: the case, behind which of its events, and that rest. Nothing else may differ.</summary>
    private static readonly Dictionary<string, string> s_differs = new(StringComparer.Ordinal)
    {
        // The numbers don't rise from one file to the next, and the first read ends there, or at a damaged file just before. The search for the checkpoint's event begins at the last file whose first number isn't above that event's
        // (ITEM-19, steps 1 and 2), and so behind that place.
        ["falling-number-with-no-later-time, 2"] =
            "position-mismatch 2 2026-12-17T22:21:15.123Z to nothing, position-mismatch",
        ["new-start-behind-a-falling-number, 1"] =
            "files-position-missing 4 2026-12-17T22:21:14.123Z to 8 2026-12-17T22:21:14.123Z, 8 (800) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, end",
        ["new-start-behind-a-falling-number, 2"] =
            "files-position-missing 5 2026-12-17T22:21:14.123Z to 8 2026-12-17T22:21:14.123Z, 8 (800) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, end",
        ["no-new-start-at-a-lower-number, 1"] =
            "files-position-missing 5 2026-12-17T22:21:14.123Z to 7 2026-12-17T22:21:14.123Z, 7 (700) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, end",
        ["same-event-again, 2"] = "3 (300) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, end",
        ["same-number, 2"] =
            "position-unproven 2 2026-12-17T22:21:14.123Z to 3 2026-12-17T22:21:14.123Z, 3 (300) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, end",
        // The same, and nothing says what is missing: the later file has no greater number, so the files only trail (step 4). Its events don't come, and behind 5 in lower-number event 6 doesn't come
        // either. Decision 0097 accepts that some new beginnings of the numbers go unnoticed.
        ["greatest-number-then-least, 1"] = "end",
        ["lower-number, 1"] = "end",
        ["lower-number, 2"] = "end",
        ["lower-number-and-a-bad-offset, 1"] = "end",
        // The numbers don't rise inside the file up to the event at whose offset the first read started. That start takes the event with the offset, whatever the numbers before it are. The search for the checkpoint's event needs numbers that
        // rise (ITEM-19, steps 1 and 3).
        ["start-after-offset-of-a-lower-number, 1"] = "sequence-number-not-rising",
        ["start-at-offset-after-events-that-cannot-be-used, 1"] = "sequence-number-not-rising",
        ["start-at-offset-of-a-lower-number, 1"] =
            "files-position-missing 4 2026-12-17T22:21:14.123Z to 5 2026-12-17T22:21:14.123Z, 5 (500) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, sequence-number-not-rising",
        ["start-at-offset-of-a-lower-number, 2"] = "sequence-number-not-rising",
        ["start-at-offset-of-a-number-that-comes-twice, 1"] =
            "position-unproven 5 2026-12-17T22:21:14.123Z to nothing, sequence-number-not-rising",
        ["start-at-offset-of-a-number-that-comes-twice, 2"] = "sequence-number-not-rising",
        ["start-at-offset-with-number-that-is-lower, 1"] =
            "files-position-missing 4 2026-12-17T22:21:14.123Z to 5 2026-12-17T22:21:14.123Z, 5 (500) 2026-12-17T22:21:14.123Z 2026-12-17T22:21:14.123Z, sequence-number-not-rising",
        ["start-at-offset-with-number-that-is-lower, 2"] = "sequence-number-not-rising",
    };

    public static TheoryData<string> Cases() => PartitionCaseTests.Cases();

    [Theory]
    [MemberData(nameof(Cases))]
    public void Read_AgainFromTheCheckpointAfterEachEvent_GivesTheRestOfTheStream(string name)
    {
        string folder = Path.Combine(PartitionCaseTests.s_root, name);
        JsonElement question = PartitionCaseTests.JsonOf(folder, "case.json");
        ListedFile[] files = PartitionCaseTests.FilesOf(folder, question);
        bool includesOffset = PartitionCaseTests.IncludesOffset(question);
        bool pastUnreadable = question.TryGetProperty("past_unreadable", out _);
        PartitionCaseTests.Seen whole = PartitionCaseTests.ReadAll(
            files,
            PartitionCaseTests.StartOf(question),
            includesOffset
        );
        int[] places =
        [
            .. whole
                .Lines.Select((line, index) => (line, index))
                .Where(one => one.line["event"] is not null)
                .Select(one => one.index),
        ];
        places.Length.ShouldBe(whole.Checkpoints.Count);
        List<string> wrong = [];
        List<string> left = [.. s_differs.Keys.Where(key => key.StartsWith($"{name}, ", StringComparison.Ordinal))];

        foreach ((int place, Checkpoint checkpoint) in places.Zip(whole.Checkpoints))
        {
            PartitionCaseTests.Seen again = PartitionCaseTests.ReadAll(
                files,
                checkpoint.ToStart(pastUnreadable),
                includesOffset
            );

            string key = $"{name}, {whole.Lines.Take(place + 1).Count(static line => line["event"] is not null)}";
            string rest = string.Join('\n', again.Lines.Select(static line => line.ToJsonString()));
            string same = string.Join('\n', whole.Lines.Skip(place + 1).Select(static line => line.ToJsonString()));
            bool differs = !string.Equals(rest, same, StringComparison.Ordinal);
            string? expected = s_differs.GetValueOrDefault(key);
            _ = left.Remove(key);
            if (!differs)
            {
                // The lines of many cases leave the offsets out.
                again.Offsets.ShouldBe(whole.Offsets.TakeLast(again.Offsets.Count));
            }
            if (
                differs != expected is not null
                || (differs && !string.Equals(Short(again), expected, StringComparison.Ordinal))
            )
            {
                wrong.Add($"[\"{key}\"] = \"{Short(again)}\", // after {checkpoint.Event.Position.SequenceNumber}");
            }
        }

        wrong.ShouldBeEmpty();
        left.ShouldBeEmpty("each of these places is in the case");
    }

    /// <summary>A case that went away would take its listed places with it, and nothing would say so.</summary>
    [Fact]
    public void Cases_WithAnotherRest_AreAllThere()
    {
        string[] names = [.. s_differs.Keys.Select(static key => key.Split(',')[0]).Distinct(StringComparer.Ordinal)];

        names.Length.ShouldBe(13);
        names.ShouldAllBe(name => Directory.Exists(Path.Combine(PartitionCaseTests.s_root, name)));
    }

    /// <summary>A checkpoint without an event would be a made-up place.</summary>
    [Fact]
    public void After_ABatchWithoutEvents_IsRefused()
    {
        Should.Throw<ArgumentOutOfRangeException>(static () => Checkpoint.After([])).ParamName.ShouldBe("batch");
    }

    /// <summary>No shared case needs the program's choice at a restart, so this alone shows that it isn't lost.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToStart_TheProgramChooses_KeepsItsChoice(bool pastUnreadable)
    {
        EventHubsEvent last = new() { SequenceNumber = 5, Offset = "500" };

        Checkpoint.After([last]).ToStart(pastUnreadable).PastUnreadable.ShouldBe(pastUnreadable);
    }

    /// <summary>
    /// A stream in few words. Nothing else checks the rests that differ, since the first read never gave them. So an event has its number, offset, enqueued time and merge time here, and a gap item all that it says.
    /// </summary>
    private static string Short(PartitionCaseTests.Seen seen)
    {
        Queue<string> offsets = new(seen.Offsets);
        return string.Join(
            ", ",
            seen.Lines.Select(line =>
                line["event"] is { } found
                    ? $"{found["seq"]} ({offsets.Dequeue()}) {found["enqueued"]} {found["merge_time"]}"
                : line["gap"] is { } gap
                    ? $"{gap["reason"]} {Written(gap["last_known"])} to {Written(gap["next_found"])}{gap["requested"]}"
                : line["end"]!["error"]?.ToString() ?? "end" // Each line is one of the three.
            )
        );
    }

    private static string Written(JsonNode? place) => place is null ? "nothing" : $"{place["seq"]} {place["enqueued"]}";
}
