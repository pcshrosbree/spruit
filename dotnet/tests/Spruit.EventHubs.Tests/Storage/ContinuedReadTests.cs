using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>A read of files that goes on with files that came later. Each part is a list of its own.</summary>
public sealed class ContinuedReadTests
{
    /// <summary>What one part of a read has given.</summary>
    /// <param name="Lines">All that came out, with every word of an error.</param>
    /// <param name="Place">Where the read stands behind it. Null if there was no event yet.</param>
    /// <param name="IsAtItsEnd">It went to the end of its files.</param>
    /// <param name="LastFile">What the reader says of the last file with an event.</param>
    /// <param name="Files">Its list.</param>
    private sealed record Part(
        List<string> Lines,
        ReadPlace? Place,
        bool IsAtItsEnd,
        FileMark? LastFile,
        PartitionListing Files
    );

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<Part> ReadAsync(IReadOnlyList<StoredEntry> entries, ReadPlace? behind = null)
    {
        Part? part = null;
        PartitionListing? files = null;
        await StoredPartition.ReadAsync(
            entries,
            new PartitionRead { Behind = behind, Listed = list => files = list },
            async reader => part = await ReadAsync(reader, behind, files.ShouldNotBeNull())
        );
        return part.ShouldNotBeNull();
    }

    private static async Task<Part> ReadAsync(StorageFilesReader reader, ReadPlace? behind, PartitionListing files)
    {
        List<string> lines = [];
        ReadPlace? place = behind;
        PartitionItem item = PartitionItem.Failed;
        try
        {
            while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
            {
                lines.Count.ShouldBeLessThan(10_000, "the read doesn't end");
                if (item is PartitionItem.Gap)
                {
                    lines.Add($"{reader.Gap}");
                    continue;
                }
                lines.AddRange(reader.Events.Select(StorageFilesReaderTests.LineOf));
                EventHubsEvent last = reader.Events[^1];
                place = new ReadPlace(new EventPosition(last.SequenceNumber, last.EnqueuedTime), last.MergeTime);
            }
            if (reader.Failure is { } failure)
            {
                lines.Add(
                    $"{failure.Kind} {failure.FileName} last {failure.LastSequenceNumber} new {failure.NewStart}"
                );
            }
        }
        catch (CaptureFormatException error)
        {
            item = PartitionItem.Failed;
            lines.Add(StorageFilesReaderTests.LineOf(error));
        }
        return new Part(lines, place, item is PartitionItem.End, reader.LastFile, files);
    }

    /// <summary>The files of every shared case, cut in two at each place: the two parts give what one read of the whole list gives, its error included.</summary>
    [Fact]
    public async Task ReadAsync_AListInTwoParts_GivesWhatTheWholeListGives()
    {
        int cuts = 0;
        int gaps = 0;
        int errors = 0;
        foreach (string folder in Directory.EnumerateDirectories(StorageFilesReaderTests.s_partitions))
        {
            using JsonDocument question = JsonDocument.Parse(
                await File.ReadAllBytesAsync(Path.Combine(folder, "case.json"), Cancel)
            );
            StoredEntry[] entries = StorageFilesReaderTests.EntriesOf(question.RootElement, folder);
            Part whole = await ReadAsync(entries);
            for (int cut = 1; cut < entries.Length; cut++)
            {
                Part first = await ReadAsync(entries[..cut]);
                if (!first.IsAtItsEnd)
                {
                    break;
                }
                Part second = await ReadAsync(entries[cut..], first.Place);

                first.Lines.Concat(second.Lines).ShouldBe(whole.Lines, $"{folder}, cut before file {cut}");
                cuts++;
                gaps +=
                    first.Place is not null
                    && second.Lines is [var line, ..]
                    && line.StartsWith("Gap", StringComparison.Ordinal)
                        ? 1
                        : 0;
                errors += second.IsAtItsEnd ? 0 : 1;
            }
        }
        // Enough of each kind, or this shows nothing.
        cuts.ShouldBeGreaterThan(130);
        gaps.ShouldBeGreaterThan(25);
        errors.ShouldBeGreaterThan(70);
    }

    /// <summary>A file without an event is never the last one, and so a later listing can still have another version of it.</summary>
    [Fact]
    public async Task LastFile_AtTheEnd_IsTheLastOneWithAnEvent()
    {
        Part part = await ReadAsync(StorageFilesReaderTests.EntriesOf("1 2", "3 | 4", "", ""));

        part.LastFile.ShouldBe(part.Files.MarkOf(1));
    }

    [Fact]
    public async Task LastFile_NoFileHasAnEvent_IsNull()
    {
        Part part = await ReadAsync(StorageFilesReaderTests.EntriesOf("", ""));

        (part.IsAtItsEnd, part.LastFile).ShouldBe((true, null));
    }

    /// <summary>The error names the last event of the whole read, though it came from an earlier part.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstFileOfALaterPartIsDamaged_NamesTheLastEventOfTheRead()
    {
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf("1 2", "!Damaged");
        Part first = await ReadAsync(entries[..1]);

        Part second = await ReadAsync(entries[1..], first.Place);

        second.Lines.ShouldHaveSingleItem().ShouldContain("last 2 ");
    }
}
