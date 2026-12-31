using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// The stream cases in <c>testdata/stream/</c>, which the Rust implementation reads too. So far each reads one
/// file, which can be damaged. The events are written in the canonical form of the specification and compared as JSON.
/// </summary>
public sealed class StreamCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each folder there is read.</summary>
    private const int AtLeast = 59;

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "stream");

    public static TheoryData<string> Cases() =>
        [
            .. Directory
                .EnumerateDirectories(s_root)
                .Select(folder => Path.GetFileName(folder))
                .Order(StringComparer.Ordinal),
        ];

    [Fact]
    public void Cases_InTheTestFolder_AreNotFewerThanExpected()
    {
        Cases().Count.ShouldBeGreaterThanOrEqualTo(AtLeast);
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
        byte[] bytes = File.ReadAllBytes(Path.Combine(folder, file));

        (List<JsonNode> given, List<string> offsets, CaptureFormatException? error) = Read(
            bytes,
            question.GetProperty("include_offset").GetBoolean()
        );

        using JsonDocument stored = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "events.json")));
        JsonElement blocks = stored.RootElement.GetProperty(file);
        // The reader has every event's offset, also if the case does not ask for it.
        offsets.ShouldBe(CanonicalForm.OffsetsOf(blocks).Take(offsets.Count));
        if (question.TryGetProperty("stopped_at", out JsonElement at))
        {
            error.ShouldNotBeNull().SequenceNumber.ShouldBe(at.GetInt64());
            (error.Offset, error.Record).ShouldBe(CanonicalForm.PlaceAfter(offsets.Count, bytes, blocks));
        }
        else
        {
            (error?.SequenceNumber).ShouldBeNull();
        }
        if (error is null)
        {
            offsets.Count.ShouldBe(
                CanonicalForm.OffsetsOf(blocks).Count(),
                "a sound file gives every event stored in it"
            );
        }
        string[] expected = File.ReadAllLines(Path.Combine(folder, "expected.jsonl"));
        given.Count.ShouldBe(expected.Length);
        foreach ((JsonNode line, string wanted) in given.Zip(expected))
        {
            JsonNode.DeepEquals(line, JsonNode.Parse(wanted)).ShouldBeTrue($"{line}\n{wanted}");
        }
    }

    /// <summary>The stream of one file, the offset of each event, and the error that ended it.</summary>
    private static (List<JsonNode> Lines, List<string> Offsets, CaptureFormatException? Error) Read(
        byte[] file,
        bool includeOffset
    )
    {
        List<JsonNode> lines = [];
        List<string> offsets = [];
        long? last = null;
        using IEnumerator<EventHubsEvent> events = CaptureFile.ReadEvents(file).GetEnumerator();
        CaptureFormatException? error = null;
        try
        {
            while (events.MoveNext())
            {
                lines.Add(CanonicalForm.Written(events.Current, includeOffset));
                offsets.Add(events.Current.Offset);
                last = events.Current.SequenceNumber;
            }
        }
        catch (CaptureFormatException refusal)
        {
            refusal.LastSequenceNumber.ShouldBe(last);
            error = refusal;
        }
        events.MoveNext().ShouldBeFalse("nothing comes after the end");
        lines.Add(CanonicalForm.End(error is null ? null : CanonicalForm.ErrorName(error.Error)));
        return (lines, offsets, error);
    }
}
