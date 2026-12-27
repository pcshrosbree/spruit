using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// The recorded pairs in <c>testdata/pairs/</c>: one event each, as the message that a hub sent and as the file that Capture wrote.
/// Both have to give the same event. The Rust implementation reads the files too.
/// </summary>
public sealed class RecordedPairTests
{
    /// <summary>So that a pair cannot get lost. There can be more, and each one there is read.</summary>
    private const int AtLeast = 14;

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "pairs");

    public static TheoryData<string> Pairs() =>
        [
            .. Directory
                .EnumerateFiles(s_root, "*.json")
                .Select(file => Path.GetFileNameWithoutExtension(file))
                .Order(StringComparer.Ordinal),
        ];

    [Fact]
    public void Pairs_InTheTestFolder_AreNotFewerThanExpected()
    {
        Pairs().Count.ShouldBeGreaterThanOrEqualTo(AtLeast);
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void ReadEvents_RecordedFile_GivesTheEvent(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(s_root, $"{name}.avro"));

        EventHubsEvent found = CaptureFile.ReadEvents(file).ShouldHaveSingleItem();

        ShouldBeTheEvent(found, name);
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Read_RecordedMessage_GivesTheEvent(string name)
    {
        byte[] message = File.ReadAllBytes(Path.Combine(s_root, $"{name}.bin"));

        LiveReading reading = LiveMessages.Read(message);

        ShouldBeTheEvent(reading.Event.ShouldNotBeNull(), name);
    }

    /// <summary>Compares all values but the two that depend on where the event comes from and on the read as a whole.</summary>
    private static void ShouldBeTheEvent(EventHubsEvent found, string name)
    {
        JsonObject given = CanonicalForm.Written(found, includeOffset: true)["event"].ShouldNotBeNull().AsObject();
        given.Remove("origin").ShouldBeTrue();
        given.Remove("merge_time").ShouldBeTrue();
        using JsonDocument pair = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(s_root, $"{name}.json")));
        JsonNode? wanted = JsonNode.Parse(pair.RootElement.GetProperty("event").GetRawText());
        JsonNode.DeepEquals(given, wanted).ShouldBeTrue($"{name}: {given}");
    }
}
