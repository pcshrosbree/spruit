using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Events;
using Spruit.EventHubs.Tests.Live;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The checkpoint after each event of a live case. It travels with the event's line until the stream is compared, in the form of an <c>after_event</c> (<c>testdata/partition/README.md</c>).
/// </summary>
internal static class CheckpointLines
{
    private const string Key = "checkpoint";

    /// <summary>The lines of a batch. Each has the checkpoint that a batch ending there would have.</summary>
    public static IEnumerable<JsonNode> Of(List<EventHubsEvent> batch, Func<EventHubsEvent, JsonObject> written) =>
        batch.Select(
            (one, index) =>
            {
                JsonObject line = written(one);
                line[Key] = Written(Checkpoint.After(batch.GetRange(0, index + 1)));
                return line;
            }
        );

    /// <summary>A checkpoint as a case writes it.</summary>
    public static JsonObject Written(Checkpoint place) =>
        new()
        {
            ["seq"] = place.Event.Position.SequenceNumber,
            ["offset"] = place.Event.Offset,
            ["enqueued"] = CanonicalForm.WrittenTime(place.Event.Position.EnqueuedTime),
            ["merge_time"] = CanonicalForm.WrittenTime(place.MergeTime),
        };

    /// <summary>
    /// Takes the checkpoints off the lines, and compares each with what the case says of its event: number and times in the expected line, the offset in <c>events.json</c>.
    /// </summary>
    public static void TakeOff(List<JsonNode> lines, string[] expected, string folder)
    {
        JsonElement known = LiveCaseTests.JsonOf(folder, "events.json");
        ILookup<long, Reference> events = EventsIn(known, "events");
        // The hub has this one in place of the other one under the number.
        ILookup<long, Reference> others = EventsIn(known, "other_events");
        foreach ((JsonNode line, string wanted) in lines.Zip(expected))
        {
            JsonNode? found = line[Key];
            _ = line.AsObject().Remove(Key);
            JsonNode? given = JsonNode.Parse(wanted)?["event"];
            (found is null).ShouldBe(given is null, "each event has a checkpoint after it, and nothing else has one");
            if (given is null)
            {
                continue;
            }
            // Each event of a case has both.
            long number = given["seq"]!.GetValue<long>();
            bool isLive = string.Equals(given["origin"]!.GetValue<string>(), "live", StringComparison.Ordinal);
            Reference its = (isLive ? others[number].SingleOrDefault() : null) ?? events[number].Single();
            JsonObject after = new()
            {
                ["seq"] = given["seq"]?.DeepClone(),
                ["offset"] = its.Offset,
                ["enqueued"] = given["enqueued"]?.DeepClone(),
                ["merge_time"] = given["merge_time"]?.DeepClone(),
            };
            JsonNode.DeepEquals(found, after).ShouldBeTrue($"{found}\n{after}");
        }
    }

    private static ILookup<long, Reference> EventsIn(JsonElement known, string list) =>
        (known.TryGetProperty(list, out JsonElement events) ? LiveCaseTests.ItemsOf(events) : [])
            .Select(LiveCaseTests.ReferenceOf)
            .ToLookup(static one => one.Position.SequenceNumber);
}
