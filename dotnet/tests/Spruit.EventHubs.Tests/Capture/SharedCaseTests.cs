using System.Buffers.Binary;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>
/// The Capture file cases in <c>testdata/capture/</c>, which the Rust implementation reads too. Until the whole
/// decoder is here, each case is checked as far as the header goes: the error of one that is refused there, and otherwise that
/// the header is read, with its codec. Where a case stops follows from its expected
/// result, so no list of names has to be kept.
/// </summary>
public sealed class SharedCaseTests
{
    /// <summary>So that a case cannot get lost: a change in the number of cases has to be made here too.</summary>
    private const int Cases = 115;
    private const int HeaderFaults = 15;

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
        if (Text(expected, "codec") is string codec)
        {
            header.Codec.ToString().ToLowerInvariant().ShouldBe(codec);
        }
        if (error is null)
        {
            // A sound file ends with its marker, and has a block after the header.
            BinaryPrimitives.ReadUInt128LittleEndian(file.AsSpan()[^CaptureHeader.SyncBytes..]).ShouldBe(header.Sync);
            header.End.ShouldBeLessThan(file.Length);
        }
    }

    [Fact]
    public void Files_InTheTestFolder_AreAsManyAsExpected()
    {
        string[] names = [.. Files().Select(row => row.Data)];
        names.Length.ShouldBe(Cases);
        names
            .Count(name =>
            {
                using JsonDocument expected = Expected(name);
                return StopsInHeader(expected);
            })
            .ShouldBe(HeaderFaults);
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
