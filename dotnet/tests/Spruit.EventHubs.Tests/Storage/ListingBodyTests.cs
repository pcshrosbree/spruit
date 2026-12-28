using System.Text;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What Spruit looks at in an answer to a listing, before the library makes objects of it.</summary>
public sealed class ListingBodyTests
{
    private const string Entry = "<Blob><Name>a</Name><Properties /></Blob>";

    private static AnswerFault? FaultOf(string text)
    {
        using MemoryStream page = new();
        page.Write(Encoding.UTF8.GetBytes(text));
        page.Position = 0;
        AnswerFault? fault = ListingBody.FaultOf(page);
        page.Position.ShouldBe(0);
        return fault;
    }

    private static string Many(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task ReadAsync_MoreBytesThanAPageMayHave_GivesNothing(int tooMany, bool isRead)
    {
        await using MemoryStream answer = new(new byte[ListingBody.MostBytes + tooMany]);

        await using MemoryStream? all = await ListingBody.ReadAsync(answer, TestContext.Current.CancellationToken);

        (all is not null).ShouldBe(isRead);
        if (all is not null)
        {
            (all.Length, all.Position).ShouldBe((ListingBody.MostBytes, 0));
        }
    }

    [Fact]
    public void FaultOf_Listing_HasNone()
    {
        FaultOf(ListingText.Page("")).ShouldBeNull();
        FaultOf(ListingText.Page("more", ListingText.Blob("a"), Entry)).ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Sign in to go on")]
    [InlineData("<html><body /></html>")]
    [InlineData("<Error><Code>a</Code></Error>")]
    [InlineData("<EnumerationResults><Blobs><Blob><Name>a</Name>")]
    [InlineData("<EnumerationResults><Error /></EnumerationResults>")]
    [InlineData("<Error><Blobs /></Error>")]
    [InlineData("<!DOCTYPE a><EnumerationResults><Blobs /></EnumerationResults>")]
    [InlineData("<EnumerationResults xmlns='a'><Blobs /></EnumerationResults>")]
    [InlineData("<EnumerationResults><a:Blobs xmlns:a='a' /></EnumerationResults>")]
    public void FaultOf_AnythingElse_IsNoListing(string text) => FaultOf(text).ShouldBe(AnswerFault.NoListing);

    /// <summary>The prefix "xml" is the only one that a page can use without naming a namespace. It is refused wherever it stands.</summary>
    [Theory]
    [InlineData("<xml:a />")]
    [InlineData("<a b='' xml:lang='en' />")]
    public void FaultOf_PrefixWithoutANamespace_IsNoListing(string text) =>
        FaultOf($"<EnumerationResults><Blobs />{text}</EnumerationResults>").ShouldBe(AnswerFault.NoListing);

    /// <summary>The library would take one of the two, or none, and say nothing.</summary>
    [Theory]
    [InlineData("<Blobs /><Blobs />")]
    [InlineData("<Blobs /><Blob><Name>a</Name><Properties /></Blob>")]
    [InlineData("<Blobs /><Other><Blob /></Other>")]
    [InlineData("<Blobs /><Other><Blobs /></Other>")]
    [InlineData("<Blobs /><Other><NextMarker>a</NextMarker></Other>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties /><Blob><Name>b</Name><Properties /></Blob></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties /><NextMarker>a</NextMarker></Blob></Blobs>")]
    [InlineData("<Blobs /><NextMarker>a<b>c</b></NextMarker>")]
    [InlineData("<Blobs><Blob><Name>a<b>c</b></Name><Properties /></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties><Etag>a<b>c</b></Etag></Properties></Blob></Blobs>")]
    [InlineData(
        "<Blobs><Blob><Name>a</Name><Properties><Content-Length><b /></Content-Length></Properties></Blob></Blobs>"
    )]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties><AccessTier><b /></AccessTier></Properties></Blob></Blobs>")]
    [InlineData("<Blobs /><NextMarker>a</NextMarker><NextMarker>b</NextMarker>")]
    [InlineData("<Blobs><BlobPrefix><Name>a</Name><Properties /></BlobPrefix></Blobs>")]
    [InlineData("<Blobs><Blob><Properties /></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name></Blob>" + Entry + "</Blobs>")]
    [InlineData("<Blobs><Blob><Properties /></Blob>" + Entry + "</Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Name>b</Name><Properties /></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties /><Properties /></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties><Etag>a</Etag><Etag>b</Etag></Properties></Blob></Blobs>")]
    [InlineData(
        "<Blobs><Blob><Name>a</Name><Properties><Content-Length /><Content-Length /></Properties></Blob></Blobs>"
    )]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties><AccessTier /><AccessTier /></Properties></Blob></Blobs>")]
    public void FaultOf_PartTwiceOrMissing_IsNoListing(string text) =>
        FaultOf($"<EnumerationResults>{text}</EnumerationResults>").ShouldBe(AnswerFault.NoListing);

    /// <summary>The library would say nothing of it. The first would be an empty list.</summary>
    [Theory]
    [InlineData("<Blobs>Come back later</Blobs>")]
    [InlineData("<Blobs><![CDATA[Come back later]]></Blobs>")]
    [InlineData("Come back later<Blobs />")]
    [InlineData("<Blobs /><NextMarker />Come back later")]
    [InlineData("<Blobs>a" + Entry + "</Blobs>")]
    [InlineData("<Blobs>" + Entry + "a</Blobs>")]
    [InlineData("<Blobs><Blob>a<Name>a</Name><Properties /></Blob></Blobs>")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties>a</Properties></Blob></Blobs>")]
    public void FaultOf_TextBetweenTheParts_IsNoListing(string text) =>
        FaultOf($"<EnumerationResults>{text}</EnumerationResults>").ShouldBe(AnswerFault.NoListing);

    [Theory]
    [InlineData(" <Blobs> <!--a--> " + Entry + " </Blobs> <NextMarker>a</NextMarker> ")]
    [InlineData("<Prefix>a</Prefix><Other>a<b>c</b></Other><Blobs />")]
    [InlineData("<Blobs><Blob><Name>a</Name><Properties><a>b</a></Properties><c>d<e>f</e></c></Blob></Blobs>")]
    public void FaultOf_SpacesAndTextInAPart_AreNoFault(string text) =>
        FaultOf($"<EnumerationResults>{text}</EnumerationResults>").ShouldBeNull();

    /// <summary>What Spruit does not use can stand anywhere and any number of times.</summary>
    [Theory]
    [InlineData("<Prefix /><Prefix /><Other><Name /><Name /></Other><Blobs />")]
    [InlineData("<Other><a><Name /><Name /></a></Other><Blobs />")]
    [InlineData("<NextMarker>a</NextMarker><Other><a /></Other><Blobs />")]
    [InlineData(
        "<Blobs><Blob><Name>a</Name><Properties><a /><a /></Properties><b><Etag /><Etag /></b><b /></Blob></Blobs>"
    )]
    public void FaultOf_UnknownParts_AreNoFault(string text) =>
        FaultOf($"<EnumerationResults>{text}</EnumerationResults>").ShouldBeNull();

    [Theory]
    [InlineData(ListingBody.MostEntries, null)]
    [InlineData(ListingBody.MostEntries + 1, AnswerFault.TooLarge)]
    internal void FaultOf_ManyEntries_AreRefusedBeyondTheBound(int entries, AnswerFault? fault) =>
        FaultOf(ListingText.Page("", Many(Entry, entries))).ShouldBe(fault);

    [Theory]
    [InlineData(15, null)]
    [InlineData(16, AnswerFault.NoListing)]
    [InlineData(100_000, AnswerFault.NoListing)]
    internal void FaultOf_DeepElements_AreRefusedBeyondTheBound(int depth, AnswerFault? fault) =>
        FaultOf($"<EnumerationResults><Blobs />{Many("<a>", depth)}{Many("</a>", depth)}</EnumerationResults>")
            .ShouldBe(fault);

    /// <summary>The reader of XML would collect all of a tag's attributes before anybody can count them.</summary>
    [Theory]
    [InlineData(0, null)]
    [InlineData(1, AnswerFault.NoListing)]
    internal void FaultOf_LongTag_IsRefusedBeyondTheBound(int tooMany, AnswerFault? fault)
    {
        string value = new('a', ListingBody.MostTagBytes - "<a b=''/>".Length + tooMany);
        FaultOf($"<EnumerationResults><Blobs /><a b='{value}'/></EnumerationResults>").ShouldBe(fault);
    }

    /// <summary>The bound for a tag looks at bytes, and holds for UTF-8 alone.</summary>
    [Fact]
    public void FaultOf_OtherEncoding_IsNoListing()
    {
        using MemoryStream page = new();
        page.Write(Encoding.Unicode.GetPreamble());
        page.Write(Encoding.Unicode.GetBytes("<EnumerationResults><Blobs /></EnumerationResults>"));
        page.Position = 0;

        ListingBody.FaultOf(page).ShouldBe(AnswerFault.NoListing);
    }

    /// <summary>
    /// .NET knows the first two by itself, and the third since a program may have asked for more encodings. In that one, the byte of
    /// <c>&lt;</c> can be half of another character.
    /// </summary>
    [Theory]
    [InlineData("iso-8859-1", AnswerFault.NoListing)]
    [InlineData("us-ascii", AnswerFault.NoListing)]
    [InlineData("iso-2022-jp", AnswerFault.NoListing)]
    [InlineData("utf-8", null)]
    [InlineData("UTF-8", null)]
    internal void FaultOf_EncodingThatThePageNames_HasToBeUtf8(string encoding, AnswerFault? fault)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // The page is sound in each of them.
        Encoding.GetEncoding(encoding).GetString("<a>"u8).ShouldBe("<a>");

        FaultOf($"<?xml version=\"1.0\" encoding=\"{encoding}\"?><EnumerationResults><Blobs/></EnumerationResults>")
            .ShouldBe(fault);
    }

    /// <summary>The library makes an object of each of these, also of an empty comment.</summary>
    [Theory]
    [InlineData("<a/>", 1, 0, null)]
    [InlineData("<a/>", 1, 1, AnswerFault.TooLarge)]
    [InlineData("<a b='' c='' d=''/>", 4, 0, null)]
    [InlineData("<a b='' c='' d=''/>", 4, 1, AnswerFault.TooLarge)]
    [InlineData("<!---->", 1, 0, null)]
    [InlineData("<!---->", 1, 1, AnswerFault.TooLarge)]
    [InlineData("<a>b</a>", 3, 0, null)]
    [InlineData("<a>b</a>", 3, 1, AnswerFault.TooLarge)]
    internal void FaultOf_ManyParts_AreRefusedBeyondTheBound(string part, int count, int tooMany, AnswerFault? fault)
    {
        // The root with its beginning and end, and the empty list.
        const int Rest = 3;
        string parts = Many(part, ((ListingBody.MostParts - Rest) / count) + tooMany);
        FaultOf($"<EnumerationResults><Blobs/>{parts}</EnumerationResults>").ShouldBe(fault);
    }
}
