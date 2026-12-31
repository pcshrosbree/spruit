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
        string partition = "0",
        ListBounds? bounds = null
    ) =>
        new(
            new PartitionNames(NameFormat.Create(format, account, hub, out _).ShouldNotBeNull(), partition),
            bounds ?? ListBounds.Default
        );

    /// <summary>
    /// While the list grows, its old room and its new one are there together. So the new one is no greater than it can ever need. The runtime can take memory for itself on
    /// this thread while an entry is added. So each entry counts with the least that it takes in several lists: what the list itself takes is the same each time.
    /// </summary>
    [Fact]
    public void Add_TheRoomIsFull_TakesNoMoreThanTheBoundNeeds()
    {
        const int Names = 600;
        const int Lists = 5;
        long[][] taken = [.. Enumerable.Range(0, Lists).Select(_ => TakenByEach(Names))];

        long[] least = [.. Enumerable.Range(0, Names).Select(entry => taken.Min(list => list[entry]))];
        long most = least.Max();
        int at = Array.IndexOf(least, most);
        // A file takes 32 bytes. The rest is for its name, which is taken apart. Twice the room before would be for 1,024 files.
        most.ShouldBeLessThan(
            (Names * 32) + 4_000,
            $"File {at + 1} of {Names}. Its bytes in each list: {string.Join(", ", taken.Select(list => list[at]))}."
        );
    }

    /// <summary>The bytes that each entry of a list takes, but for the first one: with that comes a piece for the texts too, which is enough for all of them.</summary>
    private static long[] TakenByEach(int names)
    {
        PartitionListing listing = Listing(bounds: ListBounds.Default with { Names = names });
        long[] taken = new long[names];
        for (int i = 0; i < names; i++)
        {
            ListedBlob entry = Entry($"14/14_{i + 1}.avro", 508);
            long before = GC.GetAllocatedBytesForCurrentThread();
            _ = listing.Add(entry);
            taken[i] = i == 0 ? 0 : GC.GetAllocatedBytesForCurrentThread() - before;
        }
        listing.IsTooLong.ShouldBeFalse();
        return taken;
    }

    /// <summary>An entry of the default format's hour above.</summary>
    private static ListedBlob Entry(string end, long? length, string tag = "0x8D", bool isArchived = false) =>
        new(Hour + end, length, tag, isArchived);

    /// <summary>Takes all entries, puts the list in order, and asks about each file that could be a folder, as a read of all files does.</summary>
    /// <returns>The files that are left, and the names that were asked about.</returns>
    private static (List<ListedBlob> Files, List<string> Asked) Take(
        PartitionListing listing,
        IEnumerable<ListedBlob> entries,
        IReadOnlyCollection<string> folders
    )
    {
        foreach (ListedBlob entry in entries)
        {
            _ = listing.Add(entry);
        }
        listing.PutInOrder(static () => { });
        (List<ListedBlob> files, List<string> asked) = ([], []);
        for (int index = 0; index < listing.Count; index++)
        {
            ListedBlob? file = listing[index];
            if (listing.CanBeAFolder(index))
            {
                string name = listing[index].Name;
                asked.Add(name);
                file = folders.Contains(name, StringComparer.Ordinal) ? listing.BesideFolder(index) : file;
            }
            if (file is ListedBlob left)
            {
                files.Add(left);
            }
        }
        return (files, asked);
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

        (List<ListedBlob> files, List<string> asked) = Take(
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
        files.Select(file => file.Name).ShouldBe(NamesOf(one, "files"));
    }

    /// <summary>Its mark and its tier are those of the last entry (decision 0108, point 4).</summary>
    [Fact]
    public void Files_OneNameTwice_TheLastEntryCounts()
    {
        PartitionListing listing = Listing();
        ListedBlob last = Entry("21/14.avro", 600, "0x8E", isArchived: true);

        (List<ListedBlob> files, List<string> asked) = Take(
            listing,
            [Entry("21/14.avro", 508), Entry("21/15.avro", 508), last],
            []
        );

        files.ShouldBe([last, Entry("21/15.avro", 508)]);
        asked.ShouldBeEmpty();
    }

    /// <summary>Of several entries that are a file for sure, the last one counts then, wherever the folder stands between them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_AFolderBesideTwoFilesOfItsName_LeavesTheLastOfThem(bool isAFolder)
    {
        ListedBlob folder = Entry("21/14.avro", null, "0x3");

        (List<ListedBlob> files, List<string> asked) = Take(
            Listing(),
            [Entry("21/14.avro", 0, "0x0"), Entry("21/14.avro", 1, "0x1"), Entry("21/14.avro", 2, "0x2"), folder],
            isAFolder ? [folder.Name] : []
        );

        files.ShouldBe([isAFolder ? Entry("21/14.avro", 2, "0x2") : folder]);
        asked.ShouldBe([folder.Name]);
    }

    /// <summary>Names before it came twice as well, so its place among the entries is not its place among the files.</summary>
    [Fact]
    public void Files_AFolderBehindANameThatCameTwice_LeavesItsOwnFile()
    {
        ListedBlob file = Entry("21/15.avro", 3, "0x3", isArchived: true);
        ListedBlob folder = Entry("21/15.avro", 0, "0x4");

        (List<ListedBlob> files, _) = Take(
            Listing(),
            [Entry("21/14.avro", 1, "0x1"), Entry("21/14.avro", 2, "0x2"), file, folder],
            [folder.Name]
        );

        files.ShouldBe([Entry("21/14.avro", 2, "0x2"), file]);
    }

    /// <summary>The next name does not get a file that belongs to the one before.</summary>
    [Fact]
    public void Files_AFolderBehindAnotherName_HasNoFileBesideIt()
    {
        ListedBlob folder = Entry("21/15.avro", 0);

        Take(Listing(), [Entry("21/14.avro", 508), folder], [folder.Name]).Files.ShouldBe([Entry("21/14.avro", 508)]);
    }

    /// <summary>All that a listing says of a file comes back, whatever it is.</summary>
    [Fact]
    public void Files_AnyFile_ComesBackAsItWasListed()
    {
        string[] numbers = ["", "_1", "_999999999", "_1000000000", "_4294967297", "_99999999999999999999"];
        Gen<ListedBlob> any = Gen.Select(
            Gen.Int[0, numbers.Length - 1],
            Gen.Long[-1, long.MaxValue].Select(length => length < 0 ? null : (long?)length),
            Gen.String[Gen.Char['!', '~'], 0, 300].Select(tag => tag.Length == 0 ? null : tag),
            Gen.Bool,
            (number, length, tag, isArchived) =>
                new ListedBlob($"{Hour}21/14{numbers[number]}.avro", length, tag, isArchived)
        );
        any.Array[1, 6]
            .Sample(listed =>
            {
                PartitionListing listing = Listing();
                foreach (ListedBlob one in listed)
                {
                    listing.Add(one).ShouldBe(NameKind.File);
                }

                listing.PutInOrder(static () => { });

                Enumerable
                    .Range(0, listing.Count)
                    .Select(index => listing[index])
                    .ShouldBe(
                        listed.GroupBy(one => one.Name, StringComparer.Ordinal).Select(same => same.Last()),
                        ignoreOrder: true
                    );
            });
    }

    /// <summary>Each bound alone: what just fits is kept, and one more is too much. An entry whose name has come before counts too.</summary>
    [Theory]
    [InlineData(2, 100, 100, "14.avro", "0x1", "14.avro", "0x1", "14.avro", "0x1")]
    [InlineData(100, 5, 100, "14_12.avro", "0x1", "14_123.avro", "0x1", "14_1.avro", "0x1")]
    [InlineData(100, 5, 100, "14_12.avro", "0x1", "14_12.avro", "0x1", "14_12.avro", "0x1")]
    [InlineData(100, 20, 100, "14_1000000000.avro", "0x1", "14_1000000001.avro", "0x1", "14_1.avro", "0x1")]
    [InlineData(100, 100, 7, "14.avro", "0x1", "15.avro", "0x12", "16.avro", "1")]
    [InlineData(100, 100, 7, "14.avro", "0x1", "14.avro", "0x12", "14.avro", "1")]
    public void Add_OverABound_IsTooLong(
        int names,
        long digits,
        long characters,
        string first,
        string firstTag,
        string second,
        string secondTag,
        string third,
        string thirdTag
    )
    {
        PartitionListing listing = Listing(bounds: new ListBounds(names, digits, characters));
        listing.Add(Entry("21/" + first, 508, firstTag)).ShouldBe(NameKind.File);
        listing.Add(Entry("21/" + second, 508, secondTag)).ShouldBe(NameKind.File);
        listing.IsTooLong.ShouldBeFalse();

        listing.Add(Entry("21/" + third, 508, thirdTag)).ShouldBe(NameKind.File);

        listing.IsTooLong.ShouldBeTrue();
        listing.Count.ShouldBe(2);
        // It stays so, also for an entry that would fit.
        _ = listing.Add(Entry("21/59.avro", 508, ""));
        (listing.IsTooLong, listing.Count).ShouldBe((true, 2));
    }

    [Fact]
    public void Add_OtherNames_CountForNoBound()
    {
        PartitionListing listing = Listing(bounds: new ListBounds(1, 0, 0));

        listing.Add(new ListedBlob("another/file.avro", 508, "0x8D", IsArchived: false)).ShouldBe(NameKind.Other);
        listing.Add(Entry("21/14", 508)).ShouldBe(NameKind.AlmostFits);

        (listing.IsTooLong, listing.Count).ShouldBe((false, 0));
    }

    /// <summary>Those of ITEM-24.</summary>
    [Fact]
    public void Default_Bounds_AreThoseOfTheRule() =>
        ListBounds.Default.ShouldBe(new ListBounds(10_000_000, 200_000_000, 400_000_000));

    /// <summary>The program cancels during one comparison, and there is no further one.</summary>
    [Fact]
    public void PutInOrder_CancelledInTheMiddle_EndsBeforeTheNextComparison()
    {
        using CancellationTokenSource stop = new();
        PartitionListing listing = Listing();
        for (int second = 0; second < 60; second++)
        {
            listing.Add(Entry($"21/{second * 7 % 60:D2}.avro", 508)).ShouldBe(NameKind.File);
        }
        int looks = 0;

        OperationCanceledException error = Should.Throw<OperationCanceledException>(() =>
            listing.PutInOrder(() =>
            {
                stop.Token.ThrowIfCancellationRequested();
                if (++looks == 100)
                {
                    stop.Cancel();
                }
            })
        );

        (looks, error.CancellationToken).ShouldBe((100, stop.Token));
    }

    /// <summary>One file needs no comparison, and an empty list has no entry either.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PutInOrder_CancelledBefore_EndsAlsoWithOneFileOrNone(bool hasFile)
    {
        PartitionListing listing = Listing();
        if (hasFile)
        {
            listing.Add(Entry("21/14.avro", 508)).ShouldBe(NameKind.File);
        }

        Should.Throw<OperationCanceledException>(() =>
            listing.PutInOrder(new CancellationToken(canceled: true).ThrowIfCancellationRequested)
        );
    }

    /// <summary>.NET would put it into an exception that says only that a comparison has failed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PutInOrder_TheLookThrows_ThatVeryExceptionComesOut(bool lacksMemory)
    {
        PartitionListing listing = Listing();
        listing.Add(Entry("21/14.avro", 508)).ShouldBe(NameKind.File);
        listing.Add(Entry("21/15.avro", 508)).ShouldBe(NameKind.File);
#pragma warning disable CA2201 // It stands in for the runtime's.
        Exception thrown = lacksMemory ? new OutOfMemoryException() : new OperationCanceledException();
#pragma warning restore CA2201

        Should.Throw(() => listing.PutInOrder(() => throw thrown), thrown.GetType()).ShouldBeSameAs(thrown);
    }

    /// <summary>With millions of files, that part takes its time too.</summary>
    /// <param name="fromTheEnd">Which look throws: the last one, when all is done, or the one before it, for the last entry.</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void PutInOrder_CancelledAfterTheSort_IsHeardUpToTheEnd(int fromTheEnd)
    {
        int looks = 0;
        Listed().PutInOrder(() => looks++);
        int left = looks - fromTheEnd + 1;

        Should.Throw<OperationCanceledException>(() =>
            Listed()
                .PutInOrder(() =>
                {
                    if (--left == 0)
                    {
                        throw new OperationCanceledException();
                    }
                })
        );

        // One for each of the two comparisons that three entries in order need, one for each entry, and one at the end.
        looks.ShouldBeGreaterThanOrEqualTo(6);

        static PartitionListing Listed()
        {
            PartitionListing listing = Listing();
            listing.Add(Entry("21/14.avro", 508)).ShouldBe(NameKind.File);
            listing.Add(Entry("21/14.avro", 508)).ShouldBe(NameKind.File);
            listing.Add(Entry("21/15.avro", 508)).ShouldBe(NameKind.File);
            return listing;
        }
    }

    /// <summary>A file without a usable ETag can't be asked for. An empty one would look as if it could.</summary>
    [Fact]
    public void Files_AFileWithoutAnETag_StillHasNone()
    {
        PartitionListing listing = Listing();
        listing.Add(new ListedBlob(Hour + "21/14.avro", 508, ETag: null, IsArchived: false)).ShouldBe(NameKind.File);

        listing.PutInOrder(static () => { });

        listing[0].ETag.ShouldBeNull();
    }

    /// <summary>By the number behind the time, and not by the letters of the name.</summary>
    [Fact]
    public void Files_TheTenthOfASecond_ComesBehindTheSecondOne()
    {
        PartitionListing listing = Listing();
        ListedBlob tenth = Entry("21/14_10.avro", 508);
        ListedBlob second = Entry("21/14_2.avro", 508);

        Take(listing, [tenth, second], []).Files.ShouldBe([second, tenth]);
    }

    /// <summary>The second point of the decision asks about the names of files alone.</summary>
    [Fact]
    public void Add_NameThatAlmostFits_IsNotAskedAbout()
    {
        (List<ListedBlob> files, List<string> asked) = Take(Listing(), [Entry("21/14", 0)], []);

        (files.Count, asked.Count).ShouldBe((0, 0));
    }

    /// <summary>
    /// Whatever comes in whatever order: a name is left out only if storage calls it a folder and no entry of it has a byte. It is asked about once, and
    /// only if its last entry has none: no other one is needed otherwise.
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

                    (List<ListedBlob> files, List<string> asked) = Take(listing, all, [.. folders.Select(NameOf)]);

                    asked.ShouldBe(
                        listed
                            .GroupBy(one => one.Minute)
                            .Where(same => same.Last().Length is null or 0)
                            .Select(same => NameOf(same.Key))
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
                    files.ShouldBe(expected);
                }
            );
    }
}
