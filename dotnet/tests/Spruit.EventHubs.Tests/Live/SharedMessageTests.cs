using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Events;
using Xunit;
using static Spruit.EventHubs.Tests.Live.LiveMessages;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The messages of the shared live cases (<c>testdata/live</c>), each read by itself. A program made them from a form that people read, and
/// the expected events are written by hand. What the read as a whole gives is for the live reader's own tests.
/// </summary>
public sealed class SharedMessageTests
{
    /// <summary>What makes the message unreadable, for each damage after which the hub's three fields can still be used.</summary>
    private static readonly Dictionary<string, MessageError> s_unreadable = new(StringComparer.Ordinal)
    {
        ["value-past-the-end"] = MessageError.Truncated,
        ["unknown-type"] = MessageError.UnknownType,
        ["second-annotations"] = MessageError.SectionOutOfOrder,
        ["sections-out-of-order"] = MessageError.SectionOutOfOrder,
        ["section-of-the-wrong-type"] = MessageError.WrongType,
        ["key-without-a-value"] = MessageError.InvalidCount,
        ["bytes-left-over"] = MessageError.BytesLeftOver,
        ["fault-in-the-annotations"] = MessageError.Truncated,
        ["count-too-high-in-the-annotations"] = MessageError.Truncated,
        ["count-too-low-in-the-annotations"] = MessageError.BytesLeftOver,
        ["fault-in-the-footer"] = MessageError.Truncated,
    };

    /// <summary>The fault that each other damage gives, and whether the number, the time and the offset can still be used.</summary>
    private static readonly Dictionary<
        string,
        (LiveFault Fault, bool HasNumber, bool HasTime, bool HasOffset)
    > s_faults = new(StringComparer.Ordinal)
    {
        ["fault-before-the-number"] = (LiveFault.SequenceNumberUnusable, false, false, false),
        ["number-twice"] = (LiveFault.SequenceNumberUnusable, false, true, true),
        ["fault-before-the-time"] = (LiveFault.EnqueuedTimeUnusable, true, false, true),
        ["no-time"] = (LiveFault.EnqueuedTimeUnusable, true, false, true),
        ["time-and-offset-twice"] = (LiveFault.EnqueuedTimeUnusable, true, false, false),
        ["offset-twice-before-the-fault"] = (LiveFault.OffsetUnusable, true, true, false),
        ["offset-not-utf8"] = (LiveFault.OffsetUnusable, true, true, false),
    };

    /// <summary>What it gives if a message has one of the hub's own fields again among its other annotations, whatever the value.</summary>
    private static readonly Dictionary<
        string,
        (LiveFault Fault, bool HasNumber, bool HasTime, bool HasOffset)
    > s_again = new(StringComparer.Ordinal)
    {
        ["x-opt-sequence-number"] = (LiveFault.SequenceNumberUnusable, false, true, true),
        ["x-opt-enqueued-time"] = (LiveFault.EnqueuedTimeUnusable, true, false, true),
        ["x-opt-offset"] = (LiveFault.OffsetUnusable, true, true, false),
    };

    [Fact]
    public void Read_EachMessageOfTheSharedCases_GivesWhatTheCaseSays()
    {
        int read = 0;
        foreach (string folder in Directory.GetDirectories(Path.Combine(AppContext.BaseDirectory, "testdata", "live")))
        {
            Dictionary<long, JsonObject> written = WrittenEvents(folder);
            Dictionary<long, JsonObject> expected = ExpectedEvents(folder);
            List<long> numbers = [];
            foreach (string line in File.ReadLines(Path.Combine(folder, "messages.jsonl")))
            {
                JsonObject message = Parse(line);
                long number = (long)message["seq"]!; // Each line has one.
                string name = $"{Path.GetFileName(folder)}, event {number}";

                LiveReading found = Read(Convert.FromHexString((string)message["hex"]!)); // And the digits.

                ShouldBeAsWritten(found, written[number], name);
                if (expected.Remove(number, out JsonObject? form))
                {
                    ShouldHaveTheForm(found.Event.ShouldNotBeNull(name), form, name);
                }
                numbers.Add(number);
                read++;
            }
            numbers.Order().ShouldBe(written.Keys.Order(), $"{folder}: each event has one message");
            expected.Keys.ShouldBeEmpty($"{folder}: each expected event was compared");
        }
        read.ShouldBeGreaterThan(50);
    }

    private static JsonObject Parse(string text) => JsonNode.Parse(text).ShouldNotBeNull().AsObject();

    /// <summary>The events as people wrote them. Where the hub has another event under a number, the message is that one's.</summary>
    private static Dictionary<long, JsonObject> WrittenEvents(string folder)
    {
        JsonObject file = Parse(File.ReadAllText(Path.Combine(folder, "events.json")));
        Dictionary<long, JsonObject> written = [];
        foreach (string list in new[] { "events", "other_events" })
        {
            foreach (JsonNode? one in file[list]?.AsArray() ?? [])
            {
                JsonObject found = one.ShouldNotBeNull().AsObject();
                written[(long)found["seq"]!] = found; // Each event has a number.
            }
        }
        return written;
    }

    /// <summary>The events that the case's stream gives from the hub, in the canonical form.</summary>
    private static Dictionary<long, JsonObject> ExpectedEvents(string folder)
    {
        Dictionary<long, JsonObject> expected = [];
        foreach (string line in File.ReadLines(Path.Combine(folder, "expected.jsonl")))
        {
            if (
                Parse(line)["event"] is JsonObject one
                && string.Equals((string?)one["origin"], "live", StringComparison.Ordinal)
            )
            {
                expected[(long)one["seq"]!] = one; // As above.
            }
        }
        return expected;
    }

    private static void ShouldBeAsWritten(LiveReading found, JsonObject written, string name)
    {
        // These three are in each event. A message can have another number than its event, to show what the reader does then.
        long number = (long?)written["message"]?["number"] ?? (long)written["seq"]!;
        string offset = (string)written["offset"]!;
        DateTimeOffset time = (DateTimeOffset)written["enqueued"]!;
        string? damage = (string?)written["message"]?["damage"];
        if (FaultOf(written, damage) is { } left)
        {
            LiveError error = new(left.Fault, left.HasNumber ? number : null, left.HasTime ? time : null);
            found.ShouldBe(new LiveReading(error, left.HasOffset ? offset : null), name);
        }
        else if (damage is null)
        {
            ShouldBeSound(found.Event.ShouldNotBeNull(name), written, name);
            (found.Event.SequenceNumber, found.Event.Offset, found.Event.EnqueuedTime).ShouldBe(
                (number, offset, time),
                name
            );
        }
        else
        {
            // A damage that is in neither list fails here.
            UnreadableEvent unreadable = new(new EventPosition(number, time), offset, s_unreadable[damage]);
            found.ShouldBe(new LiveReading(unreadable), name);
        }
    }

    /// <summary>The fault that ends the read at this event, or null if none does.</summary>
    private static (LiveFault Fault, bool HasNumber, bool HasTime, bool HasOffset)? FaultOf(
        JsonObject written,
        string? damage
    )
    {
        if (damage is not null)
        {
            return s_faults.TryGetValue(damage, out (LiveFault, bool, bool, bool) known) ? known : null;
        }
        foreach (JsonNode? pair in written["message"]?["annotations"]?.AsArray() ?? [])
        {
            if (
                (string?)pair?[0]?["symbol"] is string key
                && s_again.TryGetValue(key, out (LiveFault, bool, bool, bool) again)
            )
            {
                return again;
            }
        }
        return null;
    }

    /// <summary>
    /// The body, and if the message is an ordinary one, also that it has the properties as written and nothing else. What a special one gives
    /// is only in the expected stream.
    /// </summary>
    private static void ShouldBeSound(EventHubsEvent found, JsonObject written, string name)
    {
        found.HasBody.ShouldBeTrue(name);
        Convert.ToHexStringLower(found.Body.Span).ShouldBe((string?)written["body"], name);
        if (written.ContainsKey("message"))
        {
            return;
        }
        IEnumerable<string> properties = written["properties"]!
            .AsObject() // Each event has them, if only empty.
            .Select(one => $"{one.Key}: string {(string?)one.Value}")
            .Order(StringComparer.Ordinal);
        Show(found.Properties).SequenceEqual(properties, StringComparer.Ordinal).ShouldBeTrue(name);
        Show(found.Annotations).ShouldBeEmpty(name);
        found.Fields.ShouldBeSameAs(MessageFields.None, name);
        found.PartitionKey.ShouldBeNull(name);
        found.Dropped.ShouldBeEmpty(name);
    }

    /// <summary>All of the event's values. The merge time is left out, since it comes from the read as a whole.</summary>
    private static void ShouldHaveTheForm(EventHubsEvent found, JsonObject expected, string name)
    {
        JsonObject form = CanonicalForm.Written(found, includeOffset: expected["offset"] is not null)[
            "event"
        ]!.AsObject(); // It makes one.
        form["origin"] = "live";
        form["merge_time"] = expected["merge_time"]?.DeepClone();
        JsonNode
            .DeepEquals(form, expected)
            .ShouldBeTrue($"{name}: {form.ToJsonString()} and not {expected.ToJsonString()}");
    }
}
