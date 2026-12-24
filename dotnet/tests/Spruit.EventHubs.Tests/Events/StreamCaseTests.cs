using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// The stream cases in <c>testdata/stream/</c>, which the Rust implementation reads too. So far each reads one
/// file, which can be damaged. The events are written in the canonical form of the specification and compared as JSON.
/// </summary>
public sealed class StreamCaseTests
{
    /// <summary>So that a case cannot get lost: a change in the number of cases has to be made here too.</summary>
    private const int CaseCount = 59;

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "stream");

    public static TheoryData<string> Cases() =>
        [
            .. Directory
                .EnumerateDirectories(s_root)
                .Select(folder => Path.GetFileName(folder))
                .Order(StringComparer.Ordinal),
        ];

    [Fact]
    public void Cases_InTheTestFolder_AreAsManyAsExpected()
    {
        Cases().Count.ShouldBe(CaseCount);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Read_StreamCase_GivesItsExpectedStream(string name)
    {
        string folder = Path.Combine(s_root, name);
        using JsonDocument asked = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "case.json")));
        JsonElement question = asked.RootElement;
        question.GetProperty("read").GetString().ShouldBe("file");
        question.GetProperty("asks_hub").GetBoolean().ShouldBeFalse();
        JsonElement files = question.GetProperty("files");
        files.GetArrayLength().ShouldBe(1);
        string file = files[0].GetString().ShouldNotBeNull();
        long? expectedStop = question.TryGetProperty("stopped_at", out JsonElement at) ? at.GetInt64() : null;

        (List<JsonNode> given, long? stoppedAt) = Read(
            File.ReadAllBytes(Path.Combine(folder, file)),
            question.GetProperty("include_offset").GetBoolean()
        );

        stoppedAt.ShouldBe(expectedStop);
        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        given.Count.ShouldBe(expected.Length);
        foreach ((JsonNode line, string wanted) in given.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line}\n{wanted}");
        }
    }

    /// <summary>The stream of one file, and the event at which it stopped.</summary>
    private static (List<JsonNode> Lines, long? StoppedAt) Read(byte[] file, bool includeOffset)
    {
        List<JsonNode> lines = [];
        try
        {
            return (lines, ReadInto(lines, file, includeOffset));
        }
        catch (CaptureFormatException refusal)
        {
            // BadMagic is bad-magic.
            string name = string.Concat(
                refusal
                    .Error.ToString()
                    .Select(c => char.IsAsciiLetterUpper(c) ? $"-{char.ToLowerInvariant(c)}" : $"{c}")
            )[1..];
            lines.Add(End(name));
            return (lines, null);
        }
    }

    private static long? ReadInto(List<JsonNode> lines, byte[] file, bool includeOffset)
    {
        CaptureLimits limits = CaptureLimits.Default;
        CaptureHeader header = CaptureHeader.Read(file, limits);
        CaptureBlockReader reader = new(file, header, CaptureSchemaText.Identify(header), limits);
        CaptureBatch batch = new();
        EventResolver resolver = new();
        List<EventHubsEvent> events = [];
        while (reader.ReadBlock(batch))
        {
            EventError? stop = resolver.ResolveBlock(batch.Events, events);
            lines.AddRange(events.Select(found => Written(found, includeOffset)));
            if (stop is EventError error)
            {
                error.Place.ShouldBe(events.Count, "the good events are those before it");
                batch.Events[error.Place].SequenceNumber.ShouldBe(error.SequenceNumber);
                lines.Add(End(FaultName(error.Fault)));
                return error.SequenceNumber;
            }
        }
        lines.Add(End(null));
        return null;
    }

    /// <summary>The names of the errors in ITEM-22.</summary>
    private static string FaultName(EventFault fault) =>
        fault switch
        {
            EventFault.SequenceNumberNotRising => "sequence-number-not-rising",
            EventFault.EnqueuedTimeUnusable => "enqueued-time-unusable",
            EventFault.OffsetUnusable => "offset-unusable",
            _ => throw new InvalidOperationException($"No name for {fault}."),
        };

    private static JsonObject End(string? error) => new() { ["end"] = new JsonObject { ["error"] = error } };

    private static JsonObject Written(EventHubsEvent found, bool includeOffset) =>
        new()
        {
            ["event"] = new JsonObject
            {
                ["seq"] = found.SequenceNumber,
                ["enqueued"] = WrittenTime(found.EnqueuedTime),
                ["merge_time"] = WrittenTime(found.MergeTime),
                ["origin"] = "archive",
                ["partition_key"] = found.PartitionKey,
                ["offset"] = includeOffset ? found.Offset : null,
                ["body"] = found.Body is ReadOnlyMemory<byte> body ? Convert.ToBase64String(body.Span) : null,
                ["properties"] = WrittenMap(found.Properties),
                ["annotations"] = WrittenMap(found.Annotations),
                ["fields"] = WrittenFields(found.Fields),
                ["dropped"] = WrittenDropped(found.Dropped),
            },
        };

    private static string WrittenTime(DateTimeOffset time)
    {
        // The canonical form would hide both.
        time.Offset.ShouldBe(TimeSpan.Zero);
        (time.Ticks % TimeSpan.TicksPerMillisecond).ShouldBe(0, "a time has whole milliseconds");
        return time.UtcDateTime.ToString(
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    /// <summary>A map in the canonical form. <c>Add</c> fails for a key that comes twice.</summary>
    private static JsonObject WrittenMap(StoredProperty[] entries)
    {
        JsonObject map = [];
        foreach (StoredProperty entry in entries)
        {
            map.Add(
                entry.Key,
                entry.Kind switch
                {
                    PropertyKind.Long => new JsonObject { ["long"] = entry.Long },
                    PropertyKind.Double => new JsonObject
                    {
                        ["double"] = $"{BitConverter.DoubleToInt64Bits(entry.Double):x16}",
                    },
                    PropertyKind.String => Text(entry.Text),
                    PropertyKind.Bytes => new JsonObject { ["bytes"] = Convert.ToBase64String(entry.Bytes.Span) },
                    _ => new JsonObject { ["null"] = null },
                }
            );
        }
        return map;
    }

    private static JsonObject Text(string text) => new() { ["string"] = text };

    private static JsonObject WrittenFields(MessageFields? fields)
    {
        JsonObject map = [];
        if (fields is null)
        {
            return map;
        }
        AddText("message-id", fields.MessageId);
        AddText("to", fields.To);
        AddText("subject", fields.Subject);
        AddText("reply-to", fields.ReplyTo);
        AddText("correlation-id", fields.CorrelationId);
        AddText("content-type", fields.ContentType);
        AddText("content-encoding", fields.ContentEncoding);
        AddText("group-id", fields.GroupId);
        AddText("reply-to-group-id", fields.ReplyToGroupId);
        AddTime("absolute-expiry-time", fields.AbsoluteExpiryTime);
        AddTime("creation-time", fields.CreationTime);
        if (fields.UserId is ReadOnlyMemory<byte> userId)
        {
            map["user-id"] = new JsonObject { ["bytes"] = Convert.ToBase64String(userId.Span) };
        }
        if (fields.GroupSequence is uint groupSequence)
        {
            map["group-sequence"] = new JsonObject { ["long"] = (long)groupSequence };
        }
        return map;

        void AddText(string name, string? value)
        {
            if (value is not null)
            {
                map[name] = Text(value);
            }
        }

        void AddTime(string name, DateTimeOffset? value)
        {
            if (value is DateTimeOffset time)
            {
                map[name] = new JsonObject { ["time"] = WrittenTime(time) };
            }
        }
    }

    /// <summary>The dropped keys, sorted by the UTF-8 bytes of the place and then of the key, as the canonical form has them.</summary>
    private static JsonArray WrittenDropped(DroppedKey[] dropped)
    {
        IEnumerable<JsonNode> written = dropped
            .Select(key => (Place: key.Place.ToString().ToLowerInvariant(), key.Key))
            .OrderBy(key => key.Place, StringComparer.Ordinal)
            .ThenBy(key => Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key.Key)), StringComparer.Ordinal)
            .Select(key => new JsonObject { ["place"] = key.Place, ["key"] = key.Key });
        return [.. written];
    }
}
