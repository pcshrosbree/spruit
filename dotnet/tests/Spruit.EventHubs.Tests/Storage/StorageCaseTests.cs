using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// The partition cases in <c>testdata/partition/</c> in which storage does something with a file, read from storage and held against the stream of the case itself. For some of these files, there is nothing that a read
/// from memory could say.
/// </summary>
public sealed class StorageCaseTests
{
    /// <summary>The states in which the listing gives no length above 0. Storage is asked about the entry, and for no part of it.</summary>
    private static readonly string[] s_withoutALength =
    [
        "empty",
        "empty-and-changed",
        "empty-without-an-etag",
        "length-unknown",
    ];

    /// <summary>What a read has given: the lines of its stream, without the one for its end.</summary>
    private sealed record Seen(List<JsonNode> Lines, CaptureFormatException? Error, StorageFilesFailure? Failure);

    [Theory]
    [MemberData(nameof(PartitionCaseTests.CasesWithStorage), MemberType = typeof(PartitionCaseTests))]
    public async Task ReadAsync_PartitionCase_GivesItsExpectedStream(string name)
    {
        string folder = Path.Combine(PartitionCaseTests.s_root, name);
        JsonElement question = PartitionCaseTests.JsonOf(folder, "case.json");
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf(question, folder);
        Seen? came = null;

        IReadOnlyList<ServerRequest> asked = await StoredPartition.ReadAsync(
            entries,
            new PartitionRead { Start = PartitionCaseTests.StartOf(question) },
            async reader => came = await ReadAllAsync(reader, PartitionCaseTests.IncludesOffset(question))
        );

        Seen seen = came.ShouldNotBeNull();
        string? ended = seen.Error is { } error ? CanonicalForm.ErrorName(error.Error) : NameOf(seen.Failure);
        JsonNode[] lines = [.. seen.Lines, CanonicalForm.End(ended)];
        string[] expected = await File.ReadAllLinesAsync(
            Path.Combine(folder, "expected.jsonl"),
            TestContext.Current.CancellationToken
        );
        lines.Length.ShouldBe(expected.Length);
        foreach ((JsonNode line, string wanted) in lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line}\n{wanted}");
        }
        CheckEnd(seen, question, entries);
        string[] paths = PartitionCaseTests.PathsOf(question);
        foreach (string file in FilesWithoutALength(question))
        {
            StoredEntry entry = entries[Array.IndexOf(paths, file)];
            asked
                .Where(request => entry.IsNamed(StoredPartition.NameIn(request)))
                .Select(request => request.Method)
                .Distinct(StringComparer.Ordinal)
                .ShouldBe(["HEAD"], file);
        }
    }

    /// <summary>Reads to the end. What has ended the read is taken before one more call, which has to give the same again.</summary>
    private static async Task<Seen> ReadAllAsync(StorageFilesReader reader, bool includesOffset)
    {
        List<JsonNode> lines = [];
        long? last = null;
        PartitionItem item = PartitionItem.Gap;
        Exception? thrown = await Record.ExceptionAsync(async () =>
        {
            while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
            {
                if (item is PartitionItem.Gap)
                {
                    lines.Add(PartitionCaseTests.Written(reader.Gap));
                    continue;
                }
                lines.AddRange(reader.Events.Select(found => CanonicalForm.Written(found, includesOffset)));
                last = reader.Events[^1].SequenceNumber;
            }
        });
        StorageFilesFailure? failure = reader.Failure;
        if (thrown is not null)
        {
            CaptureFormatException error = thrown.ShouldBeOfType<CaptureFormatException>();
            failure.ShouldBeNull();
            error.LastSequenceNumber.ShouldBe(last);
            (await Record.ExceptionAsync(async () => await reader.ReadAsync())).ShouldBeSameAs(error);
            return new Seen(lines, error, Failure: null);
        }
        item.ShouldBe(failure is null ? PartitionItem.End : PartitionItem.Failed);
        // A search that has found nothing has given nothing either.
        failure?.LastSequenceNumber.ShouldBe(failure.Files is null ? last : null);
        (await reader.ReadAsync()).ShouldBe(item, "nothing comes after the end");
        reader.Failure.ShouldBeSameAs(failure);
        return new Seen(lines, Error: null, failure);
    }

    /// <summary>What the error says beside its name. Where in a file a damage or an event lies is compared with a read from memory elsewhere (<see cref="StorageFilesReaderTests"/>).</summary>
    private static void CheckEnd(Seen seen, JsonElement question, StoredEntry[] entries)
    {
        string[] names = [.. entries.Select(entry => entry.Name)];
        if (seen.Failure?.Files is { } files)
        {
            PartitionCaseTests.CheckFailure(files, question, names);
            return;
        }
        (string? Name, long? NewStart)? error =
            seen.Error is { } inFile ? (inFile.FileName, inFile.NewStart)
            : seen.Failure is { } ofFile ? (ofFile.FileName, ofFile.NewStart)
            : null;
        question
            .TryGetProperty("new_start", out _)
            .ShouldBe(error is not null, "a case says it for the error of a file");
        if (error is not var (name, newStart))
        {
            return;
        }
        PartitionCaseTests.CheckNewStart(newStart, question);
        seen.Error?.SequenceNumber.ShouldBe(
            question.TryGetProperty("stopped_at", out JsonElement at) ? at.GetInt64() : null
        );
        if (question.TryGetProperty("failed_file", out JsonElement failed))
        {
            PartitionCaseTests.PathsOf(question)[Array.IndexOf(names, name)].ShouldBe($"{failed}");
            seen.Failure?.Obstacle.ShouldBe(ObstacleOf(question, $"{failed}"));
        }
        else
        {
            seen.Error.ShouldNotBeNull("storage has given this file, so its bytes are at fault");
        }
    }

    private static IEnumerable<string> FilesWithoutALength(JsonElement question) =>
        StatesOf(question).Where(one => s_withoutALength.Contains(one.State)).Select(one => one.File);

    /// <summary>The obstacle that the failure of a file in this state has to name. Null if it names none.</summary>
    private static FileObstacle? ObstacleOf(JsonElement question, string file) =>
        StatesOf(question).Single(one => string.Equals(one.File, file, StringComparison.Ordinal)).State switch
        {
            "archived" => FileObstacle.InArchiveTier,
            "empty-and-changed" => FileObstacle.Changed,
            "empty-without-an-etag" => FileObstacle.NoETagInTheAnswer,
            "length-unknown" => FileObstacle.NoLength,
            _ => null,
        };

    private static IEnumerable<(string File, string State)> StatesOf(JsonElement question)
    {
        JsonElement storage = question.GetProperty("storage");
        return Enumerable
            .Range(0, storage.GetArrayLength())
            .Select(index => storage[index])
            .Select(one => ($"{one.GetProperty("file")}", $"{one.GetProperty("state")}"));
    }

    /// <summary>The name that the specification, or the README of the cases, gives an error of storage. It takes what has to happen and why together, so one can't stand for the other.</summary>
    private static string? NameOf(StorageFilesFailure? failure) =>
        failure switch
        {
            null => null,
            { Kind: FileFailureKind.Changed, Obstacle: null, Request.Head.Status: 412 } => "file-changed",
            { Kind: FileFailureKind.Changed, Obstacle: FileObstacle.Changed, Request: null } => "file-changed",
            { Kind: FileFailureKind.Gone, Obstacle: null, Request.Head.Status: 404 } => "file-gone",
            { Kind: FileFailureKind.SomebodyHasToAct, Obstacle: null, Request.Head.Status: 403 } => "file-refused",
            { Kind: FileFailureKind.SomebodyHasToAct, Obstacle: FileObstacle.InArchiveTier } => "file-in-archive-tier",
            {
                Kind: FileFailureKind.SomebodyHasToAct,
                Obstacle: FileObstacle.NoLength or FileObstacle.NoETagInTheAnswer
            } => "file-length-unknown",
            { Kind: null, Files.Mismatch: not null } => "position-mismatch",
            { Kind: null, Files: not null } => "offset-not-found",
            _ => $"{failure.Kind} {failure.Obstacle} {failure.Request?.Head}",
        };
}
