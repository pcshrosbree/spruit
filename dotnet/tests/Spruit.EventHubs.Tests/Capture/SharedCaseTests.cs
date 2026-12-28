using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// The Capture file cases in <c>testdata/capture/</c>, which the Rust implementation reads too. Each file is read in three
/// steps: the header, the schema, and the blocks. A case says which of them refuses its file. Each is read from three sources,
/// and every one has to give what the case says.
/// </summary>
public sealed class SharedCaseTests
{
    /// <summary>So that a case cannot get lost: a change in the number of cases has to be made here too.</summary>
    private const int HeaderFaults = 19;
    private const int SchemaFaults = 35;
    private const int ReadToTheirEnd = 150;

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
        foreach (Pieces source in Pieces.Sources(file))
        {
            ShouldGive(expected, source);
        }
    }

    private static void ShouldGive(JsonDocument expected, Pieces source)
    {
        CaptureLimits limits = Limits(expected);
        if (StopsInHeader(expected))
        {
            ShouldNotOpen(expected, () => source.ReadHeader(limits));
            return;
        }
        CaptureHeader header = source.ReadHeader(limits);
        if (Text(expected, "schema") is not string wantedSchema)
        {
            ShouldNotOpen(expected, () => CaptureSchemaText.Identify(header));
            return;
        }
        CaptureSchema schema = CaptureSchemaText.Identify(header);
        schema.ToString().ToLowerInvariant().ShouldBe(wantedSchema);
        header.Codec.ToString().ToLowerInvariant().ShouldBe(Text(expected, "codec"));
        (List<JsonNode> events, CaptureFormatException? fault) = ReadBlocks(source, header, schema, limits);
        ShouldBeTheError(expected, fault);
        JsonNode? given = JsonNode.Parse(new JsonArray([.. events]).ToJsonString());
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

    /// <summary>The case of a file that is refused before its first block: nothing of the file is known or delivered.</summary>
    private static void ShouldNotOpen(JsonDocument expected, Action read)
    {
        ShouldBeTheError(expected, Should.Throw<CaptureFormatException>(read));
        Text(expected, "schema").ShouldBeNull();
        Text(expected, "codec").ShouldBeNull();
        expected.RootElement.GetProperty("events").GetArrayLength().ShouldBe(0);
    }

    /// <summary>Reads all blocks. Gives the events, those before a fault included, and the fault if there is one.</summary>
    private static (List<JsonNode> Events, CaptureFormatException? Fault) ReadBlocks(
        Pieces source,
        CaptureHeader header,
        CaptureSchema schema,
        CaptureLimits limits
    )
    {
        CaptureBlockReader reader = new(header, schema, limits, new CaptureInflater());
        CaptureBatch batch = new();
        List<JsonNode> events = [];
        try
        {
            while (source.ReadBlock(reader, batch))
            {
                events.AddRange(batch.Events.Select(StoredEvents.Written));
            }
            return (events, null);
        }
        catch (CaptureFormatException fault)
        {
            events.AddRange(batch.Events.Select(StoredEvents.Written));
            return (events, fault);
        }
    }

    private static JsonDocument Expected(string name) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(s_root, Path.ChangeExtension(name, ".json"))));

    private static string? Text(JsonDocument expected, string member) =>
        expected.RootElement.GetProperty(member).GetString();

    /// <summary>A case that names no schema was refused before its schema was accepted.</summary>
    private static bool StopsInHeader(JsonDocument expected) =>
        Text(expected, "schema") is null && !s_schemaErrors.Contains(Text(expected, "error"));

    /// <summary>The file of a case and the limits that it names, for a read from another source.</summary>
    internal static (byte[] File, CaptureLimits Limits) FileAndLimits(string name)
    {
        using JsonDocument expected = Expected(name);
        return (File.ReadAllBytes(Path.Combine(s_root, name)), Limits(expected));
    }

    /// <summary>The limits of a case: the defaults, but for those that its <c>limits</c> names.</summary>
    private static CaptureLimits Limits(JsonDocument expected)
    {
        CaptureLimits limits = CaptureLimits.Default;
        if (!expected.RootElement.TryGetProperty("limits", out JsonElement given))
        {
            return limits;
        }
        using JsonElement.ObjectEnumerator named = given.EnumerateObject();
        foreach (JsonProperty limit in named)
        {
            long value = limit.Value.GetInt64();
            limits = limit.Name switch
            {
                "metadata-entries" => limits with { MaxMetadataEntries = value },
                "metadata-entry-bytes" => limits with { MaxMetadataEntryBytes = checked((int)value) },
                "block-records" => limits with { MaxBlockRecords = value },
                "block-bytes" => limits with { MaxBlockBytes = checked((int)value) },
                "decompressed-block-bytes" => limits with { MaxDecompressedBlockBytes = checked((int)value) },
                "decompressed-file-bytes" => limits with { MaxDecompressedFileBytes = value },
                "map-entries" => limits with { MaxMapEntries = value },
                "batch-bytes" => limits with { MaxBatchBytes = value },
                _ => throw new InvalidOperationException($"Unknown Capture limit '{limit.Name}'."),
            };
        }
        return limits;
    }

    /// <summary>Compares an error with what the case says: its name, and for a limit which one it is and its value.</summary>
    private static void ShouldBeTheError(JsonDocument expected, CaptureFormatException? fault)
    {
        (fault is null ? null : SharedName(fault.Error)).ShouldBe(Text(expected, "error"));
        string? limit = expected.RootElement.TryGetProperty("limit", out JsonElement named) ? named.GetString() : null;
        (fault?.Limit is CaptureLimitName found ? SharedName(found) : null).ShouldBe(limit);
        long? value = limit is null ? null : expected.RootElement.GetProperty("limits").GetProperty(limit).GetInt64();
        (fault?.LimitValue).ShouldBe(value);
    }

    /// <summary>The name that the specification gives an error or a limit: <c>BadMagic</c> is <c>bad-magic</c>.</summary>
    private static string SharedName(Enum value) =>
        string.Concat(
            value.ToString().Select(c => char.IsAsciiLetterUpper(c) ? $"-{char.ToLowerInvariant(c)}" : $"{c}")
        )[1..];
}
