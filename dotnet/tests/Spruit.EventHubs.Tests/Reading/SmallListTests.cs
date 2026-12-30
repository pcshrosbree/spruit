using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The lists in <c>testdata/partition-lists/</c>: a few small files, a start, and all that a read of them has to give. The answers come from a function that was
/// written from the specification alone. The Rust implementation reads the same lists.
/// </summary>
public sealed class SmallListTests
{
    /// <summary>All that there are, so that none can get lost. Whoever adds some raises it.</summary>
    private const int AtLeast = 6_865;

    /// <summary>So many lists that differ are shown. A fault in a rule can be in hundreds of them.</summary>
    private const int Shown = 5;

    private static readonly string s_lists = Path.Combine(
        AppContext.BaseDirectory,
        "testdata",
        "partition-lists",
        "lists.jsonl"
    );

    [Fact]
    public void Read_EachSmallList_GivesItsWholeStream() =>
        ReadAll(_ => true, ReadFiles).ShouldBeGreaterThanOrEqualTo(AtLeast);

    /// <summary>The same by the reader that goes by <see cref="FilesSteps{TError}"/>, for each kind of start by itself.</summary>
    [Theory]
    [InlineData("earliest", 283)]
    [InlineData("newest", 141)]
    [InlineData("at_number", 587)]
    [InlineData("at_time", 459)]
    [InlineData("at_offset", 389)]
    [InlineData("after_offset", 520)]
    [InlineData("at_event", 1705)]
    [InlineData("after_event", 2781)]
    public void Read_EachSmallListFromSuchAStart_GivesTheSameByTheSteps(string kind, int atLeast) =>
        ReadAll(start => start.ContainsKey(kind), ReadBySteps).ShouldBeGreaterThanOrEqualTo(atLeast);

    /// <summary>Reads the lists with such a start, and compares all that comes out.</summary>
    /// <returns>How many they were.</returns>
    private static int ReadAll(Predicate<JsonObject> isWanted, Func<ListedFile[], JsonObject, JsonObject> reader)
    {
        int read = 0;
        List<string> differ = [];
        foreach (string line in File.ReadLines(s_lists))
        {
            JsonObject list = JsonNode.Parse(line).ShouldNotBeNull().AsObject();
            JsonObject start = Of(list, "start").AsObject();
            if (!isWanted(start))
            {
                continue;
            }
            read++;
            ListedFile[] files =
            [
                .. Of(list, "files").AsArray().Select((file, index) => FileOf(file.ShouldNotBeNull()).At(index)),
            ];
            JsonObject given = reader(files, start);
            if (
                !JsonNode.DeepEquals(given["items"], Of(list, "items"))
                || !JsonNode.DeepEquals(given["end"], Of(list, "end"))
            )
            {
                differ.Add($"{line}\n  gives {given.ToJsonString()}");
            }
        }
        differ.Count.ShouldBe(0, string.Join('\n', differ.Take(Shown)));
        return read;
    }

    private static JsonObject ReadFiles(ListedFile[] files, JsonObject start)
    {
        Start from = StartOf(start);
        FilesReader reader = new(files, from, SmallFile.Limits);
        JsonObject stream = Play(files, reader.Read, () => reader.Gap, () => reader.Failure, reader.Events);
        ShouldExpect(from, reader.Failure);
        return stream;
    }

    /// <summary>The lists have only the other event of a mismatch, since this one is that of the start.</summary>
    private static void ShouldExpect(Start from, FilesFailure? failure)
    {
        if (failure?.Mismatch is Mismatch mismatch)
        {
            mismatch.Expected.ShouldBe(from.ShouldBeOfType<Start.Resume>().Event);
        }
    }

    private static JsonObject ReadBySteps(ListedFile[] files, JsonObject start)
    {
        Start from = StartOf(start);
        MemoryFilesReader reader = new(files, from, SmallFile.Limits);
        JsonObject stream = Play(files, reader.Read, () => reader.Gap, () => reader.Failure, reader.Events);
        ShouldExpect(from, reader.Failure);
        return stream;
    }

    /// <summary>What stands under a key. It can be null, but the key has to be there, or a list would mean something else without a word.</summary>
    internal static JsonNode? At(JsonNode one, string key) =>
        one.AsObject().TryGetPropertyValue(key, out JsonNode? value) ? value : throw new InvalidDataException(key);

    internal static JsonNode Of(JsonNode one, string key) => At(one, key) ?? throw new InvalidDataException(key);

    /// <summary>A file of a list.</summary>
    internal static SmallFile FileOf(JsonNode file)
    {
        SmallEvent[][] blocks =
        [
            .. Of(file, "blocks")
                .AsArray()
                .Select(block =>
                    (SmallEvent[])
                        [
                            .. block
                                .ShouldNotBeNull()
                                .AsArray()
                                .Select(one => one.ShouldNotBeNull())
                                .Select(one => new SmallEvent(Of(one, 0), (long?)one[1], (string?)one[2])),
                        ]
                ),
        ];
        SmallFault? fault = At(file, "fault") is JsonNode name
            ? Enum.GetValues<SmallFault>()
                .Single(one => string.Equals(NameOf(one), (string?)name, StringComparison.Ordinal))
            : null;
        return new SmallFile(blocks, fault);
    }

    private static long Of(JsonNode one, int place) => one[place].ShouldNotBeNull().GetValue<long>();

    private static DateTimeOffset TimeOf(JsonNode milliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.GetValue<long>());

    /// <summary>The kinds of start. One of them is a key of each start, and what goes with it stands beside it.</summary>
    private static readonly string[] s_kinds =
    [
        "earliest",
        "newest",
        "at_number",
        "at_time",
        "at_offset",
        "after_offset",
        "at_event",
        "after_event",
    ];

    internal static Start StartOf(JsonObject start)
    {
        string kind = s_kinds.Single(start.ContainsKey);
        return kind switch
        {
            "earliest" => new Start.Earliest(),
            "newest" => new Start.Newest(),
            "at_number" => new Start.AtNumber(Of(start, kind).GetValue<long>()),
            "at_time" => new Start.AtTime(TimeOf(Of(start, kind))),
            "at_offset" => new Start.AtOffset(Of(start, kind).GetValue<string>(), (long?)At(start, "number")),
            "after_offset" => new Start.AfterOffset(Of(start, kind).GetValue<string>(), (long?)At(start, "number")),
            "at_event" => ResumeAt(start, kind) with { IsDue = true },
            // There is no merge time if the program has not had the event.
            "after_event" => ResumeAt(start, kind) with
            {
                MergeTime = At(start, "merge_time") is JsonNode merged ? TimeOf(merged) : null,
            },
            _ => throw new InvalidDataException(kind),
        };
    }

    private static Start.Resume ResumeAt(JsonObject start, string kind)
    {
        JsonNode one = Of(start, kind);
        EventPosition position = new(Of(one, 0), TimeOf(one[1].ShouldNotBeNull()));
        bool pastUnreadable = Of(start, "past_unreadable").GetValue<bool>();
        string offset = one[2].ShouldNotBeNull().GetValue<string>();
        return new Start.Resume(new Reference(position, offset), IsDue: false, MergeTime: null, pastUnreadable);
    }

    /// <summary>The whole stream, in the form of the lists.</summary>
    private static JsonObject Play(
        ListedFile[] files,
        Func<PartitionItem> read,
        Func<Gap> gap,
        Func<FilesFailure?> failure,
        List<EventHubsEvent> events
    )
    {
        JsonArray items = [];
        JsonObject end;
        try
        {
            PartitionItem item;
            while ((item = read()) is PartitionItem.Events or PartitionItem.Gap)
            {
                if (item is PartitionItem.Gap)
                {
                    items.Add(Written(gap()));
                    continue;
                }
                events.ShouldNotBeEmpty();
                foreach (EventHubsEvent one in events)
                {
                    items.Add(Written(one));
                }
            }
            end = item switch
            {
                PartitionItem.Failed => Written(failure().ShouldNotBeNull(), files),
                PartitionItem.End => new JsonObject { ["error"] = null },
                _ => throw new InvalidDataException($"{item}"),
            };
        }
        catch (CaptureFormatException error)
        {
            end = Written(error, PlaceOf(error.FileName, files));
        }
        read().ShouldBe(PartitionItem.End, "nothing comes after the end");
        return new JsonObject { ["items"] = items, ["end"] = end };
    }

    /// <summary>The name that the specification gives it, which is the name in the code in small letters, with hyphens.</summary>
    internal static string NameOf<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.KebabCaseLower.ConvertName($"{value}");

    private static JsonValue Written(DateTimeOffset time)
    {
        long milliseconds = time.ToUnixTimeMilliseconds();
        DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).ShouldBe(time, "a list has whole milliseconds");
        return JsonValue.Create(milliseconds);
    }

    private static JsonArray? Written(EventPosition? position) =>
        position is EventPosition known ? [known.SequenceNumber, Written(known.EnqueuedTime)] : null;

    internal static JsonObject Written(EventHubsEvent one) =>
        new() { ["event"] = new JsonArray(one.SequenceNumber, Written(one.EnqueuedTime), Written(one.MergeTime)) };

    /// <summary>The end of a read, for a fault in a file.</summary>
    /// <param name="error">What was thrown.</param>
    /// <param name="file">The place of the file in the list.</param>
    internal static JsonObject Written(CaptureFormatException error, int file) =>
        new()
        {
            ["error"] = NameOf(error.Error),
            ["file"] = file,
            ["event"] = error.SequenceNumber,
            ["new_start"] = error.NewStart,
            ["last_given"] = error.LastSequenceNumber,
        };

    internal static JsonObject Written(Gap gap) =>
        new()
        {
            ["gap"] = NameOf(gap.Reason),
            ["last_known"] = Written(gap.LastKnown),
            ["next_found"] = Written(gap.NextFound),
            ["requested"] = gap.Requested,
        };

    /// <summary>The place in the list of the file with this name. There has to be one.</summary>
    private static int PlaceOf(string? name, ListedFile[] files) =>
        files.Index().Single(file => string.Equals(file.Item.Name, name, StringComparison.Ordinal)).Index;

    private static JsonObject Written(FilesFailure failure, ListedFile[] files)
    {
        JsonObject written = new() { ["last_given"] = failure.LastSequenceNumber };
        if (failure.Why is null)
        {
            // No file is at fault. So the error names none, and no number to start again behind one. The form of the lists has no place for either.
            (failure.FileName, failure.NewStart).ShouldBe((null, null));
        }
        if (failure.Mismatch is Mismatch mismatch)
        {
            written["error"] = "position-mismatch";
            (EventPosition position, string offset) = (mismatch.Found.Position, mismatch.Found.Offset);
            written["other_event"] = new JsonArray(position.SequenceNumber, Written(position.EnqueuedTime), offset);
        }
        else if (failure.Why is Unavailable why)
        {
            written["error"] = $"file-{NameOf(why)}";
            written["file"] = PlaceOf(failure.FileName, files);
            written["event"] = null;
            written["new_start"] = failure.NewStart;
        }
        else
        {
            written["error"] = "offset-not-found";
            JsonArray unread = [];
            foreach (string? name in failure.UnreadFiles)
            {
                unread.Add(PlaceOf(name, files));
            }
            written["unread"] = unread;
            written["other_number"] = failure.OtherNumber;
            // Here, no list has more of them than the error names.
            failure.UnreadCount.ShouldBe(unread.Count);
        }
        return written;
    }
}
