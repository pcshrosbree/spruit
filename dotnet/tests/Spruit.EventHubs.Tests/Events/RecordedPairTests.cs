using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>
/// The recorded pairs in <c>testdata/pairs/</c>: a file that Capture wrote, and each of its events as the message that a hub sent.
/// Both have to give the same events. The Rust implementation reads them too.
/// </summary>
public sealed class RecordedPairTests
{
    /// <summary>So that a file or a message cannot get lost. There can be more, and each one there is read.</summary>
    private const int FilesAtLeast = 22;

    /// <inheritdoc cref="FilesAtLeast"/>
    private const int MessagesAtLeast = 59;

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "pairs");

    public static TheoryData<string> Files() =>
        [
            .. Directory
                .EnumerateFiles(s_root, "*.json")
                .Select(file => Path.GetFileNameWithoutExtension(file))
                .Order(StringComparer.Ordinal),
        ];

    /// <summary>Each expected event: the name of its file, and its place there.</summary>
    public static TheoryData<string, int> Messages()
    {
        TheoryData<string, int> messages = [];
        foreach (string file in Files().Select(row => row.Data))
        {
            for (int place = 0; place < Expected(file).Count; place++)
            {
                messages.Add(file, place);
            }
        }
        return messages;
    }

    [Fact]
    public void Pairs_InTheTestFolder_AreNotFewerThanExpected()
    {
        Files().Count.ShouldBeGreaterThanOrEqualTo(FilesAtLeast);
        Messages().Count.ShouldBeGreaterThanOrEqualTo(MessagesAtLeast);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ReadEvents_RecordedFile_GivesItsEvents(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(s_root, $"{name}.avro"));

        JsonArray found = [.. CaptureFile.ReadEvents(file).Select(Form)];

        JsonNode.DeepEquals(found, Expected(name)).ShouldBeTrue($"{name}: {found}");
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void Read_RecordedMessage_GivesItsExpectedEvent(string file, int place)
    {
        JsonNode expected = Expected(file)[place].ShouldNotBeNull();
        string name = $"{file}.{expected["seq"]}.bin";
        byte[] message = File.ReadAllBytes(Path.Combine(s_root, name));

        LiveReading reading = LiveMessages.Read(message);

        JsonObject found = Form(reading.Event.ShouldNotBeNull());
        JsonNode.DeepEquals(found, expected).ShouldBeTrue($"{name}: {found}");
    }

    /// <summary>The event without the two values that depend on where it comes from and on the read as a whole.</summary>
    private static JsonObject Form(EventHubsEvent found)
    {
        JsonObject given = CanonicalForm.Written(found, includeOffset: true)["event"].ShouldNotBeNull().AsObject();
        given.Remove("origin").ShouldBeTrue();
        given.Remove("merge_time").ShouldBeTrue();
        // A copy of its own, so that it can be put into an array.
        return given.DeepClone().AsObject();
    }

    private static JsonArray Expected(string name) =>
        JsonNode
            .Parse(File.ReadAllBytes(Path.Combine(s_root, $"{name}.json")))
            .ShouldNotBeNull()["events"]
            .ShouldNotBeNull()
            .AsArray();
}
