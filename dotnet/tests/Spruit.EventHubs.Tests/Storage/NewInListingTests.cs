using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What a second listing has that the first one had not. A file is written as <c>minute</c> or <c>minute_number</c>, and <c>!</c> behind it is another version.</summary>
public sealed class NewInListingTests
{
    private const string Hour = "contoso/orders/0/2026/12/17/22/";

    private static readonly string[] s_numbers = ["", "_1", "_2", "_10", "_999999999", "_1000000000"];

    private static PartitionListing Listed(string files)
    {
        NameFormat format = NameFormat.Create(NameFormat.Default, "contoso", "orders", out _).ShouldNotBeNull();
        PartitionListing listing = new(new PartitionNames(format, "0"), ListBounds.Default);
        foreach (string file in files.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            listing.Add(
                new ListedBlob(
                    NameOf(file.TrimEnd('!')),
                    508,
                    file.Contains('!', StringComparison.Ordinal) ? "0x9E" : "0x8D",
                    false
                )
            );
        }
        listing.PutInOrder(static () => { });
        return listing;
    }

    private static string NameOf(string file) => $"{Hour}{file.Split('_')[0]}/{file}.avro";

    private static string[] NamesOf(PartitionListing files) =>
        [.. Enumerable.Range(0, files.Count).Select(index => files[index].Name)];

    private static FileMark MarkOf(string file)
    {
        PartitionListing alone = Listed(file);
        return alone.MarkOf(0);
    }

    private static NewInListing Since(string before, string now, string last) =>
        Listed(now).Since(Listed(before), MarkOf(last), static () => { });

    private static void ShouldBe(NewInListing found, string toRead, int tooLate = 0, bool lastHasChanged = false)
    {
        NamesOf(found.ToRead).ShouldBe(toRead.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(NameOf));
        (found.TooLate, found.LastHasChanged).ShouldBe((tooLate, lastHasChanged));
    }

    [Fact]
    public void Since_TheSameList_HasNothingNew() => ShouldBe(Since("10 11 12", "10 11 12", last: "12"), "");

    [Fact]
    public void Since_FilesBehindTheLastOne_AreToBeReadInOrder() =>
        ShouldBe(Since("10 11", "10 11 14 12 13", last: "11"), "12 13 14");

    /// <summary>The file at 12 held no event, so the last one that gave an event is the one at 11.</summary>
    [Fact]
    public void Since_AFileBetweenTheLastEventAndAnEmptyOne_IsToBeRead() =>
        ShouldBe(Since("10 11 13", "10 11 12 13", last: "11"), "12");

    [Fact]
    public void Since_AFileBeforeTheLastEvent_IsTooLate() =>
        ShouldBe(Since("10 12", "09 10 11 12", last: "12"), "", tooLate: 2);

    [Fact]
    public void Since_AnEmptyFileInAnotherVersion_IsToBeReadAgain() =>
        ShouldBe(Since("10 11 12", "10 11 12!", last: "11"), "12");

    [Fact]
    public void Since_AFinishedFileInAnotherVersion_IsTooLate() =>
        ShouldBe(Since("10 11", "10! 11", last: "11"), "", tooLate: 1);

    [Fact]
    public void Since_TheLastFileInAnotherVersion_SaysSoAndIsNotRead() =>
        ShouldBe(Since("10 11", "10 11! 12", last: "11"), "12", lastHasChanged: true);

    [Fact]
    public void Since_FinishedFilesAreGone_SaysNothingOfThem() =>
        ShouldBe(Since("09 10 11", "11 12", last: "11"), "12");

    /// <summary>Its place still counts.</summary>
    [Fact]
    public void Since_TheLastFileIsGone_StillKnowsWhatStandsBehindIt() =>
        ShouldBe(Since("10 11", "10 105 12", last: "11"), "12");

    [Fact]
    public void Since_TheLastFileComesBack_IsNotReadAgain() =>
        ShouldBe(Since("10", "10 11", last: "11"), "", lastHasChanged: true);

    /// <summary>Within one second, a longer number is a later file, whatever its first digit.</summary>
    [Theory]
    [InlineData("14_9", "14_10")]
    [InlineData("14", "14_1")]
    [InlineData("14_999999999", "14_1000000000")]
    [InlineData("14_1000000000", "14_1000000001")]
    [InlineData("14_99999999999999999998", "14_99999999999999999999")]
    public void Since_FilesOfOneSecond_AreComparedByTheirNumber(string last, string later)
    {
        ShouldBe(Since(last, $"{last} {later}", last), later);
        ShouldBe(Since(later, $"{last} {later}", later), "", tooLate: 1);
    }

    /// <summary>The numbers of the two lists are kept apart, each beside its own ETags.</summary>
    [Fact]
    public void Since_LongNumbersInBothLists_AreFoundAgain() =>
        ShouldBe(
            Since("14_1000000005 14_2000000005", "14_1000000005 14_1000000006 14_2000000005", last: "14_1000000005"),
            "14_1000000006"
        );

    /// <summary>What could be a folder is still asked about, and what stands beside it is still there.</summary>
    [Fact]
    public void Since_ANewNameIsAFolderAndAFile_KeepsBoth()
    {
        PartitionListing toRead = WithFolder("0xAA").Since(Listed("10 11"), MarkOf("11"), static () => { }).ToRead;

        (toRead.Count, toRead.CanBeAFolder(0), toRead.BesideFolder(0)?.Length).ShouldBe((1, true, 700));
    }

    /// <summary>Files 10 and 11, and a folder with the name of 12. Beside that, a file of the same name, if it has an ETag.</summary>
    private static PartitionListing WithFolder(string? beside)
    {
        PartitionListing listing = new(
            new PartitionNames(
                NameFormat.Create(NameFormat.Default, "contoso", "orders", out _).ShouldNotBeNull(),
                "0"
            ),
            ListBounds.Default
        );
        listing.Add(new ListedBlob(NameOf("10"), 508, "0x8D", false));
        listing.Add(new ListedBlob(NameOf("11"), 508, "0x8D", false));
        if (beside is not null)
        {
            listing.Add(new ListedBlob(NameOf("12"), 700, beside, false));
        }
        listing.Add(new ListedBlob(NameOf("12"), 0, "0xBB", false));
        listing.PutInOrder(static () => { });
        return listing;
    }

    /// <summary>The folder is the same in both lists. Only the file beside it can be new.</summary>
    [Theory]
    [InlineData(null, "0xAA", 1)]
    [InlineData("0xAA", "0xAC", 1)]
    [InlineData("0xAA", "0xAA", 0)]
    [InlineData("0xAA", null, 0)]
    [InlineData(null, null, 0)]
    public void Since_AFileBesideTheSameFolder_IsToBeReadIfItIsNew(string? before, string? now, int count) =>
        WithFolder(now).Since(WithFolder(before), MarkOf("11"), static () => { }).ToRead.Count.ShouldBe(count);

    [Fact]
    public void Since_TheProgramCancels_Stops()
    {
        int looks = 0;

        Should.Throw<OperationCanceledException>(() =>
            Listed("10 11 12")
                .Since(Listed("10"), MarkOf("10"), () =>
                {
                    if (++looks == 2)
                    {
                        throw new OperationCanceledException();
                    }
                })
        );

        looks.ShouldBe(2);
    }

    /// <summary>Against the plain way: each file is looked up by its name.</summary>
    [Fact]
    public void Since_AnyTwoLists_SaysWhatThePlainWaySays()
    {
        Gen<string> file = Gen.Select(Gen.Int[10, 13], Gen.Int[0, 5].Select(which => s_numbers[which]))
            .Select((minute, number) => minute.ToString(CultureInfo.InvariantCulture) + number);
        Gen<(string Name, bool IsOther)[]> list = Gen.Select(file, Gen.Bool).Array[0, 12];

        Gen.Select(list, list, file)
            .Sample(
                (first, second, last) =>
                {
                    Dictionary<string, bool> before = first.ToDictionaryLast();
                    Dictionary<string, bool> now = second.ToDictionaryLast();
                    string[] all = NamesOf(
                        Listed(string.Join(' ', before.Keys.Union(now.Keys, StringComparer.Ordinal).Append(last)))
                    );
                    Dictionary<string, int> place = all.Select((name, index) => (name, index))
                        .ToDictionary(x => x.name, x => x.index, StringComparer.Ordinal);
                    string[] isNew =
                    [
                        .. now.Where(x => !before.TryGetValue(x.Key, out bool old) || old != x.Value)
                            .Select(x => NameOf(x.Key)),
                    ];
                    int at = place[NameOf(last)];

                    NewInListing found = Since(Written(before), Written(now), last);

                    NamesOf(found.ToRead).ShouldBe(isNew.Where(name => place[name] > at).OrderBy(name => place[name]));
                    found.TooLate.ShouldBe(isNew.Count(name => place[name] < at));
                    found.LastHasChanged.ShouldBe(isNew.Contains(NameOf(last), StringComparer.Ordinal));
                }
            );

        static string Written(Dictionary<string, bool> files) =>
            string.Join(' ', files.Select(x => x.Key + (x.Value ? "!" : "")));
    }
}

file static class Lists
{
    /// <summary>The last entry of a name counts.</summary>
    public static Dictionary<string, bool> ToDictionaryLast(this (string Name, bool IsOther)[] files)
    {
        Dictionary<string, bool> found = new(StringComparer.Ordinal);
        foreach ((string name, bool isOther) in files)
        {
            found[name] = isOther;
        }
        return found;
    }
}
