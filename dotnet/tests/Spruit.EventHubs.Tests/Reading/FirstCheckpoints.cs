using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The checkpoint in front of the first event, as a shared case has it (<c>testdata/partition/README.md</c>, "Checkpoints").
/// </summary>
internal static class FirstCheckpoints
{
    /// <summary>What the case expects once its stream is over. Null if there is none.</summary>
    /// <param name="question">The case.</param>
    /// <param name="startOf">Reads a start. A checkpoint has the same form.</param>
    public static Start? Of(JsonElement question, Func<JsonElement, Start> startOf)
    {
        JsonElement first = question.GetProperty("first_checkpoint");
        if (first.ValueKind is JsonValueKind.Null)
        {
            return null;
        }
        JsonObject asStart = new() { ["start"] = JsonNode.Parse(first.GetRawText()) };
        using JsonDocument document = JsonDocument.Parse(asStart.ToJsonString());
        return Plain(startOf(document.RootElement));
    }

    /// <summary>Whether a later read goes past files that can't be read is the program's choice, and no case names it here.</summary>
    public static Start? Plain(Start? place) =>
        place is Start.Resume resume ? resume with { PastUnreadable = false } : place;

    /// <summary>What the reader tells once its stream is over. At a resume, it is the program's own checkpoint, its choice about files that can't be read included: no case names that.</summary>
    public static void ShouldBe(Start? told, Start start, Start? first)
    {
        if (start is Start.Resume)
        {
            Plain(start).ShouldBe(first);
            told.ShouldBe(start);
            return;
        }
        // No choice of the program's is in a checkpoint that the reader makes.
        told.ShouldBe(first);
    }

    /// <summary>
    /// What the step in front of the first item has to have told. At the newest event, that is the event that was named, and the earliest one if there has never been any: the case's event is still to come then. At
    /// every other start, it is the start.
    /// </summary>
    public static void ShouldBeKnown(Start? told, Start start, Start? atTheEnd) =>
        told.ShouldBe(
            start is not Start.Newest ? start
            : atTheEnd is Start.Resume { IsDue: true } ? new Start.Earliest()
            : atTheEnd
        );
}
