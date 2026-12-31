using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Names;

/// <summary>The name cases in <c>testdata/names/</c>, which both languages share.</summary>
public sealed class NameCaseTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int FilesAtLeast = 24;
    private const int FormatsAtLeast = 51;
    private const int ErrorsAtLeast = 15;

    private static readonly List<JsonElement> s_files = CasesIn("files.json");
    private static readonly List<JsonElement> s_formats = CasesIn("formats.json");
    private static readonly List<JsonElement> s_errors = CasesIn("errors.json");

    public static TheoryData<string> Files() => [.. s_files.Select(one => TextOf(one, "name"))];

    public static TheoryData<string> Errors() => [.. s_errors.Select(one => TextOf(one, "name"))];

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
        s_errors.Count.ShouldBeGreaterThanOrEqualTo(ErrorsAtLeast);
    }

    /// <summary>A name as the case gives it: a text, none, or pieces with how often each comes.</summary>
    private static string? WrittenOut(JsonElement name) =>
        name.ValueKind is JsonValueKind.Array
            ? string.Concat(
                (name.Deserialize<List<JsonElement>>() ?? throw new InvalidDataException()).SelectMany(piece =>
                    Enumerable.Repeat(piece[0].GetString(), piece[1].GetInt32())
                )
            )
            : name.GetString();

    /// <summary>Both errors that name a file: the one for what its bytes hold, and the one for a file that cannot be had.</summary>
    [Theory]
    [MemberData(nameof(Errors))]
    public void Error_ACase_KeepsSoMuchOfTheName(string name)
    {
        JsonElement one = s_errors.Single(found =>
            string.Equals(TextOf(found, "name"), name, StringComparison.Ordinal)
        );
        string file = WrittenOut(one.GetProperty("file")).ShouldNotBeNull();
        string? field = WrittenOut(one.GetProperty("field"));
        string? text = WrittenOut(one.GetProperty("text"));
        CaptureFormatException fault = Should.Throw<CaptureFormatException>(() =>
            CaptureFormatException.Throw(CaptureError.BadSyncMarker, 7, $"The marker is wrong.")
        );

        fault.SetFile(file);
        FilesFailure gone = FilesFailure.OfFile(file, Unavailable.Gone, last: null);

        (fault.FileName, fault.Message).ShouldBe(
            (field, text is null ? "The marker is wrong." : $"{text}: The marker is wrong.")
        );
        (gone.FileName, gone.ShownName).ShouldBe((field, text));
    }

    /// <summary>Whoever answers in storage's place can send a name of any length. The error must not copy it to find out that it is too long.</summary>
    [Fact]
    public void Error_VeryLongName_IsNotCopied()
    {
        const int Rounds = 5;
        string name = new('a', 10_000_000);
        // In a single round, the runtime can take memory for itself on this thread. A copy would come in each.
        long least = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            NameInError kept = NameInError.Of(name);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            kept.Field.ShouldBeNull();
        }

        least.ShouldBeLessThan(100_000);
    }

    /// <summary>
    /// JSON and Rust have no such name. .NET writes three bytes for half a surrogate pair, so this one has 1,026, and its text ends before it.
    /// </summary>
    [Fact]
    public void Error_NameWithHalfASurrogatePair_CountsThreeBytes()
    {
        string name = new string('a', 1023) + '\ud83d';

        NameInError kept = NameInError.Of(name);

        kept.ShouldBe(new NameInError(name, new string('a', 1023) + "..."));
        NameInError.Of(name[2..]).Text.ShouldBe(name[2..]);
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void Judge_ACase_GivesItsFilesInOrderAndTheNamesThatAlmostFit(string name)
    {
        JsonElement one = s_files.Single(found => string.Equals(TextOf(found, "name"), name, StringComparison.Ordinal));
        NameFormat format = FormatOf(one, out _).ShouldNotBeNull();
        PartitionNames partition = new(format, TextOf(one, "partition"));
        PartitionListing listing = new(partition, ListBounds.Default);
        List<string> almost = [];

        foreach (string listed in NamesOf(one, "listed"))
        {
            NameKind kind = partition.Judge(listed, out FileName? file);
            (file is not null).ShouldBe(kind is NameKind.File);
            listing.Add(new ListedBlob(listed, 508, "0x8D", IsArchived: false)).ShouldBe(kind);
            if (kind is NameKind.AlmostFits)
            {
                almost.Add(listed);
            }
        }
        listing.PutInOrder(static () => { });
        List<string> files = [.. Enumerable.Range(0, listing.Count).Select(index => listing[index].Name)];

        files.ShouldBe(NamesOf(one, "files"));
        almost.ShouldBe(NamesOf(one, "almost"), ignoreOrder: true);
        if (one.TryGetProperty("read", out _))
        {
            List<string> read = NamesOf(one, "read");
            files
                .Take(files.FindLastIndex(read.Contains))
                .Where(file => !read.Contains(file))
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
