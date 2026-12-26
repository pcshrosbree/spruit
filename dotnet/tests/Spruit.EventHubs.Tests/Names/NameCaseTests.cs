using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Names;
using Xunit;

namespace Spruit.EventHubs.Tests.Names;

/// <summary>The name cases in <c>testdata/names/</c>, which both languages share.</summary>
public sealed class NameCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int FilesAtLeast = 24;
    private const int FormatsAtLeast = 23;

    private static readonly List<JsonElement> s_files = CasesIn("files.json");
    private static readonly List<JsonElement> s_formats = CasesIn("formats.json");

    public static TheoryData<string> Files() => [.. s_files.Select(one => TextOf(one, "name"))];

    /// <summary>By number, since a format can stand there twice, for two hubs.</summary>
    public static TheoryData<int, string> Formats()
    {
        TheoryData<int, string> cases = [];
        foreach ((int number, JsonElement one) in s_formats.Index())
        {
            cases.Add(number, TextOf(one, "description"));
        }
        return cases;
    }

    private static List<JsonElement> CasesIn(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "testdata", "names", file);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone().Deserialize<List<JsonElement>>() ?? throw new InvalidDataException(file);
    }

    private static string TextOf(JsonElement one, string key) =>
        one.GetProperty(key).GetString() ?? throw new InvalidDataException(key);

    private static List<string> NamesOf(JsonElement one, string key) =>
        one.GetProperty(key).Deserialize<List<string>>() ?? throw new InvalidDataException(key);

    private static NameFormat? FormatOf(JsonElement one, out NameFormatFault? fault) =>
        NameFormat.Create(
            one.TryGetProperty("format", out JsonElement format) ? $"{format}" : NameFormat.Default,
            TextOf(one, "namespace"),
            TextOf(one, "hub"),
            out fault
        );

    [Fact]
    public void Cases_AreAllThere()
    {
        s_files.Count.ShouldBeGreaterThanOrEqualTo(FilesAtLeast);
        s_formats.Count.ShouldBeGreaterThanOrEqualTo(FormatsAtLeast);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Judge_ACase_GivesItsFilesInOrderAndTheNamesThatAlmostFit(string name)
    {
        JsonElement one = s_files.Single(found => string.Equals(TextOf(found, "name"), name, StringComparison.Ordinal));
        NameFormat format = FormatOf(one, out _).ShouldNotBeNull();
        PartitionNames partition = new(format, TextOf(one, "partition"));
        List<FileName> files = [];
        List<string> almost = [];

        foreach (string listed in NamesOf(one, "listed"))
        {
            NameKind kind = partition.Judge(listed, out FileName? file);
            (file is not null).ShouldBe(kind is NameKind.File);
            if (file is not null)
            {
                files.Add(file);
            }
            else if (kind is NameKind.AlmostFits)
            {
                almost.Add(listed);
            }
        }
        files.Sort(FileName.Compare);

        files.Select(file => file.Name).ShouldBe(NamesOf(one, "files"));
        almost.ShouldBe(NamesOf(one, "almost"), ignoreOrder: true);
        if (one.TryGetProperty("read", out _))
        {
            List<string> read = NamesOf(one, "read");
            FileName last = files.FindLast(file => read.Contains(file.Name)).ShouldNotBeNull();
            files
                .Where(file => !read.Contains(file.Name) && FileName.Compare(file, last) < 0)
                .Select(file => file.Name)
                .ShouldBe(NamesOf(one, "late"));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Create_ACase_IsRefusedOrNot(int number, string description)
    {
        JsonElement one = s_formats[number];

        NameFormat? format = FormatOf(one, out NameFormatFault? fault);

        bool isRefused = one.GetProperty("refused").GetBoolean();
        (format is null).ShouldBe(isRefused, description);
        (fault is not null).ShouldBe(isRefused);
        // The cases that name a shared name are those of a format that is one.
        (fault is NameFormatFault.SharedName).ShouldBe(one.TryGetProperty("shared", out _));
    }
}
