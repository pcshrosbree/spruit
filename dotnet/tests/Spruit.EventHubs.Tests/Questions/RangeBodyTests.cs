using System.Globalization;
using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>What Spruit takes as a hub's answer over HTTPS. Each case differs from a valid answer in one place.</summary>
public sealed class RangeBodyTests
{
    private const string Description =
        "<PartitionDescription xmlns=\"http://schemas.microsoft.com/netservices/2010/10/servicebus/connect\">";

    private static readonly RangeAnswer s_answer = new(
        new PartitionRange(0, 59, "76304", new DateTimeOffset(2026, 12, 25, 17, 45, 43, 540, TimeSpan.Zero))
    );

    private static RangeAnswer? Read(string body) => RangeBody.Read(Encoding.UTF8.GetBytes(body), RangeText.Question);

    /// <summary>A text with one part of it replaced, which has to be there once.</summary>
    private static string With(string text, string part, string other)
    {
        text.Split(part).Length.ShouldBe(2, part);
        return text.Replace(part, other, StringComparison.Ordinal);
    }

    private static RangeAnswer? ReadWith(string part, string other) => Read(With(RangeText.Answer, part, other));

    [Fact]
    public void Read_Answer_GivesTheRange() => Read(RangeText.Answer).ShouldBe(s_answer);

    [Fact]
    public void Read_PartitionThatNeverHadAnEvent_GivesNoRange() =>
        Read(RangeText.Never).ShouldBe(new RangeAnswer(null));

    [Theory]
    [InlineData("1.0", true)]
    [InlineData("1.0?", false)]
    [InlineData("1.00", false)]
    [InlineData("1.1", false)]
    [InlineData("1.0 ", false)]
    [InlineData("1.0.0", false)]
    [InlineData("1.", false)]
    [InlineData("1.\u0660", false)]
    public void Read_Version_HasToBe10(string version, bool is10) =>
        (Read($"<?xml version=\"{version}\"?>{RangeText.Answer}") is not null).ShouldBe(is10);

    /// <summary>Only an element's name is meant. An attribute with this prefix says what another prefix stands for.</summary>
    [Theory]
    [InlineData("<xmlns:x/>", false)]
    [InlineData("<x><xmlns:x></xmlns:x></x>", false)]
    [InlineData("<x xmlns:a=\"urn:a\"/>", true)]
    [InlineData("<xmlns/>", true)]
    public void Read_ElementWithThePrefixOfNamespaces_GivesNothing(string more, bool isAllowed) =>
        (ReadWith("</entry>", more + "</entry>") is not null).ShouldBe(isAllowed);

    /// <summary>Bytes that aren't UTF-8 are no name, also not one that is written like them. Another percent sign stands for itself.</summary>
    [Theory]
    [InlineData("%FF", "%FF", false)]
    [InlineData("%FF", "\uFFFD", false)]
    [InlineData("%25FF", "%FF", true)]
    [InlineData("%2525", "%25", true)]
    [InlineData("%c3%A9%", "\u00e9%", true)]
    [InlineData("%c3", "\u00c3", false)]
    [InlineData("%4", "%4", true)]
    [InlineData("%4g%41", "%4GA", true)]
    public void Read_HubInPercentEncoding_IsDecodedOnce(string written, string hub, bool isIt) =>
        (
            RangeBody.Read(
                Encoding.UTF8.GetBytes(
                    With(
                        RangeText.Answer,
                        "net/orders/consumergroups/$Default/partitions/0?timeout=60&amp;api-version=2015-01</id>",
                        $"net/{written}/consumergroups/$Default/partitions/0</id>"
                    )
                ),
                RangeText.Question with
                {
                    Hub = hub,
                }
            )
            is not null
        ).ShouldBe(isIt);

    /// <summary>No part of the address may be empty, also if the question has an empty name there.</summary>
    [Theory]
    [InlineData("/consumergroups/g/partitions/0", "", "g", "0")]
    [InlineData("h/consumergroups//partitions/0", "h", "", "0")]
    [InlineData("h/consumergroups/g/partitions/", "h", "g", "")]
    public void Read_EmptyPart_GivesNothing(string path, string hub, string group, string partition)
    {
        RangeQuestion question = new("n", hub, group, partition);
        string body = RangeText
            .Answer.Replace(
                System.Security.SecurityElement.Escape(RangeText.Id),
                $"sb://n/{path}",
                StringComparison.Ordinal
            )
            .Replace("<title type=\"text\">0</title>", "", StringComparison.Ordinal);
        RangeBody.Read(Encoding.UTF8.GetBytes(body), question).ShouldBeNull();
        // The same with a name in each place.
        RangeBody
            .Read(
                Encoding.UTF8.GetBytes(
                    body.Replace($"sb://n/{path}", "sb://n/h/consumergroups/g/partitions/%30", StringComparison.Ordinal)
                ),
                new("n", "h", "g", "0")
            )
            .ShouldNotBeNull();
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("9223372036854775807", "9223372036854775807")]
    [InlineData("5", "6")]
    [InlineData("005", "0006")]
    public void Read_NumbersInOrder_GivesThem(string oldest, string newest)
    {
        PartitionRange range = Read(RangeText.Body(oldest, newest, "a", "2026-12-25T17:45:43Z"))
            .ShouldNotBeNull()
            .Range.ShouldNotBeNull();
        range.OldestNumber.ShouldBe(long.Parse(oldest, CultureInfo.InvariantCulture));
        range.NewestNumber.ShouldBe(long.Parse(newest, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("6", "5")]
    [InlineData("-1", "5")]
    [InlineData("-2", "5")]
    [InlineData("-2", "-1")]
    [InlineData("-1", "-1")]
    [InlineData("", "5")]
    [InlineData("5", "")]
    [InlineData("5", "6.0")]
    [InlineData("5", "6 ")]
    [InlineData("5", "+6")]
    [InlineData("-0", "6")]
    [InlineData("-00", "6")]
    [InlineData("5", "\u0666")]
    [InlineData("5", "9223372036854775808")]
    public void Read_OtherNumbers_GivesNothing(string oldest, string newest) =>
        Read(RangeText.Body(oldest, newest, "a", "2026-12-25T17:45:43Z")).ShouldBeNull();

    [Theory]
    [InlineData("2026-12-25T17:45:43Z", 0)]
    [InlineData("2026-12-25T17:45:43.5Z", 500)]
    [InlineData("2026-12-25T17:45:43.54Z", 540)]
    [InlineData("2026-12-25T17:45:43.547Z", 547)]
    [InlineData("2026-12-25T17:45:43.007Z", 7)]
    [InlineData("2026-12-25T17:45:43.5470000Z", 547)]
    [InlineData("2026-12-25T17:45:43.0000000000Z", 0)]
    public void Read_TimeInWholeMilliseconds_GivesIt(string time, int milliseconds) =>
        Read(RangeText.Body("5", "6", "a", time))
            .ShouldNotBeNull()
            .Range.ShouldNotBeNull()
            .NewestTime.ShouldBe(new DateTimeOffset(2026, 12, 25, 17, 45, 43, milliseconds, TimeSpan.Zero));

    [Theory]
    [InlineData("")]
    [InlineData("Z")]
    [InlineData("2026-12-25T17:45:43")]
    [InlineData("2026-12-25T17:45:43.547")]
    [InlineData("2026-12-25T17:45:43+00:00")]
    [InlineData("2026-12-25T17:45:43.Z")]
    [InlineData("2026-12-25T17:45:43.5471Z")]
    [InlineData("2026-12-25T17:45:43.5470001Z")]
    [InlineData("2026-12-25T17:45:43.5aZ")]
    [InlineData("2026-12-25T17:45:43.5.Z")]
    [InlineData("2026-12-25 17:45:43Z")]
    [InlineData("2026-02-29T17:45:43Z")]
    [InlineData("0000-01-01T00:00:00Z")]
    [InlineData("0001-01-01T00:00:00Z")]
    [InlineData(" 2026-12-25T17:45:43Z")]
    public void Read_OtherTime_GivesNothing(string time) => Read(RangeText.Body("5", "6", "a", time)).ShouldBeNull();

    /// <summary>Only the very first moment stands for "no time".</summary>
    [Fact]
    public void Read_SecondMomentOfTheYear1_GivesIt() =>
        Read(RangeText.Body("5", "6", "a", "0001-01-01T00:00:00.001Z"))
            .ShouldNotBeNull()
            .Range.ShouldNotBeNull()
            .NewestTime.ShouldBe(DateTimeOffset.MinValue.AddMilliseconds(1));

    /// <summary>An offset is a text, and Spruit reads nothing out of it. XML tells such a text apart from others.</summary>
    [Theory]
    [InlineData("<LastEnqueuedOffset> <")]
    [InlineData("<LastEnqueuedOffset xml:space='preserve'> <")]
    public void Read_OffsetOfASpace_GivesIt(string element) =>
        ReadWith("<LastEnqueuedOffset>76304<", element)
            .ShouldNotBeNull()
            .Range.ShouldNotBeNull()
            .NewestOffset.ShouldBe(" ");

    [Theory]
    [InlineData("")]
    [InlineData("-1")]
    public void Read_NoOffset_GivesNothing(string offset) =>
        Read(RangeText.Body("5", "6", offset, "2026-12-25T17:45:43Z")).ShouldBeNull();

    /// <summary>"Never had an event" is a claim of its own, so all four values have to make it.</summary>
    [Theory]
    [InlineData("0", "-1", "-1", "0001-01-01T00:00:00Z")]
    [InlineData("-1", "0", "-1", "0001-01-01T00:00:00Z")]
    [InlineData("-1", "-1", "0", "0001-01-01T00:00:00Z")]
    [InlineData("-1", "-1", "-1", "2026-12-25T17:45:43Z")]
    [InlineData("-1", "-1", "-1", "0001-01-01T00:00:00.001Z")]
    [InlineData("-1", "-1", "", "0001-01-01T00:00:00Z")]
    public void Read_OnlySomeValuesForNever_GivesNothing(string oldest, string newest, string offset, string time) =>
        Read(RangeText.Body(oldest, newest, offset, time)).ShouldBeNull();

    [Theory]
    [InlineData("<BeginSequenceNumber>0</BeginSequenceNumber>")]
    [InlineData("<EndSequenceNumber>59</EndSequenceNumber>")]
    [InlineData("<LastEnqueuedOffset>76304</LastEnqueuedOffset>")]
    [InlineData("<LastEnqueuedTimeUtc>2026-12-25T17:45:43.54Z</LastEnqueuedTimeUtc>")]
    [InlineData("<title type=\"text\">0</title>")]
    public void Read_ElementTwice_GivesNothing(string element) => ReadWith(element, element + element).ShouldBeNull();

    [Theory]
    [InlineData("<BeginSequenceNumber>0</BeginSequenceNumber>")]
    [InlineData("<EndSequenceNumber>59</EndSequenceNumber>")]
    [InlineData("<LastEnqueuedOffset>76304</LastEnqueuedOffset>")]
    [InlineData("<LastEnqueuedTimeUtc>2026-12-25T17:45:43.54Z</LastEnqueuedTimeUtc>")]
    public void Read_ValueMissing_GivesNothing(string element) => ReadWith(element, "").ShouldBeNull();

    [Theory]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber /><EndSequenceNumber>59")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber></EndSequenceNumber><EndSequenceNumber>59")]
    [InlineData("<title type=\"text\">0</title>", "<title />")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber>5<b>9</b>")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber>59<b />")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber xmlns='a'>59")]
    [InlineData("<SizeInBytes>76400</SizeInBytes>", "</PartitionDescription>" + Description)]
    [InlineData("<EndSequenceNumber>59", "</PartitionDescription>" + Description + "<EndSequenceNumber>59")]
    [InlineData("</PartitionDescription>", "</PartitionDescription>" + Description + "</PartitionDescription>")]
    [InlineData("<content type=\"application/xml\">", "<content /><content>")]
    [InlineData("</content>", "</content><content />")]
    [InlineData("<entry ", "<!DOCTYPE entry><entry ")]
    [InlineData("<entry ", "<!DOCTYPE entry [<!ENTITY a \"5\">]><entry ")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber>&a;59")]
    [InlineData("<entry ", "<?xml version=\"1.0\" encoding=\"us-ascii\"?><entry ")]
    [InlineData("<entry ", "<?xml version=\"1.0\" encoding=\"utf-7\"?><entry ")]
    [InlineData("<entry ", "<?xml version=\"1.0\" encoding=\"none\"?><entry ")]
    [InlineData("</entry>", "</entry><entry />")]
    public void Read_OtherForm_GivesNothing(string part, string other) => ReadWith(part, other).ShouldBeNull();

    /// <summary>What is inside keeps its namespaces.</summary>
    [Theory]
    [InlineData("entry", "other")]
    [InlineData("entry", "a:entry")]
    [InlineData("content", "other")]
    [InlineData("content", "a:content")]
    [InlineData("PartitionDescription", "other")]
    [InlineData("PartitionDescription", "a:PartitionDescription")]
    public void Read_OtherElementAroundTheValues_GivesNothing(string name, string other)
    {
        string body = With(RangeText.Answer, $"<{name} ", $"<{other} xmlns:a='a' ");
        Read(With(body, $"</{name}>", $"</{other}>")).ShouldBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Sign in to go on")]
    [InlineData("<html><body /></html>")]
    [InlineData("<entry xmlns=\"http://www.w3.org/2005/Atom\" />")]
    public void Read_AnythingElse_GivesNothing(string body) => Read(body).ShouldBeNull();

    /// <summary>What Spruit does not know, and other ways to write the same, change nothing.</summary>
    [Theory]
    [InlineData("<entry ", "\uFEFF<entry ")]
    [InlineData("<entry ", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><entry ")]
    [InlineData("<entry ", "<?xml version=\"1.0\"?><!-- a --><entry ")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber>5<!-- 7 -->9")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber><![CDATA[5]]>&#57;")]
    [InlineData("<EndSequenceNumber>59", "<EndSequenceNumber a='7'>59")]
    [InlineData(
        "<EndSequenceNumber>59</EndSequenceNumber>",
        "<a:EndSequenceNumber xmlns:a='http://schemas.microsoft.com/netservices/2010/10/servicebus/connect'>59</a:EndSequenceNumber>"
    )]
    [InlineData("<SizeInBytes>76400</SizeInBytes>", "<Other><EndSequenceNumber>7</EndSequenceNumber></Other>")]
    [InlineData("<SizeInBytes>76400</SizeInBytes>", "<EndSequenceNumber xmlns='a'>7</EndSequenceNumber>")]
    [InlineData("<SizeInBytes>76400</SizeInBytes>", "<SizeInBytes /><id xmlns=\"http://www.w3.org/2005/Atom\">7</id>")]
    [InlineData("<title type=\"text\">0</title>", "<author><id>7</id><title>7</title></author>")]
    [InlineData("<title type=\"text\">0</title>", "<title xmlns='a'>7</title>")]
    [InlineData("<title type=\"text\">0</title>", "<other>" + Description + "</PartitionDescription></other>")]
    [InlineData("<title type=\"text\">0</title>", "<a:EndSequenceNumber xmlns:a='a'>7</a:EndSequenceNumber>")]
    public void Read_SomethingUnknownOrWrittenOtherwise_GivesTheSame(string part, string other) =>
        ReadWith(part, other).ShouldBe(s_answer);

    [Theory]
    [InlineData("sb://example.servicebus.windows.net/orders/consumergroups/$Default/partitions/0")]
    [InlineData("https://other.example.com:443/orders/consumergroups/$Default/partitions/0?a=/b")]
    [InlineData("sb://a/ORDERS/consumergroups/$DEFAULT/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/%24Default/partitions/%30?a/b#c d")]
    [InlineData("a b://[c d:7/orders/consumergroups/$Default/partitions/0?")]
    public void Read_AddressOfThePartition_GivesTheAnswer(string id) => ReadWithId(id).ShouldBe(s_answer);

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://orders")]
    [InlineData("sb:///orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/others/consumergroups/$Default/partitions/0")]
    [InlineData("sb://example.servicebus.windows.net/others/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/groups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/other/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/$Default/parts/0")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions/1")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions/00")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions/")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions/0/")]
    [InlineData("sb://a/a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/%2524Default/partitions/0")]
    [InlineData("sb://a/others?/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a?a=/orders/consumergroups/$Default/partitions/0")]
    [InlineData("/other/sb://a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("://a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb:other://a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups//partitions/0")]
    [InlineData("sb//a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb:/b/a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/$Default/partitions/0#a")]
    [InlineData("sb://a#/orders/consumergroups/$Default/partitions/0?a")]
    [InlineData("sb://a/orders/Consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/$Default/Partitions/0")]
    [InlineData("sb://a/orders/%63onsumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders/consumergroups/$Default/%70artitions/0")]
    [InlineData("sb://a#/orders/consumergroups/$Default/partitions/0")]
    [InlineData("a?a=sb://a/orders/consumergroups/$Default/partitions/0")]
    [InlineData("sb://a/orders%2Fconsumergroups/$Default/partitions/0")]
    public void Read_AddressOfSomethingElse_GivesNothing(string id) => ReadWithId(id).ShouldBeNull();

    private static RangeAnswer? ReadWithId(string id, string title = "0", string partition = "0")
    {
        string body = RangeText.Answer;
        int start = body.IndexOf("<id>", StringComparison.Ordinal);
        int end = body.IndexOf("</id>", StringComparison.Ordinal);
        body = With($"{body[..start]}<id>{id}{body[end..]}", "\"text\">0<", $"\"text\">{title}<");
        return RangeBody.Read(Encoding.UTF8.GetBytes(body), RangeText.Question with { Partition = partition });
    }

    /// <summary>.NET would take both letters for one.</summary>
    [Theory]
    [InlineData("%C3%A9A", true)]
    [InlineData("%C3%89a", false)]
    public void Read_GroupInOtherCase_GivesTheAnswerForAToZAlone(string inAddress, bool isRead)
    {
        string body = With(
            RangeText.Answer,
            "$Default/partitions/0?timeout=60&amp;api-version=2015-01</id>",
            $"{inAddress}/partitions/0</id>"
        );
        RangeQuestion question = RangeText.Question with { ConsumerGroup = "\u00E9a" };
        (RangeBody.Read(Encoding.UTF8.GetBytes(body), question) is not null).ShouldBe(isRead);
    }

    [Fact]
    public void Read_NoAddress_GivesNothing()
    {
        string body = RangeText.Answer;
        int end = body.IndexOf("</id>", StringComparison.Ordinal) + "</id>".Length;
        Read(body[..body.IndexOf("<id>", StringComparison.Ordinal)] + body[end..]).ShouldBeNull();
    }

    [Fact]
    public void Read_AddressTwice_GivesNothing() =>
        ReadWith("<id>", "<id>sb://a/orders/consumergroups/$Default/partitions/0</id><id>").ShouldBeNull();

    [Theory]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("00")]
    public void Read_TitleOfAnotherPartition_GivesNothing(string title) =>
        ReadWith("\"text\">0<", $"\"text\">{title}<").ShouldBeNull();

    /// <summary>A partition's id is compared exactly, also if it is no number.</summary>
    [Theory]
    [InlineData("a", "a", true)]
    [InlineData("A", "a", false)]
    [InlineData("a", "A", false)]
    public void Read_PartitionInOtherCase_GivesNothing(string inAddress, string inTitle, bool isRead) =>
        (
            ReadWithId($"sb://a/orders/consumergroups/$Default/partitions/{inAddress}", inTitle, partition: "a")
            is not null
        ).ShouldBe(isRead);

    [Theory]
    [InlineData(65_536, true)]
    [InlineData(65_537, false)]
    public void Read_MoreBytesThanABodyMayHave_GivesNothing(int length, bool isRead) =>
        (Read(RangeText.Answer.PadRight(length)) is not null).ShouldBe(isRead);

    /// <summary>Without a mark, the bytes of UTF-16 are valid UTF-8 with a zero in every second place.</summary>
    [Theory]
    [InlineData("utf-16", true)]
    [InlineData("utf-16", false)]
    [InlineData("utf-16BE", true)]
    [InlineData("utf-16BE", false)]
    public void Read_OtherEncodingThatTheBytesTell_GivesNothing(string encoding, bool hasMark)
    {
        Encoding other = Encoding.GetEncoding(encoding);
        byte[] body = [.. hasMark ? other.GetPreamble() : [], .. other.GetBytes(RangeText.Answer)];
        RangeBody.Read(body, RangeText.Question).ShouldBeNull();
    }

    /// <summary>The first byte of a character of two, and nothing behind it. Everything before it is a whole answer.</summary>
    [Fact]
    public void Read_HalfACharacterAtTheEnd_GivesNothing()
    {
        byte[] body = [.. Encoding.UTF8.GetBytes(RangeText.Answer), 0xC2];
        RangeBody.Read(body, RangeText.Question).ShouldBeNull();
    }

    [Fact]
    public void Read_AnswerThatIsCutAnywhere_GivesNothing()
    {
        byte[] body = Encoding.UTF8.GetBytes(RangeText.Answer);
        for (int length = 0; length < body.Length; length++)
        {
            RangeBody.Read(body.AsMemory(0, length), RangeText.Question).ShouldBeNull($"{length} bytes");
        }
    }

    [Fact]
    public void Read_AnyRange_GivesItBack()
    {
        // From the second moment of the year 1 to the last of the year 9999.
        Gen<DateTimeOffset> times = Gen.Long[-62_135_596_799_999, 253_402_300_799_999]
            .Select(DateTimeOffset.FromUnixTimeMilliseconds);
        Gen<string> offsets = Gen.Char[' ', '~']
            .Array[1, 40]
            .Select(all => new string(all))
            .Where(text => !string.Equals(text, "-1", StringComparison.Ordinal));
        Gen.Select(Gen.Long[0, long.MaxValue], Gen.Long[0, long.MaxValue], offsets, times)
            .Sample(
                (one, other, offset, time) =>
                {
                    PartitionRange range = new(Math.Min(one, other), Math.Max(one, other), offset, time);
                    string body = RangeText.Body(
                        range.OldestNumber.ToString(CultureInfo.InvariantCulture),
                        range.NewestNumber.ToString(CultureInfo.InvariantCulture),
                        offset,
                        time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)
                    );
                    Read(body).ShouldBe(new RangeAnswer(range));
                }
            );
    }
}
