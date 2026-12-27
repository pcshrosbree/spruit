using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Tests.Capture;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// What the runners of the shared cases have in common: the canonical form of an item stream
/// (<c>spec/stream-items.md</c>), and where an event is stored.
/// </summary>
internal static class CanonicalForm
{
    public static IEnumerable<string?> OffsetsOf(JsonElement blocks)
    {
        for (int block = 0; block < blocks.GetArrayLength(); block++)
        {
            for (int place = 0; place < blocks[block].GetArrayLength(); place++)
            {
                yield return blocks[block][place].GetProperty("offset").GetString();
            }
        }
    }

    /// <summary>The name that the specification gives an error: <c>BadMagic</c> is <c>bad-magic</c>.</summary>
    public static string ErrorName(CaptureError error) =>
        string.Concat(
            error.ToString().Select(c => char.IsAsciiLetterUpper(c) ? $"-{char.ToLowerInvariant(c)}" : $"{c}")
        )[1..];

    /// <summary>
    /// Where the event is that is stored right after the first <paramref name="given"/> ones: the start of its block in the
    /// file, and its place in the block.
    /// </summary>
    public static (long? Block, long? Place) PlaceAfter(int given, ReadOnlySpan<byte> file, JsonElement blocks)
    {
        // The marker of the files, which ends the header and each block.
        ReadOnlySpan<byte> marker = "spruit-test-sync"u8;
        if (file.IndexOf(marker) < 0)
        {
            // A file with a header of its own has another marker, which also ends the file.
            marker = file[^marker.Length..];
        }
        int at = file.IndexOf(marker) + marker.Length;
        int before = 0;
        for (int index = 0; index < blocks.GetArrayLength(); index++)
        {
            int start = at;
            int count = blocks[index].GetArrayLength();
            ReadLong(file, ref at).ShouldBe(count);
            int size = (int)ReadLong(file, ref at);
            at += size + marker.Length;
            if (given < before + count)
            {
                return (start, given - before);
            }
            before += count;
        }
        throw new InvalidOperationException($"No event is stored after the first {given}.");
    }

    /// <summary>Reads a <c>long</c> as Avro writes it, and goes past it.</summary>
    private static long ReadLong(ReadOnlySpan<byte> file, ref int at)
    {
        ulong bits = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte next = file[at++];
            bits |= (ulong)(next & 0x7F) << shift;
            if (next < AvroBytes.More)
            {
                return (long)(bits >> 1) ^ -(long)(bits & 1);
            }
        }
    }

    public static JsonObject End(string? error) => new() { ["end"] = new JsonObject { ["error"] = error } };

    public static JsonObject Written(EventHubsEvent found, bool includeOffset) =>
        new()
        {
            ["event"] = new JsonObject
            {
                ["seq"] = found.SequenceNumber,
                ["enqueued"] = WrittenTime(found.EnqueuedTime),
                ["merge_time"] = WrittenTime(found.MergeTime),
                ["origin"] = "files",
                ["partition_key"] = found.PartitionKey,
                ["offset"] = includeOffset ? found.Offset : null,
                ["body"] = WrittenBody(found),
                ["properties"] = WrittenMap(found.Properties),
                ["annotations"] = WrittenMap(found.Annotations),
                ["fields"] = WrittenFields(found.Fields),
                ["dropped"] = WrittenDropped(found.Dropped),
            },
        };

    private static string? WrittenBody(EventHubsEvent found)
    {
        if (found.HasBody)
        {
            return Convert.ToBase64String(found.Body.Span);
        }
        found.Body.IsEmpty.ShouldBeTrue("an event without a body gives no bytes");
        return null;
    }

    public static string WrittenTime(DateTimeOffset time)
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
    private static JsonObject WrittenMap(EventProperties entries)
    {
        JsonObject map = [];
        foreach ((string key, PropertyValue value) in entries)
        {
            map.Add(key, WrittenValue(value));
        }
        map.Count.ShouldBe(entries.Count);
        return map;
    }

    private static JsonObject WrittenValue(PropertyValue value)
    {
        if (value.TryGetLong(out long number))
        {
            return new JsonObject { ["long"] = number };
        }
        if (value.TryGetDouble(out double real))
        {
            return new JsonObject { ["double"] = $"{BitConverter.DoubleToInt64Bits(real):x16}" };
        }
        if (value.TryGetString(out string? text))
        {
            return Text(text);
        }
        if (value.TryGetBytes(out ReadOnlyMemory<byte> bytes))
        {
            return new JsonObject { ["bytes"] = Convert.ToBase64String(bytes.Span) };
        }
        value.Kind.ShouldBe(PropertyKind.Null);
        return new JsonObject { ["null"] = null };
    }

    private static JsonObject Text(string text) => new() { ["string"] = text };

    private static JsonObject WrittenFields(MessageFields fields)
    {
        JsonObject map = [];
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
    private static JsonArray WrittenDropped(IReadOnlyList<DroppedKey> dropped)
    {
        IEnumerable<JsonNode> written = dropped
            .Select(key => (Place: key.Place.ToString().ToLowerInvariant(), key.Key))
            .OrderBy(key => key.Place, StringComparer.Ordinal)
            .ThenBy(key => key.Key is not null)
            .ThenBy(
                key => Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key.Key ?? "")),
                StringComparer.Ordinal
            )
            .Select(key => new JsonObject { ["place"] = key.Place, ["key"] = key.Key });
        return [.. written];
    }
}
