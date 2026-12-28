using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>The edges of what counts in a header, given directly: the HTTP client lets some of these values through and others not.</summary>
public sealed class AnswerHeadersTests
{
    [Theory]
    [InlineData("0", 0)]
    [InlineData("0000000000000000007", 7)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void LengthOf_ANumber_IsTheLength(string header, long length) =>
        AnswerHeaders.LengthOf(header).ShouldBe(length);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ten")]
    [InlineData("+7")]
    [InlineData("-7")]
    [InlineData(" 7")]
    [InlineData("7 7")]
    [InlineData("7\0")]
    [InlineData("\u0667")]
    [InlineData("9223372036854775808")]
    [InlineData("00000000000000000007")]
    public void LengthOf_AnythingElse_IsNone(string? header) => AnswerHeaders.LengthOf(header).ShouldBeNull();

    [Theory]
    [InlineData("\"0x8D\"", "0x8D")]
    [InlineData("\"!~\"", "!~")]
    public void TagOf_AStrongETag_IsItsText(string header, string tag) => AnswerHeaders.TagOf(header).ShouldBe(tag);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0x8D")]
    [InlineData("\"")]
    [InlineData("\"\"")]
    [InlineData("W/\"0x8D\"")]
    [InlineData("\"0x\"8D\"")]
    [InlineData("\"0x 8D\"")]
    [InlineData("\"0x\u00e98D\"")]
    public void TagOf_AnythingElse_IsNone(string? header) => AnswerHeaders.TagOf(header).ShouldBeNull();
}
