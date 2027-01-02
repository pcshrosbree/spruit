using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Capture;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// A partition's files from storage give what the same files give from memory. If storage does not give them, the read ends with an error that says why, and
/// never without one.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class StorageFilesReaderTests
{
    /// <summary>No read here has nearly as many.</summary>
    private const int MostItems = 10_000;

    internal static readonly string s_partitions = Path.Combine(AppContext.BaseDirectory, "testdata", "partition");

    /// <summary>Of real time, for something that another thread has to do. Without it the test fails.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>What a read has come to.</summary>
    /// <param name="Lines">All that came out, with every word of an error.</param>
    /// <param name="Numbers">The number of each event.</param>
    /// <param name="Failure">Why the read ended, if storage did not give a file.</param>
    /// <param name="Error">What was thrown.</param>
    /// <param name="Requests">What the server was asked about the files.</param>
    private sealed record Came(
        List<string> Lines,
        List<long> Numbers,
        StorageFilesFailure? Failure,
        Exception? Error,
        IReadOnlyList<ServerRequest> Requests
    )
    {
        /// <summary>The place in the list of the file that each request asks for.</summary>
        public IEnumerable<string> Asked =>
            Requests.Select(request => $"{request.Method} {StoredPartition.NameIn(request)}");
    }

    internal static string LineOf(EventHubsEvent one) =>
        $"{one.SequenceNumber}/{one.MergeTime:O}/{CanonicalForm.Written(one, includeOffset: true)}";

    internal static string LineOf(CaptureFormatException error) =>
        $"{error.Message} | {error.Error} {error.FileName} {error.Offset} {error.Record} {error.SequenceNumber} "
        + $"last {error.LastSequenceNumber} new {error.NewStart}";

    private static StoredEntry[] EntriesOf(params byte[][] files) =>
        [.. files.Select((bytes, index) => new StoredEntry(StoredPartition.NameAt(index), bytes))];

    /// <summary>The files of sketches such as <c>1 2 | 3</c>.</summary>
    internal static StoredEntry[] EntriesOf(params string[] sketches) =>
        EntriesOf([.. sketches.Select((sketch, index) => FileSketch.Of(sketch).InAList(index).Bytes.ToArray())]);

    private static async Task<Came> ReadAsync(IReadOnlyList<StoredEntry> entries, PartitionRead? how = null)
    {
        List<string> lines = [];
        List<long> numbers = [];
        StorageFilesFailure? failure = null;
        Exception? error = null;
        IReadOnlyList<ServerRequest> requests = await StoredPartition.ReadAsync(
            entries,
            how ?? new PartitionRead(),
            async reader =>
            {
                error = await Record.ExceptionAsync(() => LoopAsync(reader, lines, numbers));
                failure = reader.Failure;
                await ShouldStayAtItsEndAsync(reader, error);
                reader.Events.ShouldBeEmpty();
            }
        );
        return new Came(lines, numbers, failure, error, requests);
    }

    /// <summary>A further call gives the same again, so that nobody can take an error for the end of the files.</summary>
    private static async Task ShouldStayAtItsEndAsync(StorageFilesReader reader, Exception? error)
    {
        if (error is null)
        {
            PartitionItem again = await reader.ReadAsync();
            again.ShouldBe(reader.Failure is null ? PartitionItem.End : PartitionItem.Failed);
            return;
        }
        Exception? second = await Record.ExceptionAsync(async () => await reader.ReadAsync());
        // For a cancellation, .NET makes a new one each time.
        (
            ReferenceEquals(second, error)
            || (second, error) is (OperationCanceledException, OperationCanceledException)
        ).ShouldBeTrue($"{second}");
    }

    private static async Task LoopAsync(StorageFilesReader reader, List<string> lines, List<long> numbers)
    {
        PartitionItem item;
        while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
        {
            // A read that goes round in a circle never waits, so no limit in time would end it.
            lines.Count.ShouldBeLessThan(MostItems, "the read doesn't end");
            lines.Add(item is PartitionItem.Gap ? $"{reader.Gap}" : string.Join(" ", reader.Events.Select(LineOf)));
            numbers.AddRange(item is PartitionItem.Gap ? [] : reader.Events.Select(found => found.SequenceNumber));
        }
        (item is PartitionItem.Failed).ShouldBe(reader.Failure is not null);
    }

    /// <summary>The same read from memory.</summary>
    private static List<string> FromMemory(IReadOnlyList<StoredEntry> entries, Start? start = null)
    {
        MemoryFilesReader reader = new(
            [
                .. entries.Select(entry =>
                    entry.State switch
                    {
                        EntryState.Changed => new ListedFile(entry.Name, Unavailable.Changed),
                        EntryState.Gone => new ListedFile(entry.Name, Unavailable.Gone),
                        EntryState.Archived => new ListedFile(entry.Name, Unavailable.InArchiveTier),
                        _ => new ListedFile(entry.Name, entry.Bytes),
                    }
                ),
            ],
            start ?? new Start.Earliest(),
            CaptureLimits.Default
        );
        List<string> lines = [];
        try
        {
            PartitionItem item;
            while ((item = reader.Read()) is PartitionItem.Events or PartitionItem.Gap)
            {
                lines.Add(item is PartitionItem.Gap ? $"{reader.Gap}" : string.Join(" ", reader.Events.Select(LineOf)));
            }
            if (reader.Failure is { } failure)
            {
                lines.Add(
                    failure.Why is null
                        ? LineOf(failure)
                        : $"{failure.Why} {failure.FileName} last {failure.LastSequenceNumber} new {failure.NewStart}"
                );
            }
        }
        catch (CaptureFormatException error)
        {
            lines.Add(LineOf(error));
        }
        return lines;
    }

    /// <summary>For an offset that was not found, or files that disagree with a checkpoint.</summary>
    private static string LineOf(FilesFailure failure) =>
        failure.Mismatch is { } mismatch
            ? $"mismatch: {mismatch}"
            : $"not found: {string.Join(' ', failure.UnreadFiles)} {failure.UnreadCount} {failure.OtherNumber} {failure.ShownName}";

    /// <summary>What <see cref="FromMemory"/> writes behind the items.</summary>
    private static string[] EndOf(Came came) =>
        came switch
        {
            { Error: CaptureFormatException error } => [LineOf(error)],
            { Error: { } other } => [other.ToString()],
            { Failure.Files: { } files } => [LineOf(files)],
            { Failure: { } failure } =>
            [
                $"{(failure.Obstacle is { } obstacle ? $"{obstacle}" : $"{failure.Kind}")} {failure.FileName} last {failure.LastSequenceNumber} new {failure.NewStart}",
            ],
            _ => [],
        };

    /// <summary>The files of a shared case, in the state in which the case has them.</summary>
    internal static StoredEntry[] EntriesOf(JsonElement question, string folder)
    {
        Dictionary<string, EntryState> states = new(StringComparer.Ordinal);
        HashSet<string> empty = new(StringComparer.Ordinal);
        if (question.TryGetProperty("storage", out JsonElement storage))
        {
            foreach (JsonElement one in Enumerable.Range(0, storage.GetArrayLength()).Select(index => storage[index]))
            {
                states[$"{one.GetProperty("file")}"] = one.GetProperty("state").GetString() switch
                {
                    "changed" => EntryState.Changed,
                    "gone" => EntryState.Gone,
                    "refused" => EntryState.Refused,
                    "archived" => EntryState.Archived,
                    "empty" => EntryState.Sound,
                    "empty-and-changed" => EntryState.Changed,
                    "empty-without-an-etag" => EntryState.NoETagInTheAnswer,
                    "length-unknown" => EntryState.NoLengthAnywhere,
                    var other => throw new InvalidDataException(other),
                };
                if ($"{one.GetProperty("state")}".StartsWith("empty", StringComparison.Ordinal))
                {
                    empty.Add($"{one.GetProperty("file")}");
                }
            }
        }
        return
        [
            .. question
                .GetProperty("files")
                .Deserialize<List<string>>()
                .ShouldNotBeNull()
                .Select(
                    (path, index) =>
                        new StoredEntry(
                            StoredPartition.NameAt(index),
                            empty.Contains(path) ? []
                                // Of any other file that cannot be had, the listing still says that it has bytes, or nothing.
                                : states.ContainsKey(path) ? [0]
                                : File.ReadAllBytes(Path.Combine(folder, path)),
                            states.GetValueOrDefault(path)
                        )
                ),
        ];
    }

    /// <summary>Only storage can say this of a file, so a read from memory has nothing to compare. <see cref="StorageCaseTests"/> has such cases.</summary>
    private static bool IsOfStorageAlone(StoredEntry entry) =>
        entry.State is EntryState.NoETagInTheAnswer or EntryState.NoLengthAnywhere or EntryState.Refused;

    /// <summary>The shared cases with another start than the earliest event that memory can play too, from that start, in parts of both sizes.</summary>
    [Theory]
    [InlineData(StorageFileReader.PartBytes)]
    [InlineData(300)]
    public async Task ReadAsync_TheSharedCasesFromTheirStart_GivesWhatMemoryGives(int part)
    {
        Dictionary<string, int> cases = new(StringComparer.Ordinal);
        foreach (string folder in Directory.EnumerateDirectories(s_partitions))
        {
            using JsonDocument question = JsonDocument.Parse(
                await File.ReadAllBytesAsync(Path.Combine(folder, "case.json"), Cancel)
            );
            Start start = PartitionCaseTests.StartOf(question.RootElement);
            if (start is Start.Earliest)
            {
                continue;
            }
            StoredEntry[] entries = EntriesOf(question.RootElement, folder);
            if (entries.Any(IsOfStorageAlone))
            {
                continue;
            }

            Came came = await ReadAsync(entries, new PartitionRead { Part = part, Start = start });

            came.Lines.Concat(EndOf(came)).ShouldBe(FromMemory(entries, start), folder);
            cases[start.GetType().Name] = cases.GetValueOrDefault(start.GetType().Name) + 1;
        }
        cases.Keys.ShouldBe(
            [
                nameof(Start.AfterOffset),
                nameof(Start.AtNumber),
                nameof(Start.AtOffset),
                nameof(Start.AtTime),
                nameof(Start.Newest),
                nameof(Start.Resume),
            ],
            ignoreOrder: true
        );
    }

    /// <summary>
    /// The files of every shared case that memory can play too, from the earliest event on, whatever start the case has for them. With parts of the real size, and with small ones that cut
    /// headers and blocks at many places.
    /// </summary>
    [Theory]
    [InlineData(StorageFileReader.PartBytes)]
    [InlineData(300)]
    public async Task ReadAsync_FilesOfTheSharedCases_GivesWhatMemoryGives(int part)
    {
        int cases = 0;
        int ends = 0;
        foreach (string folder in Directory.EnumerateDirectories(s_partitions))
        {
            using JsonDocument question = JsonDocument.Parse(
                await File.ReadAllBytesAsync(Path.Combine(folder, "case.json"), Cancel)
            );
            StoredEntry[] entries = EntriesOf(question.RootElement, folder);
            if (entries.Any(IsOfStorageAlone))
            {
                continue;
            }

            Came came = await ReadAsync(entries, new PartitionRead { Part = part });

            string[] end = EndOf(came);
            came.Lines.Concat(end).ShouldBe(FromMemory(entries), folder);
            came.Requests.Select(request => $"{request.Target} {request.Headers.GetValueOrDefault("x-ms-range")}")
                .Distinct(StringComparer.Ordinal)
                .Count()
                .ShouldBe(came.Requests.Count, folder);
            cases++;
            ends += end.Length;
        }
        cases.ShouldBeGreaterThanOrEqualTo(276);
        ends.ShouldBeInRange(50, cases - 50, "many of them end with an error, and many don't");
    }

    /// <summary>The order is that of the names, and each file is asked for once.</summary>
    [Fact]
    public async Task ReadAsync_SoundFiles_AsksForEachOnceInOrder()
    {
        StoredEntry[] entries = EntriesOf("1 2 | 3", "", "4", "5 | 6 7", "8");

        Came came = await ReadAsync(entries);

        came.Numbers.ShouldBe([1, 2, 3, 4, 5, 6, 7, 8]);
        came.Asked.ShouldBe(entries.Select(entry => $"GET {entry.Name}"));
        (came.Failure, came.Error).ShouldBe((null, null));
    }

    /// <summary>
    /// The second of three files cannot be had. The events before it come out, and then an error that names the file, the last event, and where a new read can start if
    /// the file is of no use.
    /// </summary>
    [Theory]
    [InlineData(EntryState.Changed, nameof(FileFailureKind.Changed), null, 9L)]
    [InlineData(EntryState.Gone, nameof(FileFailureKind.Gone), null, 9L)]
    [InlineData(
        EntryState.Archived,
        nameof(FileFailureKind.SomebodyHasToAct),
        nameof(FileObstacle.InArchiveTier),
        null
    )]
    [InlineData(EntryState.NoETag, nameof(FileFailureKind.CannotBeRead), nameof(FileObstacle.NoETag), 9L)]
    public async Task ReadAsync_AFileCannotBeHad_EndsWithAnError(
        EntryState state,
        string kind,
        string? obstacle,
        long? newStart
    )
    {
        StoredEntry[] entries = EntriesOf("1 2", "3", "9");
        entries[1] = entries[1] with { State = state };

        Came came = await ReadAsync(entries);

        came.Error.ShouldBeNull();
        came.Numbers.ShouldBe([1, 2]);
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        ($"{failure.Kind}", failure.Obstacle?.ToString()).ShouldBe((kind, obstacle));
        (failure.FileName, failure.ShownName).ShouldBe((entries[1].Name, entries[1].Name));
        (failure.LastSequenceNumber, failure.NewStart).ShouldBe((2, newStart));
        (failure.Request is null).ShouldBe(obstacle is not null);
    }

    /// <summary>Storage refuses or does not answer. The file can be sound, so no new start is looked for behind it.</summary>
    [Theory]
    [InlineData(403, "AuthorizationPermissionMismatch", nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(409, "BlobArchived", nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(404, "ContainerNotFound", nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(503, "ServerBusy", nameof(FileFailureKind.RequestFailed))]
    public async Task ReadAsync_StorageRefusesAFile_EndsWithAnErrorAndAsksForNoOther(
        int status,
        string code,
        string kind
    )
    {
        StoredEntry[] entries = EntriesOf("1 2", "3", "9");

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Answer = (name, _) => entries[1].IsNamed(name) ? StoredPartition.Refusal(status, code) : null,
            }
        );

        came.Numbers.ShouldBe([1, 2]);
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        $"{failure.Kind}".ShouldBe(kind);
        failure.Request.ShouldNotBeNull().Head.ShouldNotBeNull().Status.ShouldBe(status);
        (failure.LastSequenceNumber, failure.NewStart).ShouldBe((2, null));
        came.Asked.ShouldBe([$"GET {entries[0].Name}", $"GET {entries[1].Name}"]);
    }

    /// <summary>A request fails in the middle of a file. The blocks that are there come out before the error.</summary>
    [Fact]
    public async Task ReadAsync_ALaterPartFails_GivesTheBlocksBeforeItFirst()
    {
        StoredEntry[] entries = EntriesOf("1 2", "3 4 | 5 6", "9");
        int gets = 0;
        // The second file ends in its third part. Its first block is whole by then.
        int part = (entries[1].Bytes.Length / 2) - 10;

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Part = part,
                Answer = (name, _) =>
                    entries[1].IsNamed(name) && ++gets == 3 ? StoredPartition.Refusal(503, "ServerBusy") : null,
            }
        );

        came.Numbers.ShouldBe([1, 2, 3, 4]);
        came.Failure.ShouldNotBeNull().LastSequenceNumber.ShouldBe(4);
        gets.ShouldBe(3);
    }

    /// <summary>The decoder's errors say the last event of the file before, and a new start, as from memory.</summary>
    [Theory]
    [InlineData("1 2", "3!Damaged", "9")]
    [InlineData("1 2", "!CannotBeUsed", "9")]
    [InlineData("1 2", "3 4-o", "9")]
    [InlineData("1 2", "3 3", "9")]
    [InlineData("5 6", "2@9000", "9")]
    public async Task ReadAsync_AFileIsAtFault_SaysWhatTheReaderFromMemorySays(params string[] sketches)
    {
        StoredEntry[] entries = EntriesOf(sketches);

        Came came = await ReadAsync(entries);

        came.Failure.ShouldBeNull();
        CaptureFormatException error = came.Error.ShouldBeOfType<CaptureFormatException>();
        error.LastSequenceNumber.ShouldBe(came.Numbers[^1]);
        error.NewStart.ShouldNotBeNull();
        came.Lines.Append(LineOf(error)).ShouldBe(FromMemory(entries));
    }

    /// <summary>A folder can have the name of a file. It is passed over without a word, wherever it stands, and storage is asked once about it.</summary>
    [Fact]
    public async Task ReadAsync_FoldersBetweenFiles_ArePassedOver()
    {
        StoredEntry[] entries = EntriesOf(
            [],
            FileSketch.Of("1").InAList(0).Bytes.ToArray(),
            [],
            FileSketch.Of("2").InAList(0).Bytes.ToArray(),
            []
        );
        foreach (int place in (int[])[0, 2, 4])
        {
            entries[place] = entries[place] with { State = EntryState.Folder };
        }

        Came came = await ReadAsync(entries);

        came.Numbers.ShouldBe([1, 2]);
        (came.Failure, came.Error).ShouldBe((null, null));
        came.Asked.ShouldBe(entries.Select(entry => $"{(entry.Bytes.Length == 0 ? "HEAD" : "GET")} {entry.Name}"));
    }

    /// <summary>The listing gives one name twice: as a folder, and as a file with bytes. The file is read (ITEM-23).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AFolderBesideAFileOfItsName_ReadsTheFile(bool isListedFirst)
    {
        StoredEntry[] files = EntriesOf("1", "2", "3");
        StoredEntry folder = new(files[1].Name, [], EntryState.Folder);

        // The server lists from the last to the first.
        Came came = await ReadAsync(
            isListedFirst ? [files[0], files[1], folder, files[2]] : [files[0], folder, files[1], files[2]]
        );

        came.Numbers.ShouldBe([1, 2, 3]);
        (came.Failure, came.Error).ShouldBe((null, null));
        came.Requests.Count(request => request.Method is "HEAD").ShouldBeLessThanOrEqualTo(1);
    }

    /// <summary>
    /// One name stands on two pages: without a byte or a length on the first, and with its bytes on the second. The last entry counts, over all pages (decision 0108), so
    /// storage isn't asked what the name is.
    /// </summary>
    [Theory]
    [InlineData(EntryState.Sound)]
    [InlineData(EntryState.NoLength)]
    public async Task ReadAsync_ALaterPageHasTheLengthOfAName_ReadsTheFileWithoutAQuestion(EntryState first)
    {
        StoredEntry[] files = EntriesOf("1", "2", "3", "4");
        StoredEntry unclear = new(files[1].Name, [], first);

        // The server lists from the last to the first, with two entries on a page.
        Came came = await ReadAsync([files[0], files[1], files[2], unclear, files[3]]);

        came.Numbers.ShouldBe([1, 2, 3, 4]);
        (came.Failure, came.Error).ShouldBe((null, null));
        came.Asked.ShouldBe(files.Select(file => $"GET {file.Name}"));
    }

    /// <summary>A file without a byte is damaged, and storage has to say first that it is no folder. Any other answer ends the read too.</summary>
    [Theory]
    [InlineData(EntryState.Changed, nameof(FileFailureKind.Changed), 9L)]
    [InlineData(EntryState.Gone, nameof(FileFailureKind.Gone), 9L)]
    public async Task ReadAsync_AnEmptyEntryIsNoLongerTheListedOne_EndsWithAnError(
        EntryState state,
        string kind,
        long newStart
    )
    {
        StoredEntry[] entries = EntriesOf("1", "2", "9");
        entries[1] = entries[1] with { Bytes = [], State = state };

        Came came = await ReadAsync(entries);

        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        ($"{failure.Kind}", failure.LastSequenceNumber, failure.NewStart).ShouldBe((kind, 1, newStart));
        came.Numbers.ShouldBe([1]);
    }

    /// <summary>
    /// Storage's answer about an empty file doesn't say which version it is. The file can be another one than the listed one, and it can be sound, so somebody has to
    /// look, and no new start is looked for behind it.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheAnswerAboutAnEmptyFileHasNoETag_EndsWithAnError()
    {
        StoredEntry[] entries = EntriesOf("1", "2", "9");
        entries[1] = entries[1] with { Bytes = [] };

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Answer = (_, request) =>
                    request.Method is "HEAD" ? ServerAnswer.Of(200, headers: "x-ms-resource-type: file\r\n") : null,
            }
        );

        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.Obstacle).ShouldBe((FileFailureKind.SomebodyHasToAct, FileObstacle.NoETagInTheAnswer));
        (failure.FileName, failure.LastSequenceNumber, failure.NewStart).ShouldBe((entries[1].Name, 1, null));
        came.Asked.ShouldBe([$"GET {entries[0].Name}", $"HEAD {entries[1].Name}"]);
    }

    /// <summary>A listing may leave a length out. Storage is asked for it then, and the file is read like every other.</summary>
    [Fact]
    public async Task ReadAsync_TheListingHasNoLength_AsksForItAndReadsTheFile()
    {
        StoredEntry[] entries = EntriesOf("1", "2 | 3", "4");
        entries[1] = entries[1] with { State = EntryState.NoLength };

        Came came = await ReadAsync(entries);

        came.Numbers.ShouldBe([1, 2, 3, 4]);
        (came.Failure, came.Error).ShouldBe((null, null));
        came.Asked.ShouldBe([
            $"GET {entries[0].Name}",
            $"HEAD {entries[1].Name}",
            $"GET {entries[1].Name}",
            $"GET {entries[2].Name}",
        ]);
    }

    /// <summary>
    /// A new read at the number that the error names must not give an event twice. So a number that was looked for behind the file is greater than the last one, or the
    /// error has none (ITEM-22).
    /// </summary>
    [Theory]
    [InlineData("4", null)]
    [InlineData("5", null)]
    [InlineData("6", 6L)]
    public async Task ReadAsync_TheNextFileBeginsAtOrBelowTheLastEvent_NamesNoNewStart(string next, long? newStart)
    {
        StoredEntry[] entries = EntriesOf("4 5", "6", next);
        entries[1] = entries[1] with { State = EntryState.Gone };

        (await ReadAsync(entries)).Failure.ShouldNotBeNull().NewStart.ShouldBe(newStart);

        CaptureFormatException error = (
            await ReadAsync(EntriesOf("4 5!Damaged", next))
        ).Error.ShouldBeOfType<CaptureFormatException>();
        (error.LastSequenceNumber, error.NewStart).ShouldBe((5, newStart));
    }

    [Fact]
    public async Task ReadAsync_AnEmptyFile_IsDamaged()
    {
        StoredEntry[] entries = EntriesOf("1", "2", "9");
        entries[1] = entries[1] with { Bytes = [] };

        Came came = await ReadAsync(entries);

        came.Lines.Concat(EndOf(came)).ShouldBe(FromMemory(entries));
        came.Error.ShouldBeOfType<CaptureFormatException>().NewStart.ShouldBe(9);
    }

    [Theory]
    [InlineData(403, "AuthorizationFailure", nameof(FileFailureKind.SomebodyHasToAct))]
    [InlineData(503, "ServerBusy", nameof(FileFailureKind.RequestFailed))]
    public async Task ReadAsync_TheQuestionAboutAFolderFails_EndsWithAnError(int status, string code, string kind)
    {
        StoredEntry[] entries = EntriesOf("1", "2", "9");
        entries[1] = entries[1] with { Bytes = [] };

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Answer = (_, request) => request.Method is "HEAD" ? StoredPartition.Refusal(status, code) : null,
            }
        );

        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        ($"{failure.Kind}", failure.FileName, failure.LastSequenceNumber).ShouldBe((kind, entries[1].Name, 1));
        came.Numbers.ShouldBe([1]);
    }

    /// <summary>What can go wrong while the reader looks for a new start behind a file that is of no use.</summary>
    public enum InTheSearch
    {
        StorageRefuses,
        TheStrategyThrows,
        TheProgramCancels,
        TheNextFileIsDamaged,
    }

    /// <summary>The search for a new start ends at whatever goes wrong. The first error stands, without a number (ITEM-22).</summary>
    [Theory]
    [InlineData(InTheSearch.StorageRefuses)]
    [InlineData(InTheSearch.TheStrategyThrows)]
    [InlineData(InTheSearch.TheProgramCancels)]
    [InlineData(InTheSearch.TheNextFileIsDamaged)]
    public async Task ReadAsync_SomethingFailsBehindABadFile_TheFirstErrorStands(InTheSearch what)
    {
        StoredEntry[] entries = EntriesOf(
            "1",
            "2",
            what is InTheSearch.TheNextFileIsDamaged ? "!CannotBeUsed" : "9",
            "10"
        );
        entries[1] = entries[1] with { State = EntryState.Gone };
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Stop = program.Token,
                Answer = (name, _) =>
                    what is InTheSearch.StorageRefuses && entries[2].IsNamed(name)
                        ? StoredPartition.Refusal(403, "AuthorizationFailure")
                        : null,
                Strategy = new CountedTries
                {
                    InEnded = number =>
                    {
                        if (number == 3 && what is InTheSearch.TheProgramCancels)
                        {
                            program.Cancel();
                        }
                        if (number == 3 && what is InTheSearch.TheStrategyThrows)
                        {
                            throw new InvalidOperationException("made up");
                        }
                    },
                },
            }
        );

        came.Error.ShouldBeNull();
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.FileName).ShouldBe((FileFailureKind.Gone, entries[1].Name));
        (failure.LastSequenceNumber, failure.NewStart).ShouldBe((1, null));
        came.Requests.Count.ShouldBe(3);
    }

    /// <summary>A block that failed can have taken much memory, and the search can go through many files.</summary>
    [Fact]
    public async Task ReadAsync_TheSearchBehindABadFile_StartsWithoutTheMemoryOfTheRead()
    {
        StorageFilesReader? reader = null;
        int? room = null;
        int parts = 0;

        await StoredPartition.ReadAsync(
            EntriesOf("1!Damaged", "9"),
            new PartitionRead
            {
                Around = work =>
                {
                    room = ++parts == 2 ? reader.ShouldNotBeNull().Events.EnsureCapacity(0) : null;
                    return work;
                },
            },
            async opened =>
            {
                reader = opened;
                (await opened.ReadAsync()).ShouldBe(PartitionItem.Events);
                opened.Events.EnsureCapacity(0).ShouldBeGreaterThan(0);
                await Should.ThrowAsync<CaptureFormatException>(async () => await opened.ReadAsync());
            }
        );

        room.ShouldBe(0);
    }

    /// <summary>What the program threw comes out as it is, and the read is over.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrows_ThatComesOut()
    {
        InvalidOperationException thrown = new("made up");

        Came came = await ReadAsync(
            EntriesOf("1", "2", "3"),
            new PartitionRead
            {
                Strategy = new CountedTries
                {
                    InEnded = number =>
                    {
                        if (number == 2)
                        {
                            throw thrown;
                        }
                    },
                },
            }
        );

        came.Error.ShouldBeSameAs(thrown);
        came.Numbers.ShouldBe([1]);
    }

    /// <summary>Says that memory was lacking for each try.</summary>
    private sealed class LacksMemory<T> : IRequestWork<StorageAnswer<T>>
    {
        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<TryAnswer<StorageAnswer<T>>> SendAsync(ITryReport report, CancellationToken stop) =>
            Task.FromResult(
                new TryAnswer<StorageAnswer<T>>(
                    new TryOutcome(Failure: null) { LacksMemory = true },
                    new StorageAnswer<T>(AnswerFault.NoMemory, head: null)
                )
            );

        public void TryIsOver(bool counts) { }
    }

    /// <summary>That is no failure of storage and no fault of the file.</summary>
    [Fact]
    public async Task ReadAsync_MemoryIsLackingForAPart_ThatComesOut()
    {
        int parts = 0;

        Came came = await ReadAsync(
            EntriesOf("1", "2", "3"),
            new PartitionRead { Around = work => ++parts == 2 ? new LacksMemory<int>() : work }
        );

        came.Error.ShouldBeOfType<OutOfMemoryException>();
        came.Failure.ShouldBeNull();
        came.Numbers.ShouldBe([1]);
        parts.ShouldBe(2);
    }

    [Fact]
    public async Task ReadAsync_CancelledBeforeItBegins_AsksForNothing()
    {
        Came came = await ReadAsync(EntriesOf("1"), new PartitionRead { Stop = new CancellationToken(canceled: true) });

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Requests.ShouldBeEmpty();
    }

    /// <summary>
    /// The program cancels as an answer comes. The block that Spruit is working on still comes out if that brings its last bytes, and no other one (decision 0104,
    /// point 7).
    /// </summary>
    [Fact]
    public async Task ReadAsync_CancelledAsABlockIsWhole_GivesThatBlockAndNoOther()
    {
        StoredEntry[] entries = EntriesOf("1 2 | 3 | 4", "5");
        // The first part ends in the first block, and the second one brings all the rest.
        int part = (int)CaptureHeader.Read(CaptureWindow.Whole(entries[0].Bytes), CaptureLimits.Default).End + 10;
        (2 * part).ShouldBeGreaterThanOrEqualTo(entries[0].Bytes.Length);
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Part = part,
                Stop = program.Token,
                Strategy = new CountedTries
                {
                    InEnded = number =>
                    {
                        if (number == 2)
                        {
                            program.Cancel();
                        }
                    },
                },
            }
        );

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Numbers.ShouldBe([1, 2]);
        came.Requests.Count.ShouldBe(2);
    }

    /// <summary>A list can have a great many entries that could be folders. After a cancellation, storage is asked about no further one.</summary>
    [Fact]
    public async Task ReadAsync_CancelledAmongManyFolders_AsksAboutNoOther()
    {
        StoredEntry[] entries =
        [
            .. Enumerable
                .Range(0, 50)
                .Select(index => new StoredEntry(StoredPartition.NameAt(index), [], EntryState.Folder)),
        ];
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Stop = program.Token,
                Strategy = new CountedTries
                {
                    InEnded = number =>
                    {
                        if (number == 5)
                        {
                            program.Cancel();
                        }
                    },
                },
            }
        );

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Requests.Count.ShouldBe(5);
    }

    /// <summary>
    /// The program cancels as a request arrives, and the server keeps its answer to itself. The read ends without it. The request has no limit, and the test gives up
    /// before a try ends for its silence. Either would end the read too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_CancelledDuringARequest_DoesNotWaitForTheAnswer(bool isTheQuestion)
    {
        StoredEntry[] entries = EntriesOf("1");
        entries[0] = isTheQuestion ? entries[0] with { Bytes = [], State = EntryState.Folder } : entries[0];
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        using SemaphoreSlim never = new(0);

        Came came = await ReadAsync(
                entries,
                new PartitionRead
                {
                    Stop = program.Token,
                    Answer = (_, _) =>
                    {
                        program.Cancel();
                        return new ServerAnswer(
                            200,
                            [
                                [],
                            ],
                            Before: async () => await never.WaitAsync(Cancel),
                            SplitsHeaders: true
                        );
                    },
                }
            )
            .WaitAsync(RequestWait.LongestSilence / 2, Cancel);

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Failure.ShouldBeNull();
        came.Requests.Count.ShouldBe(1);
    }

    /// <summary>The file is in the archive tier, which needs no request to be known. The program has cancelled before, so it hears that.</summary>
    [Fact]
    public async Task ReadAsync_CancelledBeforeAFileThatCannotBeRead_IsCancelled()
    {
        StoredEntry[] entries = EntriesOf("1");
        entries[0] = entries[0] with { State = EntryState.Archived };

        Came came = await ReadAsync(entries, new PartitionRead { Stop = new CancellationToken(canceled: true) });

        came.Error.ShouldBeAssignableTo<OperationCanceledException>();
        came.Failure.ShouldBeNull();
    }

    /// <summary>A program that is slow holds the read up: a request begins only when it asks for more.</summary>
    [Fact]
    public async Task ReadAsync_TheProgramHasAnItem_NoRequestBegins()
    {
        int began = 0;
        List<int> beganByThen = [];

        await StoredPartition.ReadAsync(
            EntriesOf("1", "2", "3"),
            new PartitionRead
            {
                Around = work =>
                {
                    began++;
                    return work;
                },
            },
            async reader =>
            {
                beganByThen.Add(began);
                while (await reader.ReadAsync() is PartitionItem.Events && beganByThen.Count < MostItems)
                {
                    beganByThen.Add(began);
                }
            }
        );

        beganByThen.ShouldBe([0, 1, 2, 3]);
    }

    /// <summary>A read without an event is no failure (ITEM-22). The numbers say whether there was a file, and whether a name was nearly right.</summary>
    [Fact]
    public async Task FileCount_NoNameFits_IsZeroAndTheOthersAreCounted()
    {
        byte[] file = EntriesOf("1")[0].Bytes;
        StoredEntry[] entries =
        [
            new("contoso/orders/0/2026/12/17/22/21/14 (1).avro", file),
            new("contoso/orders/0/2026/12/17/22/21/14.avro.bak", file),
            new("contoso/orders/0/2026/12/17/22/21/14", file),
        ];
        (int, long) counted = default;
        PartitionItem item = PartitionItem.Events;

        await StoredPartition.ReadAsync(entries, new PartitionRead(), async reader =>
        {
            item = await reader.ReadAsync();
            counted = (reader.FileCount, reader.AlmostFitting);
        });

        item.ShouldBe(PartitionItem.End);
        counted.ShouldBe((0, 3));
    }

    [Fact]
    public async Task FileCount_AfterARead_CountsTheFilesOfThePartitionAlone()
    {
        StoredEntry[] entries = [.. EntriesOf("1", "2"), new("contoso/orders/0/2026/12/17/22/21/14.avro.bak", [0])];
        (int, long) counted = default;

        await StoredPartition.ReadAsync(entries, new PartitionRead(), async reader =>
        {
            (await LastItemAsync(reader)).ShouldBe(PartitionItem.End);
            counted = (reader.FileCount, reader.AlmostFitting);
        });

        counted.ShouldBe((2, 1));
    }

    /// <summary>The layer for faults meets the first try of each question and of each part. The next try mends it, and nothing is lost or comes twice.</summary>
    [Theory]
    [InlineData(RequestFault.Refuse)]
    [InlineData(RequestFault.CutOff)]
    public async Task ReadAsync_FirstTriesAreRefusedOrCutOff_GivesTheSame(RequestFault fault)
    {
        StoredEntry[] entries =
        [
            .. EntriesOf("1 2 | 3", "4"),
            new(StoredPartition.NameAt(2), [], EntryState.Folder),
            new(StoredPartition.NameAt(3), EntriesOf("5")[0].Bytes),
        ];

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Part = 300,
                Strategy = new CountedTries(most: 2),
                Around = work => new RequestFaultLayer<int>(work, fault) { CutsAfter = 100 },
                AroundQuestion = work => new RequestFaultLayer<EntryProperties>(work, fault),
            }
        );

        came.Numbers.ShouldBe([1, 2, 3, 4, 5]);
        (came.Failure, came.Error).ShouldBe((null, null));
    }

    /// <summary>A reply is held back or lost until the limit. The read ends with that, for a part and for the question about a folder.</summary>
    [Theory]
    [InlineData(RequestFault.Delay, false)]
    [InlineData(RequestFault.Delay, true)]
    [InlineData(RequestFault.LoseReply, false)]
    [InlineData(RequestFault.LoseReply, true)]
    public async Task ReadAsync_AReplyIsHeldBackOrLost_EndsWithTheLimit(RequestFault fault, bool isTheQuestion)
    {
        StoredEntry[] entries = EntriesOf("1", "2", "3");
        entries[1] = isTheQuestion ? entries[1] with { Bytes = [], State = EntryState.Folder } : entries[1];
        int parts = 0;

        Came came = await ReadAsync(
            entries,
            new PartitionRead
            {
                Limit = TimeSpan.FromSeconds(2),
                Around = work => ++parts == 2 ? new RequestFaultLayer<int>(work, fault) : work,
                AroundQuestion = work => new RequestFaultLayer<EntryProperties>(work, fault),
            }
        );

        came.Numbers.ShouldBe([1]);
        StorageFilesFailure failure = came.Failure.ShouldNotBeNull();
        (failure.Kind, failure.FileName).ShouldBe((FileFailureKind.RequestFailed, entries[1].Name));
        failure.Request.ShouldNotBeNull().End.Reason.ShouldBe(RequestEndReason.TimeIsUp);
    }

    /// <summary>A program can keep the reader after the read has ended, in whichever way. The list can be long.</summary>
    [Theory]
    [InlineData(EntryState.Sound, false)]
    [InlineData(EntryState.Gone, false)]
    [InlineData(EntryState.Sound, true)]
    public async Task ReadAsync_AfterTheEnd_HoldsNeitherTheListNorEvents(EntryState second, bool isClosedEarly)
    {
        StoredEntry[] entries = EntriesOf("1", "2");
        entries[1] = entries[1] with { State = second };
        WeakReference? list = null;
        bool isAlive = true;

        await StoredPartition.ReadAsync(
            entries,
            new PartitionRead { Listed = files => list = new WeakReference(files) },
            async reader =>
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Events);
                if (isClosedEarly)
                {
                    reader.Close();
                    (await reader.ReadAsync()).ShouldBe(PartitionItem.End);
                }
                else
                {
                    (await LastItemAsync(reader)).ShouldBe(
                        second is EntryState.Gone ? PartitionItem.Failed : PartitionItem.End
                    );
                }
                // The thread on which the read has ended can still be in its methods, which hold the list. That passes.
                Stopwatch waited = Stopwatch.StartNew();
                while ((isAlive = IsAlive(list)) && waited.Elapsed < s_longEnough)
                {
                    await Task.Yield();
                }
                reader.Events.EnsureCapacity(0).ShouldBe(0);
                GC.KeepAlive(reader);
            }
        );

        isAlive.ShouldBeFalse();
    }

    /// <summary>Whether the reader holds a file. The reader of a file has the window of its bytes, and nobody else has.</summary>
    private static bool HoldsAFile(StorageFilesReader reader) =>
        typeof(StorageFilesReader)
            .GetField("_file", BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .GetValue(reader) is StorageFileReader;

    /// <summary>The bytes of a file can be many. A program can keep the reader after the read has ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AfterTheEnd_HoldsNoBytesOfAFile(bool isClosedEarly) =>
        await StoredPartition.ReadAsync(EntriesOf("1 | 2"), new PartitionRead(), async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Events);
            HoldsAFile(reader).ShouldBeTrue();
            if (isClosedEarly)
            {
                reader.Close();
            }
            (await LastItemAsync(reader)).ShouldBe(PartitionItem.End);

            HoldsAFile(reader).ShouldBeFalse();
        });

    /// <summary>When the next file is asked for, the one before has been let go. So there is never more than one file's window.</summary>
    [Fact]
    public async Task ReadAsync_TheNextFileBegins_HoldsNoBytesOfTheOneBefore()
    {
        StoredEntry[] entries = EntriesOf("1 | 2", "3");
        entries[1] = entries[1] with { Bytes = [] };
        StorageFilesReader? reader = null;
        bool? holds = null;

        // The second entry has no byte, so storage is asked about it. That is the moment to look.
        PartitionRead how = new()
        {
            AroundQuestion = work =>
            {
                holds = HoldsAFile(reader.ShouldNotBeNull());
                return work;
            },
        };

        await StoredPartition.ReadAsync(entries, how, async opened =>
        {
            reader = opened;
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Events);
            HoldsAFile(reader).ShouldBeTrue();
            CaptureFormatException error = await Should.ThrowAsync<CaptureFormatException>(() => LastItemAsync(reader));
            (error.FileName, error.LastSequenceNumber).ShouldBe(
                (entries[1].Name, 2),
                "the first file was read to its end"
            );
        });

        holds.ShouldBe(false);
    }

    /// <summary>Reads until something other than events comes.</summary>
    private static async Task<PartitionItem> LastItemAsync(StorageFilesReader reader)
    {
        for (int items = 0; items < MostItems; items++)
        {
            PartitionItem item = await reader.ReadAsync();
            if (item is not PartitionItem.Events)
            {
                return item;
            }
        }
        throw new InvalidOperationException("the read doesn't end");
    }

    /// <summary>Not inlined, so that nothing here is still on the caller's stack when it collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference? list)
    {
        GC.Collect();
        return list.ShouldNotBeNull().IsAlive;
    }

    /// <summary>Once it is warm and the bytes are there, going from block to block costs what decoding the blocks costs, and nothing else.</summary>
    [Fact]
    public async Task ReadAsync_OnceWarm_AllocatesNoMoreThanTheBlocks()
    {
        const int Rounds = 10;
        byte[] file = CaptureFileTests.FileOfBlocks([.. Enumerable.Repeat(1, (Rounds * Allocations.Groups) + 1)]);
        CaptureFileReader blocks = new(file, CaptureLimits.Default, new ReadState());
        bool more = blocks.ReadBlock();
        long byBlock = Allocations.InRounds(Rounds, () => more &= blocks.ReadBlock());
        long allocated = 0;

        await StoredPartition.ReadAsync(EntriesOf(file), new PartitionRead(), async reader =>
        {
            more &= await reader.ReadAsync() is PartitionItem.Events;
            allocated = Allocations.InRounds(Rounds, () =>
            {
                ValueTask<PartitionItem> next = reader.ReadAsync();
                // Without a request, it does not wait.
                more &= next.IsCompletedSuccessfully;
#pragma warning disable VSTHRD002 // It is over, as the line above has seen.
                more &= next.GetAwaiter().GetResult() is PartitionItem.Events;
#pragma warning restore VSTHRD002
            });
        });

        more.ShouldBeTrue();
        allocated.ShouldBe(byBlock);
    }
}
