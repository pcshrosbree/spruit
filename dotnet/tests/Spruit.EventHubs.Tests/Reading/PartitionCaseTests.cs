using System.Globalization;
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
/// The partition cases in <c>testdata/partition/</c>, which the Rust implementation reads too.
/// </summary>
public sealed class PartitionCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int AtLeast = 282;

    internal static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "partition");

    /// <summary>These only storage can say of a file. A file in memory has a length, and nobody refuses it.</summary>
    private static readonly string[] s_ofStorageAlone = ["empty-without-an-etag", "length-unknown", "refused"];

    private static IEnumerable<string> Names() =>
        Directory.EnumerateDirectories(s_root).Select(folder => Path.GetFileName(folder)).Order(StringComparer.Ordinal);

    /// <summary>What storage does with the files of a case. Empty if the case says nothing of it.</summary>
    private static string[] StatesOf(string name) =>
        JsonOf(Path.Combine(s_root, name), "case.json").TryGetProperty("storage", out JsonElement storage)
            ? [.. ItemsOf(storage).Select(one => $"{one.GetProperty("state")}")]
            : [];

    /// <summary>Every case. Only a read from storage can play them all.</summary>
    public static TheoryData<string> AllCases() => [.. Names()];

    /// <summary>The cases that files in memory can play too.</summary>
    public static TheoryData<string> Cases() =>
        [.. Names().Where(name => !StatesOf(name).Any(s_ofStorageAlone.Contains))];

    /// <summary>The cases in which storage does something with a file.</summary>
    public static TheoryData<string> CasesWithStorage() => [.. Names().Where(name => StatesOf(name).Length > 0)];

    internal static JsonElement JsonOf(string folder, string file)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, file)));
        return document.RootElement.Clone();
    }

    /// <summary>The start of a case.</summary>
    internal static Start StartOf(JsonElement question)
    {
        JsonElement start = question.GetProperty("start");
        if (start.ValueKind is JsonValueKind.String)
        {
            return start.GetString() switch
            {
                "earliest" => new Start.Earliest(),
                "newest" => new Start.Newest(),
                string other => throw new InvalidDataException(other),
                null => throw new InvalidDataException("no start"),
            };
        }
        using JsonElement.ObjectEnumerator properties = start.EnumerateObject();
        JsonProperty property = properties.Single();
        JsonElement value = property.Value;
        return property.Name switch
        {
            "at_sequence_number" => new Start.AtNumber(value.GetInt64()),
            "after_sequence_number" => new Start.AtNumber(checked(value.GetInt64() + 1)),
            "at_time" => new Start.AtTime(TimeOf($"{value}")),
            "at_offset" => AtOffsetOf(value),
            "after_offset" when AtOffsetOf(value) is var (offset, number) => new Start.AfterOffset(offset, number),
            // Only an event that the program has had gives a merge time.
            "after_event" => ResumeOf(question, value, TimeOf($"{value.GetProperty("merge_time")}")),
            "after_undelivered_event" => ResumeOf(question, value, mergeTime: null),
            "at_event" => ResumeOf(question, value, mergeTime: null) with { IsDue = true },
            _ => throw new InvalidDataException(property.Name),
        };
    }

    /// <summary>The offset alone, or an object that has the number too.</summary>
    private static Start.AtOffset AtOffsetOf(JsonElement value) =>
        value.ValueKind is JsonValueKind.Object
            ? new($"{value.GetProperty("offset")}", value.GetProperty("seq").GetInt64())
            : new($"{value}");

    private static Start.Resume ResumeOf(JsonElement question, JsonElement start, DateTimeOffset? mergeTime) =>
        new(ReferenceOf(start), IsDue: false, mergeTime, question.TryGetProperty("past_unreadable", out _));

    /// <summary>The event that a case gives with all three fields.</summary>
    private static Reference ReferenceOf(JsonElement found) =>
        new(
            new EventPosition(found.GetProperty("seq").GetInt64(), TimeOf($"{found.GetProperty("enqueued")}")),
            $"{found.GetProperty("offset")}"
        );

    /// <summary>A time with three or seven digits after the second.</summary>
    private static DateTimeOffset TimeOf(string text) =>
        DateTimeOffset.ParseExact(
            text,
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal
        );

    /// <summary>
    /// The files of a case, each with a name that sorts in this order. One that storage does not give has its state in place of
    /// its bytes.
    /// </summary>
    internal static ListedFile[] FilesOf(string folder, JsonElement question)
    {
        Dictionary<string, Unavailable> states = new(StringComparer.Ordinal);
        HashSet<string> empty = new(StringComparer.Ordinal);
        if (question.TryGetProperty("storage", out JsonElement storage))
        {
            foreach (JsonElement one in ItemsOf(storage))
            {
                string file = $"{one.GetProperty("file")}";
                string? state = one.GetProperty("state").GetString();
                if (state is "empty")
                {
                    _ = empty.Add(file);
                    continue;
                }
                states[file] = state switch
                {
                    "changed" or "empty-and-changed" => Unavailable.Changed,
                    "gone" => Unavailable.Gone,
                    "archived" => Unavailable.InArchiveTier,
                    string other => throw new InvalidDataException(other),
                    null => throw new InvalidDataException("no state"),
                };
            }
        }
        return
        [
            .. PathsOf(question)
                .Select(
                    (path, index) =>
                    {
                        string name = $"namespace/hub/0/{index:D2}.avro";
                        return states.TryGetValue(path, out Unavailable state)
                            ? new ListedFile(name, state)
                            : new ListedFile(
                                name,
                                empty.Contains(path) ? [] : File.ReadAllBytes(Path.Combine(folder, path))
                            );
                    }
                ),
        ];
    }

    internal static string[] PathsOf(JsonElement question) =>
        [.. ItemsOf(question.GetProperty("files")).Select(path => $"{path}")];

    [Fact]
    public void Cases_Shared_AreNotFewerThanExpected()
    {
        AllCases().Count.ShouldBeGreaterThanOrEqualTo(AtLeast);
        Cases().Count.ShouldBeGreaterThanOrEqualTo(AtLeast - 6);
        CasesWithStorage().Count.ShouldBeGreaterThanOrEqualTo(83);
        // No state has lost its last case. A case with another one needs the words for it in both readers of these cases.
        Names()
            .SelectMany(StatesOf)
            .Distinct(StringComparer.Ordinal)
            .ShouldBe(
                [
                    "archived",
                    "changed",
                    "empty",
                    "empty-and-changed",
                    "empty-without-an-etag",
                    "gone",
                    "length-unknown",
                    "refused",
                ],
                ignoreOrder: true
            );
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
        ListedFile[] files = FilesOf(folder, question);

        Seen seen = ReadAll(files, StartOf(question), IncludesOffset(question));
        FirstCheckpoints.ShouldBe(seen.First, StartOf(question), FirstCheckpoints.Of(question, StartOf));

        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        seen.Lines.Count.ShouldBe(expected.Length);
        foreach ((JsonNode line, string wanted) in seen.Lines.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line}\n{wanted}");
        }
        JsonElement events = JsonOf(folder, "events.json");
        JsonElement[] stored = [.. PathsOf(question).Select(path => events.GetProperty(path))];
        // A file that cannot be had, or that is empty, gives no event, whatever the folder of the case has for it.
        CheckEvents(seen, [.. stored.Where((_, index) => !files[index].Bytes.IsEmpty)]);
        switch ((seen.Error, seen.Failure))
        {
            case (CaptureFormatException error, null):
                CheckError(error, question, files, stored, seen.Numbers.Count);
                break;
            case (null, FilesFailure failure):
                CheckFailure(failure, question, NamesOf(files));
                break;
            default:
                (seen.Error, seen.Failure).ShouldBe((null, null));
                break;
        }
    }

    /// <summary>The step in front of the first item changes nothing in the stream. It gives the place, and does no more for that than the start needs.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void Read_PartitionCaseBehindTheStep_GivesTheSameStreamAndCheckpoint(string name)
    {
        string folder = Path.Combine(s_root, name);
        JsonElement question = JsonOf(folder, "case.json");
        ListedFile[] files = FilesOf(folder, question);
        Start start = StartOf(question);
        Start? first = FirstCheckpoints.Of(question, StartOf);
        Seen without = ReadAll(files, start, IncludesOffset(question));
        bool isToldTwice = false;

        Seen seen = ReadAll(files, start, IncludesOffset(question), reader =>
        {
            if (!reader.FindFirstCheckpoint())
            {
                return false;
            }
            FirstCheckpoints.ShouldBeKnown(reader.FirstCheckpoint, start, first);
            isToldTwice = reader.FindFirstCheckpoint();
            FirstCheckpoints.ShouldBeKnown(reader.FirstCheckpoint, start, first);
            return true;
        });

        seen.Lines.Select(static line => line.ToJsonString())
            .ShouldBe(without.Lines.Select(static line => line.ToJsonString()));
        (seen.Error?.Message, seen.Failure?.FileName).ShouldBe((without.Error?.Message, without.Failure?.FileName));
        FirstCheckpoints.ShouldBe(seen.First, start, first);
        isToldTwice.ShouldBe(start is not Start.Newest || without.Error is null && without.Failure is null);
    }

    internal static bool IncludesOffset(JsonElement question) => question.GetProperty("include_offset").GetBoolean();

    /// <summary>
    /// The reader has every event's offset, also if the case does not ask for it, and a batch has the events of one block.
    /// </summary>
    private static void CheckEvents(Seen seen, JsonElement[] stored)
    {
        if (seen.Numbers.Count == 0)
        {
            seen.Batches.ShouldBeEmpty();
            return;
        }
        // From the event on at which the read starts. Two histories can have an event with the same number and offset. Only the
        // time tells those apart.
        string? time = seen
            .Lines.Select(line => line["event"]?["enqueued"]?.GetValue<string>())
            .First(time => time is not null);
        (long, string?, string?) first = (seen.Numbers[0], seen.Offsets[0], time);
        int skipped = stored
            .SelectMany(NumbersOf)
            .Zip(stored.SelectMany(CanonicalForm.OffsetsOf), stored.SelectMany(TimesOf))
            .TakeWhile(found => found != first)
            .Count();
        int given = seen.Offsets.Count;
        seen.Offsets.ShouldBe(stored.SelectMany(CanonicalForm.OffsetsOf).Skip(skipped).Take(given));
        seen.Batches.ShouldBe(BatchesOf(stored.SelectMany(BlocksOf), skipped, given));
        CheckCheckpoints(seen);
    }

    /// <summary>
    /// The checkpoint after each event has its number and times from the event's line, and its offset, all of which have been compared with the case by now.
    /// </summary>
    private static void CheckCheckpoints(Seen seen)
    {
        JsonNode[] events = [.. seen.Lines.Select(line => line["event"]).OfType<JsonNode>()];
        seen.Checkpoints.Count.ShouldBe(events.Length);
        foreach ((JsonNode given, string offset, Checkpoint place) in events.Zip(seen.Offsets, seen.Checkpoints))
        {
            JsonObject after = new()
            {
                ["seq"] = given["seq"]?.DeepClone(),
                ["offset"] = offset,
                ["enqueued"] = given["enqueued"]?.DeepClone(),
                ["merge_time"] = given["merge_time"]?.DeepClone(),
            };
            JsonNode found = CheckpointLines.Written(place);
            JsonNode.DeepEquals(found, after).ShouldBeTrue($"{found}\n{after}");
        }
    }

    private static string[] NamesOf(ListedFile[] files) => [.. files.Select(file => file.Name)];

    /// <summary>The place in the list of the file that an error names.</summary>
    private static int IndexOf(string[] names, string? name)
    {
        int index = Array.IndexOf(names, name);
        index.ShouldBeGreaterThanOrEqualTo(0, "the error names a file of the list");
        return index;
    }

    internal static void CheckNewStart(long? found, JsonElement question)
    {
        JsonElement newStart = question.GetProperty("new_start");
        found.ShouldBe(newStart.ValueKind is JsonValueKind.Null ? null : newStart.GetInt64());
    }

    /// <summary>What the error of a case says of a file whose bytes are there.</summary>
    private static void CheckError(
        CaptureFormatException error,
        JsonElement question,
        ListedFile[] files,
        JsonElement[] stored,
        int given
    )
    {
        int failed = IndexOf(NamesOf(files), error.FileName);
        string path = PathsOf(question)[failed];
        ReadOnlyMemory<byte> bytes = files[failed].Bytes;
        error.Error.ShouldNotBe(CaptureError.LimitExceeded, "the file cannot be used");
        CheckNewStart(error.NewStart, question);
        bool stopped = question.TryGetProperty("stopped_at", out JsonElement at);
        error.SequenceNumber.ShouldBe(stopped ? at.GetInt64() : null);
        if (error.SequenceNumber is long number)
        {
            (int file, int place) = EventAtFault(question, stored, number, given);
            file.ShouldBe(failed);
            (error.Offset, error.Record).ShouldBe(CanonicalForm.PlaceAfter(place, bytes.Span, stored[file]));
            return;
        }
        path.ShouldBe(
            bytes.IsEmpty
                ? question.GetProperty("failed_file").GetString()
                : question.GetProperty("damage").GetProperty("file").GetString()
        );
        // The fault is where the decoder alone finds it, which does not judge the events.
        CaptureFormatException alone = Should.Throw<CaptureFormatException>(() =>
        {
            CaptureFileReader reader = new(bytes, CaptureLimits.Default, new ReadState());
            while (reader.ReadStored()) { }
        });
        (error.Error, error.Offset, error.Record, error.DataOffset).ShouldBe(
            (alone.Error, alone.Offset, alone.Record, alone.DataOffset)
        );
    }

    /// <summary>
    /// The file of the event at fault, and its place there. Both follow from the case alone, and not from what the error says:
    /// from the earliest event, it is the one after those that came out, and with any other start, no other event of the case has
    /// its number.
    /// </summary>
    private static (int File, int Place) EventAtFault(
        JsonElement question,
        JsonElement[] stored,
        long number,
        int given
    )
    {
        (long Number, int File, int Place)[] events =
        [
            .. stored.SelectMany(
                (blocks, file) => NumbersOf(blocks).Select((found, place) => (Number: found, File: file, Place: place))
            ),
        ];
        (long Number, int File, int Place) atFault =
            StartOf(question) is Start.Earliest ? events[given] : events.Single(found => found.Number == number);
        atFault.Number.ShouldBe(number);
        return (atFault.File, atFault.Place);
    }

    /// <summary>What any other error of a case says.</summary>
    /// <param name="names">The names of the files, as the test gave them.</param>
    internal static void CheckFailure(FilesFailure error, JsonElement question, string[] names)
    {
        string[] paths = PathsOf(question);
        if (error.Mismatch is Mismatch mismatch)
        {
            mismatch.Expected.ShouldBe(StartOf(question).ShouldBeOfType<Start.Resume>().Event);
            mismatch.Found.ShouldBe(ReferenceOf(question.GetProperty("other_event")));
            return;
        }
        if (error.Why is null)
        {
            error.FileName.ShouldBeNull();
            error
                .UnreadFiles.Select(name => paths[IndexOf(names, name)])
                .ShouldBe(ItemsOf(question.GetProperty("unread")).Select(path => $"{path}"));
            error.UnreadCount.ShouldBe(error.UnreadFiles.Count);
            error.LastSequenceNumber.ShouldBeNull("nothing has come out");
            bool isAsked = question.TryGetProperty("other_number", out JsonElement other);
            bool hasNumber =
                StartOf(question) is Start.AtOffset { Number: not null } or Start.AfterOffset { Number: not null };
            isAsked.ShouldBe(hasNumber, "a case whose start has a number says it");
            // Anything else but a number or null fails here.
            bool isNumber = isAsked && other.ValueKind is not JsonValueKind.Null;
            error.OtherNumber.ShouldBe(isNumber ? other.GetInt64() : null);
            return;
        }
        paths[IndexOf(names, error.FileName)].ShouldBe(question.GetProperty("failed_file").GetString());
        CheckNewStart(error.NewStart, question);
    }

    /// <summary>How many events each block of a file has.</summary>
    private static int[] BlocksOf(JsonElement stored) => [.. ItemsOf(stored).Select(block => block.GetArrayLength())];

    private static IEnumerable<long> NumbersOf(JsonElement stored) =>
        ItemsOf(stored).SelectMany(ItemsOf).Select(found => found.GetProperty("seq").GetInt64());

    /// <summary>The time of each event in the canonical form, or null for one without a time.</summary>
    private static IEnumerable<string?> TimesOf(JsonElement stored) =>
        ItemsOf(stored)
            .SelectMany(ItemsOf)
            .Select(found =>
                ItemsOf(found.GetProperty("system_properties"))
                    .Where(entry => entry[0].ValueEquals("x-opt-enqueued-time"))
                    .Select(entry => DateTimeOffset.FromUnixTimeMilliseconds(entry[1].GetProperty("long").GetInt64()))
                    .Select(CanonicalForm.WrittenTime)
                    .SingleOrDefault()
            );

    private static IEnumerable<JsonElement> ItemsOf(JsonElement list) =>
        Enumerable.Range(0, list.GetArrayLength()).Select(index => list[index]);

    /// <summary>
    /// How the <paramref name="given"/> events behind the <paramref name="skipped"/> ones are divided. A block with none of them
    /// is left out.
    /// </summary>
    private static IEnumerable<int> BatchesOf(IEnumerable<int> blocks, int skipped, int given)
    {
        foreach (int count in blocks)
        {
            int left = Math.Max(count - skipped, 0);
            skipped = Math.Max(skipped - count, 0);
            int some = Math.Min(left, given);
            given -= some;
            if (some > 0)
            {
                yield return some;
            }
        }
    }

    /// <summary>What a read gave.</summary>
    /// <param name="Lines">The stream in the canonical form.</param>
    /// <param name="Numbers">The number of each event.</param>
    /// <param name="Offsets">The offset of each event.</param>
    /// <param name="Batches">How many events came at a time.</param>
    /// <param name="Checkpoints">The checkpoint after each event, as if its batch ended there.</param>
    /// <param name="Error">What ended it, if it is the fault of a file whose bytes are there.</param>
    /// <param name="Failure">Anything else that ended it.</param>
    /// <param name="First">The checkpoint in front of the first event, as the reader tells it at the end.</param>
    internal sealed record Seen(
        List<JsonNode> Lines,
        List<long> Numbers,
        List<string> Offsets,
        List<int> Batches,
        List<Checkpoint> Checkpoints,
        CaptureFormatException? Error,
        FilesFailure? Failure,
        Start? First
    );

    /// <summary>Reads to the end.</summary>
    /// <param name="files">The files of the case.</param>
    /// <param name="start">Where the read starts.</param>
    /// <param name="includeOffset">Whether the lines name the offsets.</param>
    /// <param name="before">Goes in front of the first item. False if the read has ended there.</param>
    internal static Seen ReadAll(
        ListedFile[] files,
        Start start,
        bool includeOffset,
        Func<FilesReader, bool>? before = null
    )
    {
        List<JsonNode> lines = [];
        List<long> numbers = [];
        List<string> offsets = [];
        List<int> batches = [];
        List<Checkpoint> checkpoints = [];
        FilesReader reader = new(files, start, CaptureLimits.Default);
        CaptureFormatException? error = null;
        try
        {
            PartitionItem item = PartitionItem.Failed;
            while (
                before?.Invoke(reader) is not false
                && (item = reader.Read()) is PartitionItem.Events or PartitionItem.Gap
            )
            {
                before = null;
                if (item is PartitionItem.Gap)
                {
                    lines.Add(Written(reader.Gap));
                    continue;
                }
                batches.Add(reader.Events.Count);
                checkpoints.AddRange(
                    Enumerable
                        .Range(1, reader.Events.Count)
                        .Select(end => Checkpoint.After(reader.Events.GetRange(0, end)))
                );
                foreach (EventHubsEvent found in reader.Events)
                {
                    lines.Add(CanonicalForm.Written(found, includeOffset));
                    numbers.Add(found.SequenceNumber);
                    offsets.Add(found.Offset);
                }
            }
            item.ShouldBe(reader.Failure is null ? PartitionItem.End : PartitionItem.Failed);
        }
        catch (CaptureFormatException refusal)
        {
            refusal.LastSequenceNumber.ShouldBe(numbers.Count > 0 ? numbers[^1] : null);
            error = refusal;
        }
        if (reader.Failure is { Why: not null } failure)
        {
            failure.LastSequenceNumber.ShouldBe(numbers.Count > 0 ? numbers[^1] : null);
        }
        reader.Read().ShouldBe(PartitionItem.End, "nothing comes after the end");
        string? ended = error is null ? NameOf(reader.Failure) : CanonicalForm.ErrorName(error.Error);
        lines.Add(CanonicalForm.End(ended));
        return new Seen(lines, numbers, offsets, batches, checkpoints, error, reader.Failure, reader.FirstCheckpoint);
    }

    /// <summary>The name that the specification gives an error.</summary>
    private static string? NameOf(FilesFailure? failure) =>
        failure switch
        {
            null => null,
            { Why: Unavailable.Changed } => "file-changed",
            { Why: Unavailable.Gone } => "file-gone",
            { Why: Unavailable.InArchiveTier } => "file-in-archive-tier",
            { Mismatch: not null } => "position-mismatch",
            _ => "offset-not-found",
        };

    internal static JsonObject Written(Gap gap) =>
        new()
        {
            ["gap"] = new JsonObject
            {
                ["last_known"] = gap.LastKnown is EventPosition known ? Written(known) : null,
                ["next_found"] = gap.NextFound is EventPosition found ? Written(found) : null,
                ["reason"] = gap.Reason switch
                {
                    GapReason.FilesContinuityUnproven => "files-continuity-unproven",
                    GapReason.StartUnavailable => "start-unavailable",
                    GapReason.FileUnreadable => "file-unreadable",
                    GapReason.FilesPositionMissing => "files-position-missing",
                    GapReason.PositionUnproven => "position-unproven",
                    GapReason.PositionMismatch => "position-mismatch",
                    _ => throw new InvalidDataException($"{gap.Reason}"),
                },
                ["requested"] = gap.Requested,
            },
        };

    private static JsonObject Written(EventPosition position) =>
        new() { ["seq"] = position.SequenceNumber, ["enqueued"] = CanonicalForm.WrittenTime(position.EnqueuedTime) };
}
