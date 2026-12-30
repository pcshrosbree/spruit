using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The shared live cases (<c>testdata/live</c>) that read files first from the earliest event, as whole streams. The files come from a server of our own, and the hub is a stand-in. Every
/// case of the folder is played here or in <see cref="LiveCaseTests"/>, or is named here with the reason.
/// </summary>
public sealed class SwitchCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more.</summary>
    private const int AtLeast = 95;

    private const string NeedsTheNewestOrANumber = "a start at a sequence number, or at the newest event";
    private const string NeedsAnotherStart = "a start other than the earliest event, in a read with files";
    private const string NeedsLiveFirst = "a read that prefers the hub";

    private static readonly Dictionary<string, string> s_notPlayed = new(StringComparer.Ordinal)
    {
        ["a-start-that-has-gone-before-a-missing-time"] = NeedsTheNewestOrANumber,
        ["a-start-that-has-gone-before-a-wrong-offset"] = NeedsTheNewestOrANumber,
        ["a-start-that-has-gone-before-an-unreadable-message"] = NeedsTheNewestOrANumber,
        ["after-a-number"] = NeedsTheNewestOrANumber,
        ["after-a-number-that-has-gone"] = NeedsTheNewestOrANumber,
        ["after-an-offset-that-the-hub-gives-to-another-event"] = NeedsAnotherStart,
        ["an-offset-that-neither-hub-nor-file-has"] = NeedsAnotherStart,
        ["an-unreadable-message-while-the-read-waits"] = NeedsTheNewestOrANumber,
        ["at-a-number"] = NeedsTheNewestOrANumber,
        ["at-a-number-before-files-and-hub"] = NeedsAnotherStart,
        ["at-a-number-before-hub-and-files"] = NeedsAnotherStart,
        ["at-a-number-behind-the-files"] = NeedsAnotherStart,
        ["at-a-number-further-ahead"] = NeedsTheNewestOrANumber,
        ["at-a-number-in-a-hole-of-the-files"] = NeedsAnotherStart,
        ["at-a-number-in-the-files"] = NeedsAnotherStart,
        ["at-a-number-that-cannot-be-read"] = NeedsTheNewestOrANumber,
        ["at-a-number-that-has-gone"] = NeedsTheNewestOrANumber,
        ["at-a-number-that-only-the-hub-holds"] = NeedsAnotherStart,
        ["at-an-offset-and-the-file-lacks-the-hubs-other-event"] = NeedsAnotherStart,
        ["at-an-offset-and-the-hubs-other-event-is-unreadable"] = NeedsAnotherStart,
        ["at-an-offset-that-the-hub-gives-to-another-event"] = NeedsAnotherStart,
        ["at-an-offset-that-the-hub-has-removed"] = NeedsAnotherStart,
        ["at-the-next-number"] = NeedsTheNewestOrANumber,
        ["live-first-and-both-hold-the-start"] = NeedsLiveFirst,
        ["live-first-and-the-hub-lacks-the-start"] = NeedsLiveFirst,
        ["newest"] = NeedsTheNewestOrANumber,
        ["newest-on-a-partition-without-events"] = NeedsTheNewestOrANumber,
        ["newest-when-every-event-has-gone"] = NeedsTheNewestOrANumber,
        ["newest-when-the-files-hold-events-too"] = NeedsTheNewestOrANumber,
        ["resume-in-the-files-and-caught-up"] = NeedsAnotherStart,
        ["right-after-a-number-that-has-gone"] = NeedsTheNewestOrANumber,
    };

    public static TheoryData<string> Cases() =>
        [.. NamesOf(IsFilesFirstFromTheEarliest).Where(name => !s_notPlayed.ContainsKey(name))];

    private static IEnumerable<string> NamesOf(Func<JsonElement, bool> which) =>
        Directory
            .EnumerateDirectories(LiveCaseTests.s_root)
            .Where(folder => which(LiveCaseTests.JsonOf(folder, "case.json")))
            .Select(static folder => Path.GetFileName(folder))
            .Order(StringComparer.Ordinal);

    private static bool IsFilesFirstFromTheEarliest(JsonElement question) =>
        question.TryGetProperty("files", out _)
        && $"{question.GetProperty("read")}" is "files-first"
        && LiveCaseTests.NameOfStart(question) is "earliest";

    [Fact]
    public void Cases_AllOfTheFolder_ArePlayedOrNamedWithAReason()
    {
        string[] all = [.. NamesOf(static _ => true)];
        string[] played = [.. Cases().Select(row => row.Data), .. LiveCaseTests.Cases().Select(row => row.Data)];

        played.Concat(s_notPlayed.Keys).Order(StringComparer.Ordinal).ShouldBe(all);
        all.Length.ShouldBeGreaterThanOrEqualTo(AtLeast);
    }

    /// <summary>Once with a hub that gives one event at a time, and once with one that gives all it has.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Read_CaseWithFilesAndHub_GivesItsExpectedStream(string name)
    {
        foreach (int most in new[] { 1, 100 })
        {
            await PlayAsync(name, most);
        }
    }

    /// <summary>The files of a case, in the order of its list.</summary>
    internal static StoredEntry[] FilesOf(string folder) =>
        [
            .. LiveCaseTests
                .ItemsOf(LiveCaseTests.JsonOf(folder, "case.json").GetProperty("files"))
                .Select((path, index) => FileAt(index, folder, $"{path}")),
        ];

    private static StoredEntry FileAt(int index, string folder, string path) =>
        new(StoredPartition.NameAt(index), File.ReadAllBytes(Path.Combine(folder, path)));

    /// <summary>A hub that holds what the case says, as the case begins.</summary>
    private static HubStandIn HubOf(string folder)
    {
        JsonElement said = LiveCaseTests.JsonOf(folder, "case.json").GetProperty("hub");
        JsonElement holds = said.GetProperty("holds");
        long newest = said.GetProperty("last_given").GetInt64();
        HubStandIn hub = new();
        hub.Partition().Arrive([.. LiveCaseTests.EventsOf(folder).Where(one => one.Number <= newest)]);
        hub.Partition().AgeOut(holds.ValueKind is JsonValueKind.Null ? newest : holds[0].GetInt64() - 1);
        return hub;
    }

    /// <summary>What an item is as lines of the canonical form.</summary>
    internal static IEnumerable<JsonNode> LinesOf(PartitionReader reader, PartitionItem item, bool includeOffset) =>
        item switch
        {
            PartitionItem.Events => reader.Events.Select(one =>
                LiveCaseTests.Written(one, includeOffset, reader.Origin is ReadOrigin.Files ? "files" : "live")
            ),
            PartitionItem.Gap => [LiveCaseTests.Written(reader.Gap)],
            PartitionItem.ModeChange => [Written(reader.ModeChange)],
            _ => throw new InvalidDataException($"{item} {reader.Failure}"),
        };

    private static JsonObject Written(ModeChange change) =>
        new()
        {
            ["mode_change"] = new JsonObject
            {
                ["from"] = change.From is ReadOrigin.Files ? "files" : "live",
                ["to"] = change.To is ReadOrigin.Files ? "files" : "live",
                ["reason"] = change.Reason switch
                {
                    ModeChangeReason.CaughtUp => "caught-up",
                    ModeChangeReason.FilesStalled => "files-stalled",
                    _ => throw new InvalidDataException($"{change.Reason}"),
                },
                ["reference"] = change.Reference,
            },
        };

    /// <summary>The lines have to be those of the case, one by one.</summary>
    internal static void ShouldBe(List<JsonNode> lines, string folder)
    {
        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        lines.Count.ShouldBe(expected.Length, string.Join('\n', lines));
        foreach ((JsonNode line, string wanted) in lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line.ToJsonString()}\n{wanted}");
        }
    }

    private static async Task PlayAsync(string name, int most)
    {
        string folder = Path.Combine(LiveCaseTests.s_root, name);
        JsonElement question = LiveCaseTests.JsonOf(folder, "case.json");
        HeldEvent[] events = LiveCaseTests.EventsOf(folder);
        long newest = question.GetProperty("hub").GetProperty("last_given").GetInt64();
        HubStandIn hub = HubOf(folder);
        List<JsonNode> lines = [];
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        PartitionRead how = new() { Stop = stop.Token };
        SetClock clock = new();
        List<StoredEntry> files = [.. FilesOf(folder)];
        await StoredPartition.JoinAsync(files, how, hub, most, clock, async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task reading = ReadAllAsync(reader, lines, question.GetProperty("include_offset").GetBoolean());
            Queue<JsonElement> steps = new(LiveCaseTests.ItemsOf(question.GetProperty("steps")));
            foreach (JsonElement atRest in LiveCaseTests.ItemsOf(question.GetProperty("lines_at_rest")))
            {
                int wanted = atRest.GetInt32();
                // The reader waits at the hub and nothing is there for it, or it waits for its next listing.
                await SignInStage.UntilAsync(() =>
                    (LiveCaseTests.CountOf(lines) >= wanted && (hub.OpenCalls == 1 || WaitsInTheFiles(clock)))
                    || reading.IsCompleted
                );
                LiveCaseTests.CountOf(lines).ShouldBe(wanted);
                if (steps.TryDequeue(out JsonElement step))
                {
                    if (step.TryGetProperty("file_comes", out JsonElement path))
                    {
                        // The reader waits, so it doesn't look at the list now.
                        files.Add(FileAt(files.Count, folder, $"{path}"));
                        if (WaitsInTheFiles(clock))
                        {
                            clock.Advance(StoredPartition.Wait.BetweenLists);
                        }
                    }
                    else if (step.TryGetProperty("time_runs_out", out JsonElement time))
                    {
                        $"{time}".ShouldBe("silence-of-the-files");
                        await PassSilenceAsync(clock, reading, () =>
                        {
                            reading.IsCompleted.ShouldBeFalse();
                            LiveCaseTests.CountOf(lines).ShouldBe(wanted);
                        });
                    }
                    else
                    {
                        long upTo = step.GetProperty("arrives").GetInt64();
                        hub.Partition().Arrive([.. events.Where(one => one.Number > newest && one.Number <= upTo)]);
                        newest = upTo;
                    }
                }
            }
            if (EndsByItself(folder))
            {
                await SignInStage.SoonAsync(reading);
                CheckFailure(reader.Failure.ShouldNotBeNull(), folder, question);
                return;
            }
            reading.IsCompleted.ShouldBeFalse();
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
        });

        hub.OpenReceivers.ShouldBe(0);
        ShouldBe(lines, folder);
    }

    /// <summary>
    /// Lets the silence time of the files go by, in steps that are shorter than each wait of the reader. After each one but the last, the reader rests in the files again:
    /// the hub answers its questions at once.
    /// </summary>
    private static async Task PassSilenceAsync(SetClock clock, Task reading, Action beforeTheEnd)
    {
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        for (TimeSpan left = StoredPartition.Wait.Silence - step; left > TimeSpan.Zero; left -= step)
        {
            clock.Advance(step);
            await SignInStage.UntilAsync(() => WaitsInTheFiles(clock) || reading.IsCompleted);
            beforeTheEnd();
        }
        clock.Advance(step);
    }

    /// <summary>No other time of a read is as short as the one between two listings.</summary>
    internal static bool WaitsInTheFiles(SetClock clock) =>
        clock.WaitsAtMostUntil(clock.GetElapsedTime(0) + StoredPartition.Wait.BetweenLists);

    private static async Task ReadAllAsync(PartitionReader reader, List<JsonNode> lines, bool includeOffset)
    {
        while (true)
        {
            PartitionItem item = await reader.ReadAsync();
            JsonNode[] more =
                item is PartitionItem.Failed
                    ? [CanonicalForm.End(NameOf(reader.Failure.ShouldNotBeNull()))]
                    : [.. LinesOf(reader, item, includeOffset)];
            more.ShouldNotBeEmpty();
            lock (lines)
            {
                lines.AddRange(more);
            }
            if (item is PartitionItem.Failed)
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Failed, "nothing comes after the end");
                return;
            }
        }
    }

    private static bool EndsByItself(string folder) =>
        JsonNode.Parse(File.ReadLines(Path.Combine(folder, "expected.jsonl")).Last())?["end"] is not null;

    private static string NameOf(PartitionFailure failure) =>
        failure.Beginnings is not null || failure.Hub?.Mismatch is not null ? "position-mismatch" : $"{failure}";

    /// <summary>The error names both events: the files' own one, and the hub's as the case has it.</summary>
    private static void CheckFailure(PartitionFailure failure, string folder, JsonElement question)
    {
        Reference inHub = LiveCaseTests.ReferenceOf(question.GetProperty("other_event"));
        Reference inFiles = LiveCaseTests.ReferenceOf(
            LiveCaseTests
                .ItemsOf(LiveCaseTests.JsonOf(folder, "events.json").GetProperty("events"))
                .Single(one => one.GetProperty("seq").GetInt64() == inHub.Position.SequenceNumber)
        );
        if (failure.Hub is { } live)
        {
            // It stands in the live part, so that is the origin that disagrees.
            live.Mismatch.ShouldBe(new Mismatch(inFiles, inHub));
            (failure.Beginnings, failure.LastSequenceNumber).ShouldBe((null, inFiles.Position.SequenceNumber));
            return;
        }
        failure.ShouldBe(
            new PartitionFailure { Beginnings = new BeginningsDiffer(inFiles, inHub.Position, inHub.Offset) }
        );
    }
}
