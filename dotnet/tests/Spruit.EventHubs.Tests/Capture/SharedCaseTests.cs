using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// The Capture file cases in <c>testdata/capture/</c>, which the Rust implementation reads too. Comparing
/// schemas is the caller's part. So a case says which schema its file has, and one that is refused for its schema
/// is read as far as the header. Which cases those are follows from their expected results, so no list of names has to be
/// kept.
/// </summary>
public sealed class SharedCaseTests
{
    /// <summary>So that a case cannot get lost: a change in the number of cases has to be made here too.</summary>
    private const int HeaderFaults = 15;
    private const int SchemaFaults = 12;
    private const int ReadToTheirEnd = 88;

    /// <summary>The results that need the schema to be looked at, which comes after the header.</summary>
    private static readonly string[] s_schemaErrors = ["invalid-schema", "unexpected-schema"];

    private static readonly string s_root = Path.Combine(AppContext.BaseDirectory, "testdata", "capture");

    public static TheoryData<string> Files() =>
        [
            .. Directory
                .EnumerateFiles(s_root, "*.avro", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(s_root, file).Replace('\\', '/'))
                .Order(StringComparer.Ordinal),
        ];

    [Theory]
    [MemberData(nameof(Files))]
    public void Read_SharedCase_IsReadOrRefusedAsExpected(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(s_root, name));
        using JsonDocument expected = Expected(name);
        string? error = Text(expected, "error");
        if (StopsInHeader(expected))
        {
            CaptureFormatException refusal = Should.Throw<CaptureFormatException>(() =>
                CaptureHeader.Read(file, CaptureLimits.Default)
            );
            SharedName(refusal.Error).ShouldBe(error);
            return;
        }
        CaptureHeader header = CaptureHeader.Read(file, CaptureLimits.Default);
        if (Text(expected, "schema") is not string schema)
        {
            return;
        }
        header.Codec.ToString().ToLowerInvariant().ShouldBe(Text(expected, "codec"));
        (List<StoredEvent> events, CaptureError? fault) = ReadBlocks(
            file,
            header,
            Enum.Parse<CaptureSchema>(schema, true)
        );
        (fault is CaptureError found ? SharedName(found) : null).ShouldBe(error);
        JsonNode? given = JsonNode.Parse(StoredEvents.Written(events));
        JsonNode? wanted = JsonNode.Parse(expected.RootElement.GetProperty("events").GetRawText());
        JsonNode.DeepEquals(given, wanted).ShouldBeTrue($"{given}");
    }

    [Fact]
    public void Files_InTheTestFolder_AreAsManyAsExpected()
    {
        int headerFaults = 0;
        int schemaFaults = 0;
        int whole = 0;
        foreach (string name in Files().Select(row => row.Data))
        {
            using JsonDocument expected = Expected(name);
            headerFaults += StopsInHeader(expected) ? 1 : 0;
            schemaFaults += s_schemaErrors.Contains(Text(expected, "error")) ? 1 : 0;
            whole += Text(expected, "schema") is null ? 0 : 1;
        }
        (headerFaults, schemaFaults, whole).ShouldBe((HeaderFaults, SchemaFaults, ReadToTheirEnd));
    }

    /// <summary>Reads all blocks. Gives the events, those before a fault included, and the fault if there is one.</summary>
    private static (List<StoredEvent> Events, CaptureError? Fault) ReadBlocks(
        byte[] file,
        CaptureHeader header,
        CaptureSchema schema
    )
    {
        CaptureBlockReader reader = new(file, header, schema, CaptureLimits.Default);
        CaptureBatch batch = new();
        List<StoredEvent> events = [];
        try
        {
            while (reader.ReadBlock(batch))
            {
                events.AddRange(batch.Events);
            }
            return (events, null);
        }
        catch (CaptureFormatException fault)
        {
            events.AddRange(batch.Events);
            return (events, fault.Error);
        }
    }

    private static JsonDocument Expected(string name) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(s_root, Path.ChangeExtension(name, ".json"))));

    private static string? Text(JsonDocument expected, string member) =>
        expected.RootElement.GetProperty(member).GetString();

    /// <summary>A case that names no schema was refused before its schema was accepted.</summary>
    private static bool StopsInHeader(JsonDocument expected) =>
        Text(expected, "schema") is null && !s_schemaErrors.Contains(Text(expected, "error"));

    /// <summary>The name that the specification gives an error (CAP-33): <c>BadMagic</c> is <c>bad-magic</c>.</summary>
    private static string SharedName(CaptureError error) =>
        string.Concat(
            error.ToString().Select(c => char.IsAsciiLetterUpper(c) ? $"-{char.ToLowerInvariant(c)}" : $"{c}")
        )[1..];
}
