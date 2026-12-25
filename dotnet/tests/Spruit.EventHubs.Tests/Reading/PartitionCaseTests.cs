using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The partition cases in <c>testdata/partition/</c> that start at the earliest event, which the Rust implementation reads too.
/// </summary>
public sealed class PartitionCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each with this start is read, but for those below.</summary>
    private const int AtLeast = 33;

    /// <summary>
    /// The cases with this start in which a file changes, goes away or is in the archive tier. No reader of files in storage exists yet, so nothing
    /// here can show that. The number is exact, so a new case of this kind has to change it.
    /// </summary>
    private const int WithStorage = 12;

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "partition");

    public static TheoryData<string> Cases() =>
        [
            .. Directory
                .EnumerateDirectories(s_root)
                .Where(folder => StartsAtTheEarliestEvent(folder) && !HasStorage(folder))
                .Select(folder => Path.GetFileName(folder))
                .Order(StringComparer.Ordinal),
        ];

    private static JsonElement JsonOf(string folder, string file)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, file)));
        return document.RootElement.Clone();
    }

    private static bool StartsAtTheEarliestEvent(string folder)
    {
        JsonElement start = JsonOf(folder, "case.json").GetProperty("start");
        return start.ValueKind is JsonValueKind.String && start.ValueEquals("earliest");
    }

    private static bool HasStorage(string folder) => JsonOf(folder, "case.json").TryGetProperty("storage", out _);

    [Fact]
    public void Cases_FromTheEarliestEvent_AreNotFewerThanExpected()
    {
        Cases().Count.ShouldBeGreaterThanOrEqualTo(AtLeast);
    }

    [Fact]
    public void Cases_LeftOut_AreThoseWithStorage()
    {
        string[] fromTheEarliest = [.. Directory.EnumerateDirectories(s_root).Where(StartsAtTheEarliestEvent)];

        (fromTheEarliest.Length - Cases().Count).ShouldBe(WithStorage);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Read_PartitionCase_GivesItsExpectedStream(string name)
    {
        string folder = Path.Combine(s_root, name);
        JsonElement question = JsonOf(folder, "case.json");
        question.GetProperty("read").GetString().ShouldBe("files-only");
        question.GetProperty("until").GetString().ShouldBe("caught-up");
        question.GetProperty("asks_hub").GetBoolean().ShouldBeFalse();
        string[] paths = [.. ItemsOf(question.GetProperty("files")).Select(path => $"{path}")];
        // Each has a name that sorts in this order.
        ListedFile[] files =
        [
            .. paths.Select(
                (path, index) =>
                    new ListedFile($"namespace/hub/0/{index:D2}.avro", File.ReadAllBytes(Path.Combine(folder, path)))
            ),
        ];

        Seen seen = ReadAll(files, question.GetProperty("include_offset").GetBoolean());

        JsonElement events = JsonOf(folder, "events.json");
        int[][] blocks = [.. paths.Select(path => BlocksOf(events.GetProperty(path)))];
        // The reader has every event's offset, also if the case does not ask for it.
        int given = seen.Offsets.Count;
        seen.Offsets.ShouldBe(paths.SelectMany(path => CanonicalForm.OffsetsOf(events.GetProperty(path))).Take(given));
        seen.Batches.ShouldBe(BatchesOf(blocks.SelectMany(counts => counts), given));
        if (seen.Error is CaptureFormatException error)
        {
            int failed = Array.FindIndex(files, file =>
                string.Equals(file.Name, error.FileName, StringComparison.Ordinal)
            );
            failed.ShouldBeGreaterThanOrEqualTo(0, "the error names a file of the list");
            CheckError(error, question, paths[failed], files[failed]);
            if (error.SequenceNumber is long number)
            {
                JsonElement stored = events.GetProperty(paths[failed]);
                NumbersOf(stored).ShouldContain(number);
                int before = blocks[..failed].Sum(counts => counts.Sum());
                (error.Offset, error.Record).ShouldBe(
                    CanonicalForm.PlaceAfter(given - before, files[failed].Bytes.Span, stored)
                );
            }
        }
        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        seen.Lines.Count.ShouldBe(expected.Length);
        foreach ((JsonNode line, string wanted) in seen.Lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line}\n{wanted}");
        }
    }

    /// <summary>What the error of a case says of the file that failed.</summary>
    private static void CheckError(CaptureFormatException error, JsonElement question, string path, ListedFile file)
    {
        error.Error.ShouldNotBe(CaptureError.LimitExceeded, "the file cannot be used");
        JsonElement newStart = question.GetProperty("new_start");
        error.NewStart.ShouldBe(newStart.ValueKind is JsonValueKind.Null ? null : newStart.GetInt64());
        bool stopped = question.TryGetProperty("stopped_at", out JsonElement at);
        error.SequenceNumber.ShouldBe(stopped ? at.GetInt64() : null);
        if (!stopped)
        {
            path.ShouldBe(question.GetProperty("damage").GetProperty("file").GetString());
            // The fault is where a read of that file alone finds it.
            CaptureFormatException alone = Should.Throw<CaptureFormatException>(() =>
                CaptureFile.ReadEvents(file.Bytes).Count()
            );
            (error.Error, error.Offset, error.Record, error.DataOffset).ShouldBe(
                (alone.Error, alone.Offset, alone.Record, alone.DataOffset)
            );
        }
    }

    /// <summary>How many events each block of a file has.</summary>
    private static int[] BlocksOf(JsonElement stored) => [.. ItemsOf(stored).Select(block => block.GetArrayLength())];

    private static IEnumerable<long> NumbersOf(JsonElement stored) =>
        ItemsOf(stored).SelectMany(ItemsOf).Select(found => found.GetProperty("seq").GetInt64());

    private static IEnumerable<JsonElement> ItemsOf(JsonElement list) =>
        Enumerable.Range(0, list.GetArrayLength()).Select(index => list[index]);

    /// <summary>How the first <paramref name="given"/> events are divided. A block with none of them is left out.</summary>
    private static IEnumerable<int> BatchesOf(IEnumerable<int> blocks, int given)
    {
        foreach (int count in blocks)
        {
            int some = Math.Min(count, given);
            given -= some;
            if (some > 0)
            {
                yield return some;
            }
        }
    }

    /// <summary>What a read gave.</summary>
    /// <param name="Lines">The stream in the canonical form.</param>
    /// <param name="Offsets">The offset of each event.</param>
    /// <param name="Batches">How many events came at a time.</param>
    /// <param name="Error">What ended it.</param>
    private sealed record Seen(
        List<JsonNode> Lines,
        List<string> Offsets,
        List<int> Batches,
        CaptureFormatException? Error
    );

    private static Seen ReadAll(ListedFile[] files, bool includeOffset)
    {
        List<JsonNode> lines = [];
        List<string> offsets = [];
        List<int> batches = [];
        FilesReader reader = new(files, CaptureLimits.Default);
        long? last = null;
        CaptureFormatException? error = null;
        try
        {
            for (FilesItem item; (item = reader.Read()) is not FilesItem.End; )
            {
                if (item is FilesItem.Gap)
                {
                    lines.Add(Written(reader.Gap));
                    continue;
                }
                batches.Add(reader.Events.Count);
                foreach (EventHubsEvent found in reader.Events)
                {
                    lines.Add(CanonicalForm.Written(found, includeOffset));
                    offsets.Add(found.Offset);
                    last = found.SequenceNumber;
                }
            }
        }
        catch (CaptureFormatException refusal)
        {
            refusal.LastSequenceNumber.ShouldBe(last);
            error = refusal;
        }
        reader.Read().ShouldBe(FilesItem.End, "nothing comes after the end");
        lines.Add(CanonicalForm.End(error is null ? null : CanonicalForm.ErrorName(error.Error)));
        return new Seen(lines, offsets, batches, error);
    }

    private static JsonObject Written(Gap gap) =>
        new()
        {
            ["gap"] = new JsonObject
            {
                ["last_known"] = Written(gap.LastKnown),
                ["next_found"] = gap.NextFound is EventPosition found ? Written(found) : null,
                ["reason"] = "archive-continuity-unproven",
                ["requested"] = null,
            },
        };

    private static JsonObject Written(EventPosition position) =>
        new() { ["seq"] = position.SequenceNumber, ["enqueued"] = CanonicalForm.WrittenTime(position.EnqueuedTime) };
}
