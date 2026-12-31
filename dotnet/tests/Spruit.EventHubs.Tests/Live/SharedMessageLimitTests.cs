using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The shared messages with very many entries (<c>testdata/message-limits</c>, EVENT-22). A case has the shape of its message, and this
/// builds it. The hash in the case shows that it is the one that was meant.
/// </summary>
public sealed class SharedMessageLimitTests
{
    /// <summary>The hub's three in each case where they can be used, by the README there.</summary>
    private static readonly EventPosition s_position = new(
        7,
        new DateTimeOffset(2026, 12, 27, 21, 56, 40, 292, TimeSpan.Zero)
    );

    private const string Offset = "100";

    private static readonly Dictionary<string, byte> s_codes = new(StringComparer.Ordinal)
    {
        ["annotations"] = 0x72,
        ["application-properties"] = 0x74,
        ["data"] = 0x75,
        ["footer"] = 0x78,
    };

    [Fact]
    public void Read_EachMessageOfTheSharedCases_GivesWhatTheCaseSays()
    {
        JsonObject file = JsonNode
            .Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "message-limits", "cases.json")))
            .ShouldNotBeNull()
            .AsObject();
        int limit = (int)file["limit"]!; // The README names these, and those of each case.
        JsonArray cases = file["cases"]!.AsArray();
        foreach (JsonNode? one in cases)
        {
            JsonObject written = one.ShouldNotBeNull().AsObject();
            string name = (string)written["name"]!;
            byte[] message = [.. written["sections"]!.AsArray().SelectMany(section => SectionOf(section!.AsObject()))];
            message.Length.ShouldBe((int)written["length"]!, name);
            Convert.ToHexStringLower(SHA256.HashData(message)).ShouldBe((string?)written["sha256"], name);

            LiveReading found = new LiveEventReader(new EventResolver(), limit).Read(message);

            if (written["result"] is JsonObject error)
            {
                ((string?)error["error"]).ShouldBe("sequence-number-unusable", name);
                found.ShouldBe(
                    new LiveReading(
                        new LiveError(LiveFault.SequenceNumberUnusable, null, s_position.EnqueuedTime),
                        Offset
                    ),
                    name
                );
            }
            else if (string.Equals((string?)written["result"], "unreadable", StringComparison.Ordinal))
            {
                UnreadableEvent unreadable = found.Unreadable.ShouldNotBeNull(name);
                (unreadable.Position, unreadable.Offset).ShouldBe((s_position, Offset), name);
            }
            else
            {
                ((string?)written["result"]).ShouldBe("event", name);
                EventHubsEvent sound = found.Event.ShouldNotBeNull(name);
                (sound.SequenceNumber, sound.EnqueuedTime, sound.Offset).ShouldBe(
                    (s_position.SequenceNumber, s_position.EnqueuedTime, Offset),
                    name
                );
            }
        }
        cases.Count.ShouldBeGreaterThan(10);
    }

    private static byte[] SectionOf(JsonObject section)
    {
        (string name, JsonNode? content) = section.Single();
        return Section(
            s_codes[name],
            name switch
            {
                "data" => Binary(Convert.FromHexString((string)content!)), // Each section has contents.
                "footer" => ValueOf(content!.AsObject()),
                _ => LongMap([.. content!.AsArray().SelectMany(entry => EntriesOf(entry!.AsObject()))]),
            }
        );
    }

    /// <summary>The keys and values that an entry of the case stands for, in turn.</summary>
    private static IEnumerable<byte[]> EntriesOf(JsonObject entry)
    {
        JsonObject key = entry["key"]!.AsObject(); // An entry has both.
        byte[] value = ValueOf(entry["value"]!.AsObject());
        if (entry["repeat"] is not JsonNode times)
        {
            return [ValueOf(key), value];
        }
        (string type, JsonNode? text) = key.Single();
        return Enumerable
            .Range(0, (int)times)
            .SelectMany(place =>
            {
                string name = string.Create(CultureInfo.InvariantCulture, $"{(string?)text}{place:D5}");
                return (byte[][])
                    [string.Equals(type, "symbol", StringComparison.Ordinal) ? Symbol(name) : Text(name), value];
            });
    }

    private static byte[] ValueOf(JsonObject typed)
    {
        (string type, JsonNode? value) = typed.Single();
        return type switch
        {
            "string" => Text((string)value!), // All but a null have one.
            "symbol" => Symbol((string)value!),
            "long" => [0x55, checked((byte)(int)value!)],
            "null" => Null,
            "raw" => Convert.FromHexString((string)value!),
            "list-of-nulls" => LongList([.. Enumerable.Repeat(Null, (int)value!)]),
            _ => throw new JsonException($"No case has the type {type}."),
        };
    }
}
