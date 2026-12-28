using System.Text.Json;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// Which entries of a listing are the partition's files: the cases in <c>testdata/names/folders.json</c>, which both languages share, and what they
/// cannot show.
/// </summary>
public sealed class PartitionListingTests
{
    /// <summary>So that cases cannot get lost. There can be more, and each is read.</summary>
    private const int CasesAtLeast = 12;

    private const string Hour = "contoso/orders/0/2026/12/17/22/";

    /// <summary>Two that leave a doubt, and two that do not.</summary>
    private static readonly long?[] s_lengths = [null, 0, 1, 508];

    private static readonly List<JsonElement> s_cases = Cases();

    public static TheoryData<string> Names() => [.. s_cases.Select(one => TextOf(one, "name"))];

    private static List<JsonElement> Cases()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "testdata", "names", "folders.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.Clone().Deserialize<List<JsonElement>>() ?? throw new InvalidDataException(path);
    }

    private static string TextOf(JsonElement one, string key) =>
        one.GetProperty(key).GetString() ?? throw new InvalidDataException(key);

    private static List<string> NamesOf(JsonElement one, string key) =>
        one.GetProperty(key).Deserialize<List<string>>() ?? throw new InvalidDataException(key);

    private static PartitionListing Listing(
        string format = NameFormat.Default,
        string account = "contoso",
        string hub = "orders",
        string partition = "0"
    ) => new(new PartitionNames(NameFormat.Create(format, account, hub, out _).ShouldNotBeNull(), partition));

    /// <summary>An entry of the default format's hour above.</summary>
    private static ListedBlob Entry(string end, long? length, string tag = "0x8D", bool isArchived = false) =>
        new(Hour + end, length, tag, isArchived);

    /// <summary>Takes all entries, and answers each question.</summary>
    /// <returns>The questions, in their order.</returns>
    private static List<string> Take(
        PartitionListing listing,
        IEnumerable<ListedBlob> entries,
        IReadOnlyCollection<string> folders
    )
    {
        List<string> asked = [];
        foreach (ListedBlob entry in entries)
        {
            _ = listing.Add(entry, out bool isInDoubt);
            if (isInDoubt)
            {
                asked.Add(entry.Name);
            }
        }
        foreach (string name in asked.Where(folders.Contains))
        {
            listing.IsAFolder(name);
        }
        return asked;
    }

    [Fact]
    public void Cases_AreAllThere() => s_cases.Count.ShouldBeGreaterThanOrEqualTo(CasesAtLeast);

    [Theory]
    [MemberData(nameof(Names))]
    public void Files_ACase_AsksOnceForEachNameAndLeavesTheFoldersOut(string name)
    {
        JsonElement one = s_cases.Single(found => string.Equals(TextOf(found, "name"), name, StringComparison.Ordinal));
        PartitionListing listing = Listing(
            one.TryGetProperty("format", out JsonElement format) ? $"{format}" : NameFormat.Default,
            TextOf(one, "namespace"),
            TextOf(one, "hub"),
            TextOf(one, "partition")
        );
        List<JsonElement> listed = one.GetProperty("listed").Deserialize<List<JsonElement>>().ShouldNotBeNull();

        List<string> asked = Take(
            listing,
            listed.Select(entry => new ListedBlob(
                TextOf(entry, "name"),
                entry.GetProperty("length").Deserialize<long?>(),
                "0x8D",
                IsArchived: false
            )),
            NamesOf(one, "folders")
        );

        // A name that is asked about twice would stand here twice.
        asked.ShouldBe(NamesOf(one, "asked"), ignoreOrder: true);
        listing.Files().Select(file => file.Name).ShouldBe(NamesOf(one, "files"));
    }

    /// <summary>Its mark and its tier are those of the last entry (decision 0108, point 4).</summary>
    [Fact]
    public void Files_OneNameTwice_TheLastEntryCounts()
    {
        PartitionListing listing = Listing();
        ListedBlob last = Entry("21/14.avro", 600, "0x8E", isArchived: true);

        Take(listing, [Entry("21/14.avro", 508), Entry("21/15.avro", 508), last], []).ShouldBeEmpty();

        listing.Files().ShouldBe([last, Entry("21/15.avro", 508)]);
    }

    /// <summary>The answer can come before the last page. It holds for the entries behind it too.</summary>
    [Fact]
    public void Files_AFolderThatIsKnownEarly_StaysOut()
    {
        PartitionListing listing = Listing();
        ListedBlob first = Entry("21/14.avro", 0);
        listing.Add(first, out bool isInDoubt);
        isInDoubt.ShouldBeTrue();
        listing.IsAFolder(first.Name);

        listing.Add(Entry("21/14.avro", null), out isInDoubt);

        isInDoubt.ShouldBeFalse();
        listing.Files().ShouldBeEmpty();
    }

    /// <summary>By the number behind the time, and not by the letters of the name.</summary>
    [Fact]
    public void Files_TheTenthOfASecond_ComesBehindTheSecondOne()
    {
        PartitionListing listing = Listing();
        ListedBlob tenth = Entry("21/14_10.avro", 508);
        ListedBlob second = Entry("21/14_2.avro", 508);

        Take(listing, [tenth, second], []).ShouldBeEmpty();

        listing.Files().ShouldBe([second, tenth]);
    }

    /// <summary>The second point of the decision asks about the names of files alone.</summary>
    [Fact]
    public void Add_NameThatAlmostFits_IsNotInDoubt()
    {
        PartitionListing listing = Listing();

        listing.Add(Entry("21/14", 0), out bool isInDoubt).ShouldBe(NameKind.AlmostFits);

        isInDoubt.ShouldBeFalse();
        listing.Files().ShouldBeEmpty();
    }

    /// <summary>
    /// Whatever comes in whatever order: a name is left out only if storage calls it a folder and no entry of it has a byte. It is asked about once, and
    /// only if an entry has none.
    /// </summary>
    [Fact]
    public void Files_AnyEntries_OnlyFoldersAreMissing()
    {
        Gen<(int Minute, long? Length)[]> entries = Gen.Select(
            Gen.Int[0, 5],
            Gen.Int[0, 3].Select(which => s_lengths[which])
        ).Array[0, 12];

        Gen.Select(entries, Gen.Int[0, 5].HashSet[0, 6])
            .Sample(
                (listed, folders) =>
                {
                    PartitionListing listing = Listing();
                    static string NameOf(int minute) => $"{Hour}{minute:00}/14.avro";
                    ListedBlob[] all =
                    [
                        .. listed.Select(
                            (one, number) => new ListedBlob(NameOf(one.Minute), one.Length, $"{number}", false)
                        ),
                    ];

                    List<string> asked = Take(listing, all, [.. folders.Select(NameOf)]);

                    asked
                        .Order(StringComparer.Ordinal)
                        .ShouldBe(
                            listed
                                .Where(one => one.Length is null or 0)
                                .Select(one => NameOf(one.Minute))
                                .Distinct(StringComparer.Ordinal)
                                .Order(StringComparer.Ordinal)
                        );
                    List<ListedBlob> expected = [];
                    for (int minute = 0; minute <= 5; minute++)
                    {
                        ListedBlob[] left =
                        [
                            .. all.Where(
                                (_, number) =>
                                    listed[number].Minute == minute
                                    && (listed[number].Length > 0 || !folders.Contains(minute))
                            ),
                        ];
                        expected.AddRange(left.TakeLast(1));
                    }
                    listing.Files().ShouldBe(expected);
                }
            );
    }
}
