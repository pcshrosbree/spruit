using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What the shared cases on lengths do not show: the reasons, and what is decided by the listing alone.</summary>
public sealed class FileStartTests
{
    private const string Tag = "0x8D";

    private static readonly EntryProperties s_empty = new(IsFolder: false, Length: 0, Tag);

    private static async Task<EntryAddress> AddressAsync()
    {
        using HttpClient connection = new();
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );
        return container.AddressOf("a.avro").ShouldNotBeNull();
    }

    private static ListedBlob Listed(long? length, string? tag = Tag, bool isArchived = false) =>
        new("a.avro", length, tag, isArchived);

    [Fact]
    public async Task Of_AListedLength_IsReadAsListed()
    {
        EntryAddress address = await AddressAsync();

        FileStart.Of(Listed(508), address, said: null).ShouldBe(new(new StoredFile("a.avro", address, Tag, 508), null));
    }

    [Fact]
    public async Task Of_InTheArchiveTier_IsTheReasonWhateverElseIsMissing() =>
        FileStart
            .Of(Listed(null, tag: null, isArchived: true), await AddressAsync(), said: null)
            .ShouldBe(new(null, FileObstacle.InArchiveTier));

    [Fact]
    public async Task Of_NoListedETag_IsTheReason() =>
        FileStart.Of(Listed(508, tag: null), await AddressAsync(), said: null).ShouldBe(new(null, FileObstacle.NoETag));

    [Fact]
    public void Of_NoAddress_IsTheReason() =>
        FileStart.Of(Listed(508), address: null, said: null).ShouldBe(new(null, FileObstacle.NoAddress));

    /// <summary>Nobody has asked, although the listing has no length. The file is not taken for an empty one.</summary>
    [Fact]
    public async Task Of_NoLengthAndNobodyHasAsked_HasNoLength() =>
        FileStart.Of(Listed(null), await AddressAsync(), said: null).ShouldBe(new(null, FileObstacle.NoLength));

    /// <summary>With the length 0, nobody knows then whether that is the listed version.</summary>
    [Fact]
    public async Task Of_EmptyAndNobodyHasAsked_HasNoETagInTheAnswer() =>
        FileStart.Of(Listed(0), await AddressAsync(), said: null).ShouldBe(new(null, FileObstacle.NoETagInTheAnswer));

    [Fact]
    public async Task Of_ListedAsEmptyAndLongerInTheAnswer_TheLengthsDisagree() =>
        FileStart
            .Of(Listed(0), await AddressAsync(), s_empty with { Length = 508 })
            .ShouldBe(new(null, FileObstacle.LengthsDisagree));

    [Fact]
    public async Task Of_EmptyAndAnotherVersion_HasChanged() =>
        FileStart
            .Of(Listed(0), await AddressAsync(), s_empty with { ETag = "0x8E" })
            .ShouldBe(new(null, FileObstacle.Changed));

    [Fact]
    public void KindOf_EachObstacle_IsAsTheRuleSays() =>
        Enum.GetValues<FileObstacle>()
            .Where(static one => FileStart.KindOf(one) is not FileFailureKind.SomebodyHasToAct)
            .Select(static one => (one, FileStart.KindOf(one)))
            .ShouldBe([
                (FileObstacle.NoETag, FileFailureKind.CannotBeRead),
                (FileObstacle.Changed, FileFailureKind.Changed),
            ]);
}
